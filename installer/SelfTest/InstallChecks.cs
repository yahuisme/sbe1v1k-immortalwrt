using System.Net;
using System.Formats.Tar;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using System.Security.Cryptography;
using Assistant;

internal static class InstallChecks
{
    const string Board = "BOARD=askey_sbe1v1k\n";
    const string Spectrum = "BOARD=spectrum_sbe1v1k\n";
    const string Qwrt = "SBE1V1K_LAYOUT=qwrt\n";
    const string Dual = "SBE1V1K_LAYOUTS=mainline,large\n";
    const string Metadata = """{"supported_devices":["askey,sbe1v1k"]}""";

    // Independent bit-at-a-time fwtool reference, including the inner trailer for signatures.
    static byte[] Append(byte[] input, byte type, byte[] payload)
    {
        byte[] result = [.. input, .. payload, .. new byte[16]];
        uint crc = uint.MaxValue;
        foreach (byte b in result.AsSpan(0, result.Length - 16))
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        var trailer = result.AsSpan(result.Length - 16);
        "FWx0"u8.CopyTo(trailer);
        WriteUInt32BigEndian(trailer[4..], crc);
        trailer[8] = type;
        WriteUInt32BigEndian(trailer[12..], (uint)payload.Length + 16);
        return result;
    }

    static void SetDirectoryChecksum(byte[] bytes)
    {
        bytes.AsSpan(148, 8).Fill((byte)' ');
        int sum = bytes.Take(512).Sum(b => (int)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ", bytes.AsSpan(148, 8));
    }

    internal static byte[] Archive(string layout = Dual, string? metadata = Metadata, Action<byte[]>? alter = null,
        int kernelSize = 512, string board = Board, string prefix = "askey", string order = "dckr", int rootSize = 96)
    {
        using var data = new MemoryStream(kernelSize + rootSize + 8192);
        string dir = $"sysupgrade-{prefix}_sbe1v1k/";
        using (var tar = new TarWriter(data, TarEntryFormat.Ustar, true))
        {
            void Add(string name, byte[] bytes) => tar.WriteEntry(new UstarTarEntry(
                TarEntryType.RegularFile, dir + name) { DataStream = new MemoryStream(bytes) });
            byte[] fit = new byte[kernelSize], root = new byte[rootSize];
            WriteUInt32BigEndian(fit, 0xd00dfeed);
            WriteUInt32BigEndian(fit.AsSpan(4), 40);
            "hsqs"u8.CopyTo(root);
            root[28] = 4;
            WriteUInt64LittleEndian(root.AsSpan(40), 96);
            foreach (char entry in order)
                switch (entry)
                {
                    case 'd': tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, dir)); break;
                    case 'c': Add("CONTROL", Encoding.UTF8.GetBytes(board + layout)); break;
                    case 'k': Add("kernel", fit); break;
                    case 'r': Add("root", root); break;
                    default: Add("extra", root); break;
                }
        }
        byte[] bytes = data.ToArray();
        // .NET 8 leaves an empty directory's size blank. Match sysupgrade's octal zero.
        if (order.StartsWith('d'))
        {
            "00000000000\0"u8.CopyTo(bytes.AsSpan(124, 12));
            SetDirectoryChecksum(bytes);
        }
        alter?.Invoke(bytes);
        return metadata == null ? bytes : Append(bytes, 1, [.. new byte[8], .. Encoding.UTF8.GetBytes(metadata)]);
    }

    sealed class StopReading(CancellationTokenSource stop) : MemoryStream(new byte[2 << 20])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (token != stop.Token) throw new Exception("read did not receive Stop token");
            if (Position == 0) return base.ReadAsync(buffer, token);
            stop.Cancel();
            return ValueTask.FromCanceled<int>(token);
        }
    }

    static async Task CheckArchive(Action<bool, string> check)
    {
        void Reject(Action probe, string label)
        {
            try { probe(); throw new Exception("accepted: " + label); }
            catch (InvalidDataException) { check(true, "reject " + label); }
        }
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var archive = Archive();
            string manual = Path.Combine(temp.FullName, "任意文件名");
            File.WriteAllBytes(manual, archive);
            check(Images.AdjacentFirmware(temp.FullName) == null, "do not guess another file");
            using var stopped = new CancellationTokenSource();
            using var stream = new StopReading(stopped);
            try { await Images.ReadFirmware(stream, stopped.Token); throw new Exception("read ignored Stop"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == stopped.Token)
            { check(stream.Position > 0 && stream.Position < stream.Length, "cancel in-flight firmware read"); }
            try { Images.VerifyFirmware(archive, new string('0', 64), stopped.Token); throw new Exception("SHA ignored Stop"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == stopped.Token)
            { check(true, "cancel firmware hashing"); }
            try { Images.Inspect(archive, stopped.Token); throw new Exception("CRC ignored Stop"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == stopped.Token)
            { check(true, "cancel firmware inspection"); }
            var manualPackage = Images.Firmware(manual);
            manualPackage.Recheck("expanded");
            check(manualPackage.Info.Layout == Images.Mark.Dual, "manual without a pin or extension");
            string path = Path.Combine(temp.FullName, BootPins.FirmwareName);
            File.WriteAllBytes(path, archive);
            check(Images.AdjacentFirmware(temp.FullName) == path, "exact same-folder firmware");
            Reject(() => Images.Firmware(path, temp.FullName), "missing automatic pin");
            string folder = temp.CreateSubdirectory("boot").FullName;
            File.WriteAllText(Path.Combine(folder, "firmware.sha256"), Convert.ToHexString(SHA256.HashData(archive)) + "\n");
            var held = await Images.Firmware(path, temp.FullName, CancellationToken.None);
            File.WriteAllBytes(path, Archive(""));
            check(held.Bytes.SequenceEqual(archive), "keep the checked bytes");
            Reject(() => Images.Firmware(path, temp.FullName), "wrong adjacent release");
            check(Images.Firmware(path).Info.Layout == Images.Mark.Unspecified, "explicit selection after pin mismatch");
        }
        finally { temp.Delete(true); }

        // Matching board metadata and a fresh fwtool CRC do not turn a raw image into sysupgrade tar.
        foreach (bool fit in new[] { true, false })
        {
            byte[] raw = new byte[8192];
            if (fit)
            {
                WriteUInt32BigEndian(raw, 0xd00dfeed);
                WriteUInt32BigEndian(raw.AsSpan(4), (uint)raw.Length);
            }
            else "hsqs"u8.CopyTo(raw);
            var wrong = Append(raw, 1, [.. new byte[8], .. Encoding.UTF8.GetBytes(Metadata)]);
            try { Images.Inspect(wrong); throw new Exception("accepted standalone FIT/raw"); }
            catch (InvalidDataException ex)
            {
                var hint = UiText.Error(ex);
                check(hint.Zh.Contains("FIT/RAW") && hint.En.Contains("FIT/RAW") &&
                    hint.Zh.Contains("sysupgrade tar") && hint.En.Contains("sysupgrade tar"),
                    fit ? "standalone FIT" : "raw SquashFS");
            }
        }

        var unmarked = Images.Inspect(Archive("", """{"supported_devices":["compat warning"],"new_supported_devices":["askey,sbe1v1k","spectrum,sbe1v1k"]}"""));
        check(unmarked.Layout == Images.Mark.Unspecified && unmarked.Accepts("mainline") && unmarked.Accepts("expanded") && unmarked.Accepts("large"), "BOARD only, exact new device");
        foreach (string layout in new[] { "", Dual, "SBE1V1K_LAYOUT=mainline\n", "SBE1V1K_LAYOUT=large\n" })
            check(!Images.Inspect(Archive(layout)).Accepts("qwrt"), "Askey excludes QWRT: " + layout);
        Reject(() => Images.Inspect(Archive(Qwrt)), "Askey QWRT pin");
        Reject(() => Images.Inspect(Archive(prefix: "spectrum")), "Askey under Spectrum path");
        Reject(() => Images.Inspect(Archive(order: "krc")), "Askey missing directory");
        Reject(() => Images.Inspect(Archive(order: "drkc")), "Askey wrong order");
        const string spectrumMeta = """{"new_supported_devices":["spectrum,sbe1v1k"]}""";
        Reject(() => Images.Inspect(Archive(metadata: spectrumMeta)), "Spectrum-only metadata on Askey");
        foreach (string order in new[] { "ckr", "crk", "kcr", "krc", "rck", "rkc", "drkc" })
        foreach (string prefix in new[] { "askey", "spectrum" })
        {
            var bytes = Archive("", null, board: Spectrum, prefix: prefix, order: order);
            var info = Images.Inspect(bytes);
            check(!info.HasFwtool && info.Accepts("mainline") && info.Accepts("expanded") && info.Accepts("qwrt") && !info.Accepts("large"),
                $"Spectrum {prefix} {order}, no fwtool");
            bytes[^1] = 1;
            Reject(() => Images.Inspect(bytes), "nonzero tail without metadata");
        }
        foreach (string bad in new[] { "dckrc", "dkrk", "dckrx", "dcrr", "dckk" })
            Reject(() => Images.Inspect(Archive("", board: Spectrum, order: bad)), "Spectrum member list " + bad);
        Reject(() => Images.Inspect(Archive(Dual, board: Spectrum)), "Spectrum dual pin");
        Reject(() => Images.Inspect(Archive(Qwrt + "\0", board: Spectrum)), "Spectrum embedded NUL");
        Reject(() => Images.Inspect(Archive("", spectrumMeta.Replace("sbe1v1k", "sbe1v1k-x"), board: Spectrum)), "Spectrum device suffix");
        Reject(() => Images.Inspect(Archive("", board: Spectrum)[..^1]), "truncated Spectrum metadata");
        var damaged = Archive(Qwrt, board: Spectrum);
        damaged[2056] ^= 1;
        Reject(() => Images.Inspect(damaged), "Spectrum CRC");
        string[] profiles = ["mainline", "expanded", "large", "qwrt"];
        check(profiles.Where(Images.Inspect(Archive()).Accepts).SequenceEqual(new[] { "mainline", "expanded", "large" }),
            "unchanged dual CONTROL on expanded");
        foreach (string target in profiles)
        {
            string marker = target == "expanded" ? "mainline" : target;
            string[] accepted = marker == "mainline" ? ["mainline", "expanded"] : [target];
            string pin = $"SBE1V1K_LAYOUT={marker}\n";
            if (target != "qwrt")
                check(profiles.Where(Images.Inspect(Archive(pin)).Accepts).SequenceEqual(accepted), "Askey pin " + target);
            var info = Images.Inspect(Archive(pin, spectrumMeta, board: "BOARD=spectrum,sbe1v1k\n", prefix: "spectrum"));
            check(info.HasFwtool && profiles.Where(info.Accepts).SequenceEqual(accepted), "Spectrum pin " + target);
            var (kernel, root, total) = target switch
            {
                "expanded" => (32 << 20, 512 << 20, 545 << 20),
                "large" => (32 << 20, 1024 << 20, 1024 << 20),
                _ => (7 << 20, 122 << 20, 129 << 20)
            };
            var limit = info with { Kernel = kernel, Root = root, Total = total };
            check(limit.Accepts(target) && !(limit with { Kernel = kernel + 1 }).Accepts(target) &&
                !(limit with { Root = root + 1 }).Accepts(target) && !(limit with { Total = total + 1 }).Accepts(target), target + " limits");
        }
        foreach (string bad in new[] { "\n", "SBE1V1K_LAYOUT=other\n", "SBE1V1K_LAYOUT=expanded\n", "SBE1V1K_LAYOUT=large", Dual + "SBE1V1K_LAYOUT=large\n" })
            Reject(() => Images.Inspect(Archive(bad)), "CONTROL " + bad.Trim());
        foreach (string bad in new[] { "{", "{}", """{"supported_devices":["askey,sbe1v1k-other"]}""",
            """{"supported_devices":"askey,sbe1v1k"}""", """{"supported_devices":[],"supported_devices":["askey,sbe1v1k"]}""" })
            Reject(() => Images.Inspect(Archive(metadata: bad)), "metadata " + bad);
        // Recompute CRC so the parser itself must reject the damaged tar / files.
        static byte[] Gnu(byte prefix) => Archive(alter: bytes =>
        {
            "ustar  \0"u8.CopyTo(bytes.AsSpan(257));
            bytes[345] = prefix;
            SetDirectoryChecksum(bytes);
        });
        check(Images.Inspect(Gnu(0)).Layout == Images.Mark.Dual, "GNU without prefix");
        Reject(() => Images.Inspect(Gnu((byte)'0')), "GNU prefix rejected by recovery");
        Reject(() => Images.Inspect(Archive(alter: bytes =>
        {
            bytes.AsSpan(124, 12).Clear();
            SetDirectoryChecksum(bytes);
        })), "missing directory size with valid checksum");
        var valid = Archive();
        var expected = new Images.Contents(Images.Mark.Dual, 512, 96, valid.Length);
        check(Images.Inspect(valid) == expected, "one-sector kernel with 40-byte FIT header");
        foreach (int size in new[] { 40, 511 })
            Reject(() => Images.Inspect(Archive(kernelSize: size)), "short kernel member " + size);
        foreach (uint size in new uint[] { 39, 513 })
            Reject(() => Images.Inspect(Archive(alter: bytes => WriteUInt32BigEndian(bytes.AsSpan(2052), size))), "FIT size " + size);
        foreach (int offset in new[] { 100, 2048, 3072 + 28, 3072 + 47, 3584, 4096 })
            Reject(() => Images.Inspect(Archive(alter: bytes => bytes[offset] ^= 1)), "archive offset " + offset);
        Reject(() => Images.Inspect(valid[..4608]), "missing fwtool trailer");
        Reject(() => Images.Inspect(valid[..^1]), "truncated fwtool trailer");
        var signed = Append(valid, 0, [1, 2, 3]);
        // The signature counts toward the upload, not the kernel or rootfs.
        check(Images.Inspect(signed) == (expected with { Total = signed.Length }), "optional signature");
        signed[^17] ^= 1;
        Reject(() => Images.Inspect(signed), "signature CRC");
        valid[2056] ^= 1;
        Reject(() => Images.Inspect(valid), "metadata CRC");
        Reject(() => Images.Inspect(Append(valid, 0, [1])), "inner CRC despite valid outer CRC");
    }

    public static string Expanded(string about) => about.Replace("mainline", "expanded").Replace("7340032", "33554432")
        .Replace("135266304", "571473920");

    public static string Large(string about) => about.Replace("mainline","large").Replace("7340032","33554432")
        .Replace("135266304", "1073741824").Replace("/dev/mmcblk0p27","PARTLABEL=rootfs").Replace("0#rsvd_2","0#chainloader");

    public static string Session(string about, bool qwrt, bool unlocked)
    {
        if (qwrt) about = about.Replace("mainline", "qwrt").Replace("firmware_locked\":0", unlocked ? "firmware_locked\":0" : "firmware_locked\":1");
        return about[..^1] + ",\"qwrt_unlocked\":" + (unlocked ? "1}" : "0}");
    }

    public static string Factory(string variant) => System.Text.Json.JsonSerializer.Serialize(new {
        sbe_api = 4, backup_active = 0, boot_ready = 0, boot_sha256 = BootPins.SecondSha,
        u_boot = "U-Boot test", layout = "factory", factory_source = variant, kernel_pad = 0,
        firmware_max = 0, rootarg = "", uboot_part = "", firmware_locked = 1, web_update = 0
    });

    internal sealed record Maps(string Mainline, string Expanded, string Large);

    // Independent wire expectations, not Recovery.Target.
    static string Destination(Recovery.Plan plan, string source) => plan switch
    {
        Recovery.Plan.SystemOnly => source,
        Recovery.Plan.Mainline => "mainline",
        Recovery.Plan.Expanded => "expanded",
        Recovery.Plan.Qwrt => "qwrt",
        _ => throw new Exception("Unexpected installation choice")
    };

    public static async Task FactoryInstall(Recovery.Backup saved, string factoryMap, Maps maps,
        string about, Action<bool, string> check)
    {
        foreach (var plan in Enum.GetValues<Recovery.Plan>())
        foreach (bool stale in new[] { false, true })
        {
            bool qwrt = plan == Recovery.Plan.Qwrt;
            var bytes = qwrt ? Archive(Qwrt, null, board: Spectrum) : Archive();
            var package = new Images.Package(bytes, Images.Inspect(bytes));
            var fake = new Protocol("factory", Destination(plan, "factory"), false, "", maps, about,
                bytes, () => { }, saved.Device.Factory, factoryMap, stale);
            using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
            bool success = false;
            try
            {
                await Recovery.Install(client, saved, package, plan, (_, _, _) => { }, CancellationToken.None);
                success = true;
            }
            catch (InvalidDataException) when (stale || plan == Recovery.Plan.SystemOnly) { }
            bool keep = plan == Recovery.Plan.SystemOnly;
            check(success == (!keep && !stale) && fake.Posts == (keep ? 0 : stale ? 3 : 4),
                $"factory {saved.Device.Factory} {plan} stale={stale}");
        }
    }

    public static async Task QwrtInstall(Recovery.Backup saved, Maps maps, string about, Action<bool, string> check)
    {
        bool fromQwrt = saved.Device.Profile == "qwrt";
        foreach (var plan in Enum.GetValues<Recovery.Plan>())
        {
            bool keep = plan == Recovery.Plan.SystemOnly;
            bool qwrt = plan == Recovery.Plan.Qwrt || keep && fromQwrt;
            if (!qwrt && !fromQwrt) continue;
            foreach (string fault in new[] { "", "locked", "missingGrant", "relocked", "staleLayout", "wrongTarget", "capacity", "small" })
            {
                if (fault == "missingGrant" && fromQwrt) continue;
                if (keep && fault is "relocked" or "staleLayout" or "capacity") continue;
                if (!qwrt && fault is "relocked" or "small") continue;
                if (fault == "staleLayout" && fromQwrt == qwrt) continue;
                var bytes = fault == "wrongTarget" ? qwrt ? Archive() : Archive(Qwrt, board: Spectrum)
                    : qwrt ? Archive("", null, board: Spectrum, prefix: "spectrum", order: "krc") : Archive();
                var package = new Images.Package(bytes, Images.Inspect(bytes));
                var fake = new Protocol(saved.Device.Profile, Destination(plan, saved.Device.Profile), keep, fault,
                    maps, about, bytes, () => { });
                using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
                var source = fault == "small" ? saved with { CanMainline = false } : saved;
                bool success = false;
                try
                {
                    await Recovery.Install(client, source, package, plan, (_, _, _) => { }, CancellationToken.None);
                    success = true;
                }
                catch (InvalidDataException) when (fault is not ("locked" or "missingGrant")) { }
                catch (Recovery.QwrtLocked) when (fault is "locked" or "missingGrant") { }
                bool allowed = fault == "" || !qwrt && fault == "locked";
                int expected = allowed ? keep ? 2 : 4 : fault is "relocked" or "staleLayout" or "capacity" ? 3 : 0;
                check(success == allowed && fake.Posts == expected, $"{saved.Device.Profile} → {plan} {fault}: QWRT session and POSTs");
            }
        }
    }

    public static async Task Run(Recovery.Backup saved, Maps maps, string about, Action<bool, string> check)
    {
        string origin = saved.Device.Profile;
        if (origin == "mainline") await CheckArchive(check);
        if (origin == "large")
        {
            // Exercise the parser and actual migration with a tar that fits only expanded.
            var bytes = Archive("", null, kernelSize: 8 << 20, board: Spectrum, rootSize: 123 << 20);
            var package = new Images.Package(bytes, Images.Inspect(bytes));
            check(package.Info.Accepts("expanded") && !package.Info.Accepts("mainline") && !package.Info.Accepts("qwrt") &&
                !package.Info.Accepts("large") && package.Info.Total > (129 << 20), "expanded-only Spectrum archive");
            var fake = new Protocol(origin, "expanded", false, "", maps, about, bytes, () => { });
            using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
            var sent = new List<long>();
            await Recovery.Install(client, saved, package, Recovery.Plan.Expanded, (phase, n, total) =>
            {
                if (total == 0) return;
                if (phase != Recovery.Phase.Upload || total != bytes.Length || fake.Posts != 2)
                    throw new Exception("upload progress outside RAM staging");
                sent.Add(n);
            }, CancellationToken.None);
            check(sent.Count >= 2 && sent[0] > 0 && sent[0] < bytes.Length && sent[^1] == bytes.Length &&
                sent.Zip(sent.Skip(1)).All(pair => pair.First < pair.Second), "streamed firmware byte progress");
            check(fake.Posts == 4 && fake.FinalReads == 1, "large to expanded above both mainline limits");
        }
        await QwrtInstall(saved, maps, about, check);
        byte[] original = Archive();
        string pin = Convert.ToHexString(SHA256.HashData(original));
        Images.VerifyFirmware(original, pin);
        try { Images.VerifyFirmware([3, 7, 9], pin); throw new Exception("corrupt image"); }
        catch (InvalidDataException) { check(true, "image digest gate"); }
        // Faults only need the two real files used to identify the device.
        var identity = saved with { Manifest = saved.Manifest.Where(row =>
            row.FileName is "partitions.json" or "p20-0_ART.img").ToArray() };
        foreach (var plan in new[] { Recovery.Plan.SystemOnly, Recovery.Plan.Mainline, Recovery.Plan.Expanded })
        foreach (var (fault, step) in new[] { ("",4), ("initial",4), ("old",0), ("device",0), ("busy",0),
            ("corrupt",0), ("wrongTarget",0), ("pin",0), ("changed",0), ("webIdle",0), ("staleIdle",0),
            ("badArtHeader",0), ("prepare",1), ("stalePrepare",1), ("refusePrepare",1), ("beforeBody",2),
            ("upload",2), ("post503",2), ("rejected",2), ("refuseUpload",2), ("unsafeError",2),
            ("badRefusal",2), ("missingError",2), ("afterErase",2), ("afterEraseLoss",2),
            ("refuseBoot",3), ("refuseBootPlanned",3), ("badBootRefusal",3), ("lateRefusal",3),
            ("failedBoot",3), ("badBootFailure",3), ("failedGpt",3),
            ("validation",2), ("migration",3), ("capacity",3), ("profile",3), ("staleLayout",3), ("staleMap",3),
            ("sourceProfile",0), ("small",0), ("changedMap",0), ("changedAfter",3),
            ("map",3), ("noBoot",3), ("shortBoot",3), ("wrongBootTotal",3), ("staleBoot",3),
            ("webBoot",3), ("bootReset",3), ("lostPlan",3), ("commit",4), ("emptyAck",4), ("lostAck",4),
            ("lostWrongId",4), ("lostShort",4), ("shortErase",4), ("wrongProgress",4),
            ("lostErase",4), ("lostWrite",4), ("lostZero",4), ("lostRam",4), ("lostBoot",4),
            ("lostRollback",4), ("lostForeign",4), ("lostRefusal",4), ("lostBadPlan",4),
            ("unexpectedErase",1), ("webId",4), ("wrongPlan",4), ("progress",4),
            ("bootPartialErase",3), ("bootPlanReset",3), ("emptyWrite",4),
            ("webWrite",4), ("lostStatus",4), ("stalledStatus",4), ("stalledAck",4), ("slowUpload",4), ("transient",4), ("cancelRead",4), ("status400",4),
            ("earlyFailure",4), ("staleFailure",4), ("failedWrite",4), ("badFailureCount",4),
            ("busyFailure",4), ("rebootFailure",4), ("webFailure",4),
            ("stale",4), ("shortWrite",4), ("wrongTotal",4), ("refuseCommit",4) })
        {
            bool keep = plan == Recovery.Plan.SystemOnly;
            bool timed = fault is "stalledStatus" or "stalledAck" or "slowUpload";
            if (timed && (origin != "mainline" || plan == Recovery.Plan.Expanded || fault == "slowUpload" && !keep)) continue;
            if (keep && (step == 3 || fault is "initial" or "validation" or "commit" or "refuseCommit" or "lostBoot")) continue;
            if (!keep && fault is "afterErase" or "afterEraseLoss") continue;
            int expected = keep && step == 4 ? 2 : step;
            string target = Destination(plan, origin);
            if ((fault is "staleLayout" or "staleMap") && origin == target) continue;
            if (fault == "changedAfter" && origin != target) continue;
            bool legacyOnly = fault == "small" && target == "large";
            if (legacyOnly) expected = 2;
            bool initial = fault == "initial";
            var source = initial ? saved with { Device = saved.Device with { Ready = false } }
                : fault == "small" ? identity with { CanMainline = false } : fault == "" ? saved : identity;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var upload = legacyOnly ? Archive("SBE1V1K_LAYOUT=large\n") : original;
            var fake = new Protocol(origin, target, keep, fault, maps, about, upload, limit.Cancel);
            using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
            bool success = false, refused = false, failed = false, cancelled = false;
            bool interrupted = false;
            bool conflict = fault is "refuseCommit" or "lateRefusal" or "afterErase" or "afterEraseLoss" or "lostRefusal"
                or "badBootRefusal" or "badBootFailure" or "lostPlan" or "staleFailure" or "badFailureCount" or "busyFailure" or "rebootFailure"
                || keep && fault is ("badRefusal" or "missingError");
            int uploadSamples = 0;
            var phases = new List<Recovery.Phase>();
            var storage = new List<(Recovery.Phase, long, long)>();
            try
            {
                var bytes = fault == "wrongTarget" ? Archive(target == "large" ? "SBE1V1K_LAYOUT=mainline\n" : "SBE1V1K_LAYOUT=large\n") : upload;
                var package = new Images.Package(bytes, Images.Inspect(bytes));
                if (fault == "corrupt")
                {
                    package = package with { Bytes = (byte[])bytes.Clone() };
                    package.Bytes[2056] ^= 1;
                }
                await Recovery.Install(client, source, package, plan, (phase, n, total) =>
                {
                    if (phase is Recovery.Phase.EraseBoot or Recovery.Phase.WriteBoot or
                        Recovery.Phase.EraseFirmware or Recovery.Phase.WriteFirmware)
                    {
                        storage.Add((phase, n, total));
                        return;
                    }
                    if (phase == Recovery.Phase.Commit) check(!keep && fake.Posts == 3, "announce commit before POST");
                    if (total != 0)
                    {
                        if (++uploadSamples > 1 || phases.Last() != phase || fake.Posts != 2 || n != upload.Length || total != n)
                            throw new Exception("unexpected short upload progress");
                        return;
                    }
                    if (phase is Recovery.Phase.UploadAndWrite or Recovery.Phase.Repartition)
                        check(fake.Posts == (keep ? 1 : 2), "lock immediately before first possible write");
                    phases.Add(phase);
                }, limit.Token, pollMs: timed ? 350 : 0);
                success = true;
            }
            catch (Recovery.Refused) { refused = true; }
            catch (Recovery.FirmwareInterrupted) { interrupted = true; }
            catch (Recovery.WriteFailed ex)
            {
                failed = true;
                check(ex.Title.Zh.Contains("矛盾") == conflict && ex.Title.En.Contains("Conflicting") == conflict,
                    "distinguish contradictory status from write failure even with an OK receipt");
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { cancelled = true; }
            catch (Exception ex) when (!initial && fault != "" && ex is InvalidDataException or HttpRequestException) { }
            bool recovered = fault is "stalledAck" or "commit" or "emptyAck" or "lostAck" ||
                keep && fault is "upload" or "post503" or "rejected";
            check(success == (initial || legacyOnly || recovered || fault is "" or "transient" or "progress" or "stalledStatus" or "slowUpload") && fake.Posts == expected &&
                interrupted == (fault is "lostErase" or "lostWrite") &&
                failed == (conflict || fault is "earlyFailure" or "failedWrite" or "failedBoot" or "failedGpt" || keep && fault == "unsafeError") && cancelled == (fault == "cancelRead") &&
                refused == (fault is "refusePrepare" or "refuseUpload" or "refuseBoot" or "refuseBootPlanned") &&
                uploadSamples == (expected >= 2 && fault != "beforeBody" ? 1 : 0) &&
                phases.Contains(Recovery.Phase.UploadAndWrite) == (keep && expected >= 2) &&
                phases.Contains(Recovery.Phase.Repartition) == (expected >= 3), $"{origin} {plan} {fault}: POST sequence");
            if (fault == "progress")
            {
                int bootBytes = BootPins.SecondSize + 262144;
                var samples = new List<(Recovery.Phase, long, long)>();
                if (!keep) samples.AddRange([(Recovery.Phase.EraseBoot, 125, 1000), (Recovery.Phase.WriteBoot, BootPins.SecondSize, bootBytes)]);
                samples.AddRange([(Recovery.Phase.EraseFirmware, 10, 3000), (Recovery.Phase.WriteFirmware, 512, upload.Length)]);
                check(storage.SequenceEqual(samples), "only validated eMMC samples, never RAM or zero boot plan");
            }
            if (fault is "wrongPlan" or "emptyWrite" or "bootPartialErase" or "lostPlan")
                check(storage.Count == 0, "invalid progress reached UI");
            if (fault is "afterErase" or "afterEraseLoss")
                check(failed && !refused && phases.Contains(Recovery.Phase.AwaitWrite) &&
                    fake.FinalReads == (fault == "afterErase" ? 2 : 3), "even an OK receipt cannot override conflicting erase evidence");
            if (fault == "transient") check(fake.Interrupted.Count == 4 && fake.ArtInterrupted, "retry status, identity and partial ART");
            if (keep && fault is "beforeBody" or "upload" or "post503" or "rejected")
                check(fake.FinalReads == 1 && phases.Contains(Recovery.Phase.Reconcile) &&
                    phases.Contains(Recovery.Phase.AwaitWrite) == recovered, "verify final upload without replay");
            if (step == 4 || legacyOnly)
            {
                check(phases.Contains(Recovery.Phase.Commit) == !keep, "commit only after boot verification");
                bool acknowledged = !LostReceipt(fault);
                int reads = fault switch
                {
                    "lostWrite" => 5,
                    "progress" or "lostErase" or "lostZero" or "lostRam" => 4,
                    "lostStatus" or "transient" or "lostBoot" => 3,
                    "stalledStatus" or "lostRollback" or "lostForeign" or "lostRefusal" => 2,
                    _ => 1
                };
                check(phases.Contains(Recovery.Phase.Reconcile) == (recovered || !acknowledged), "lost receipt must only read status");
                check(phases.Contains(keep ? Recovery.Phase.UploadAndWrite : Recovery.Phase.Upload) &&
                    phases.Contains(Recovery.Phase.AwaitWrite) == acknowledged &&
                    fake.FinalReads == reads, $"{target} {fault}: final write request acknowledgement");
            }
        }
        // Neither successful migration nor a failed recheck may replace the source inventory.
        await saved.VerifyAsync();
    }

    static bool LostReceipt(string fault) => fault is "lostWrongId" or "lostShort" or "lostErase" or "lostWrite" or
        "lostZero" or "lostRam" or "lostBoot" or "lostRollback" or "lostForeign" or "lostRefusal" or "lostBadPlan";

    sealed class InterruptedArt(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Position == 0 ? base.ReadAsync(buffer, token) : throw new IOException("interrupted ART stream");
    }

    sealed class Protocol(string origin, string layout, bool keep, string fault, Maps maps, string about,
        byte[] file, Action cancel, string factory = "", string factoryMap = "", bool stale = false) : HttpMessageHandler
    {
        int Step => keep && Posts == 2 ? 4 : Posts;
        string writeId = "";
        public int Posts { get; private set; }
        public int FinalReads { get; private set; }
        public HashSet<string> Interrupted { get; } = new();
        public bool ArtInterrupted { get; private set; }
        readonly HashSet<(int, string)> identityReads = new();
        int bootReads, prepareReads, uploadReads;
        long rebootAt = long.MaxValue;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string path = req.RequestUri!.PathAndQuery;
            bool toQwrt = layout == "qwrt";
            string suffix = $"?format=tar&profile={layout}&board=askey_sbe1v1k";
            static HttpResponseMessage Text(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s) };
            if (req.Method == HttpMethod.Post)
            {
                Posts++;
                if (Posts == 2 && fault == "beforeBody") throw new HttpRequestException("connection failed");
                string migration = $"?from={origin}&layout={layout}";
                string digest = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
                var (url, payload) = Posts switch {
                    1 => ("/action/prepare/firmware" + (keep ? suffix : migration), Encoding.ASCII.GetBytes(file.Length.ToString())),
                    2 => ("/upload/firmware" + suffix, file),
                    3 when !keep => ("/action/repartition" + migration, Encoding.ASCII.GetBytes("SBE1V1K_REPARTITION:" + digest)),
                    4 when !keep => ("/action/commit" + suffix, Encoding.ASCII.GetBytes(digest)),
                    _ => throw new Exception("write replay") };
                if (Posts == 2 && (req.Content!.Headers.ContentLength != file.Length ||
                    req.Content.Headers.ContentType?.MediaType != "application/octet-stream" || req.Headers.TransferEncodingChunked == true))
                    throw new Exception("incorrect firmware framing");
                if (Step == 4)
                {
                    if (!path.StartsWith(url + "&id=", StringComparison.Ordinal)) throw new Exception("missing write ID");
                    writeId = path[(url.Length + 4)..];
                    if (writeId.Length != 16 || !writeId.All(char.IsAsciiHexDigitLower)) throw new Exception("bad write ID");
                    url += "&id=" + writeId;
                }
                if (Posts == 4 && (req.Content!.Headers.ContentLength != payload.Length ||
                    req.Content.Headers.ContentType?.MediaType != "text/plain" || req.Headers.TransferEncodingChunked == true))
                    throw new Exception("incorrect commit framing");
                if (Step == 4 && fault == "slowUpload") await Task.Delay(1500, ct);
                if (path != url || !(await req.Content!.ReadAsByteArrayAsync(ct)).SequenceEqual(payload))
                    throw new Exception("incorrect POST");
                if (Step == 4 && fault is "stalledStatus" or "stalledAck")
                {
                    rebootAt = Environment.TickCount64 + 3000;
                    if (fault == "stalledAck") await Task.Delay(Timeout.Infinite, ct);
                }
                if (Step == 4 && fault == "emptyAck") return Text("");
                if (Step == 4 && (fault == "lostAck" || LostReceipt(fault))) throw new IOException("lost receipt");
                if (Posts == 1 && fault == "prepare" || Posts == 2 && fault == "upload" ||
                    Posts == 3 && fault == "migration" || Posts == 4 && fault == "commit")
                    throw new HttpRequestException("ambiguous write");
                if (Posts == 2 && fault == "rejected") return Text("ERROR");
                if (Posts == 2 && fault == "post503") return new(HttpStatusCode.ServiceUnavailable);
                return Text("OK");
            }
            if (req.Method != HttpMethod.Get) throw new Exception("unexpected method");
            if (fault == "transient" && Step == (keep ? 0 : 3) && Interrupted.Add(path))
                return new(path switch
                {
                    "/status" => HttpStatusCode.BadGateway,
                    "/about" => HttpStatusCode.ServiceUnavailable,
                    "/partitions" => HttpStatusCode.GatewayTimeout,
                    "/backup/partition-20.bin" => HttpStatusCode.BadGateway,
                    _ => throw new Exception(path)
                });
            bool interruptArt = fault == "transient" && path == "/backup/partition-20.bin" && Step == (keep ? 0 : 3) && !ArtInterrupted;
            if (!interruptArt && path != "/status" && !identityReads.Add((Step, path))) throw new Exception("repeated identity check: " + path);
            if (factory != "" && (Step == 0 || stale))
            {
                if (path == "/about") return Text(Session(Factory(factory), false, toQwrt));
                if (path == "/partitions") return Text(factoryMap);
            }
            if (path == "/partitions")
            {
                string rows = (Step == 0 || fault == "staleMap" ? origin : layout) switch
                {
                    "expanded" => maps.Expanded,
                    "large" => maps.Large,
                    _ => maps.Mainline
                };
                // Valid geometry, different source snapshot.
                if (Step == 0 ? fault == "changedMap" : fault == "changedAfter") rows += " ";
                return Text(Step != 0 && fault == "map" ? rows.Replace("0:HLOS", "bad") : rows);
            }
            if (path == "/about")
            {
                string live = Step == 0 || fault == "staleLayout" ? origin : layout;
                if (Step == 0 && fault == "sourceProfile") live = origin == "expanded" ? "mainline" : "expanded";
                string profile = live switch
                {
                    "expanded" => Expanded(about),
                    "large" => Large(about),
                    _ => about
                };
                if (fault == "pin") profile = profile.Replace(BootPins.SecondSha, "wrong");
                if (fault == "changed" || (Posts != 0 && fault == "noBoot") || (Posts == 0 && fault == "initial"))
                    profile = profile.Replace("boot_ready\":1", "boot_ready\":0");
                if (fault == "old") profile = profile.Replace("sbe_api\":4", "sbe_api\":3");
                // Only the target ceiling applies on geometry changes.
                if (Posts == 0 && fault == "initial" && origin != layout || Posts != 0 && fault == "capacity")
                    profile = profile.Replace(live switch { "expanded" => "571473920", "large" => "1073741824", _ => "135266304" }, "4095");
                if (Posts != 0 && fault == "profile") profile = profile.Replace("locked\":0", "locked\":1");
                bool unlocked = (origin == "qwrt" || toQwrt) && fault != "locked" && !(Step != 0 && fault == "relocked");
                return Text(fault == "missingGrant" ? profile : Session(profile, live == "qwrt", unlocked));
            }
            if (path == "/backup/partition-20.bin")
            {
                var art = new byte[1048576]; art[0] = (byte)(fault == "device" ? 1 : 23);
                ArtInterrupted |= interruptArt;
                HttpContent body = interruptArt ? new StreamContent(new InterruptedArt(art)) : new ByteArrayContent(art);
                body.Headers.ContentType = new(fault == "badArtHeader" ? "text/plain" : "application/octet-stream");
                body.Headers.ContentDisposition = new("attachment") { FileName = "sbe1v1k-p20-0_ART.img" };
                return new(HttpStatusCode.OK) { Content = body };
            }
            if (path != "/status") throw new Exception(path);
            if (Step == 4)
            {
                FinalReads++;
                if (Environment.TickCount64 >= rebootAt) throw new HttpRequestException("already rebooted");
                if (fault == "cancelRead") { cancel(); ct.ThrowIfCancellationRequested(); }
                if (fault == "stalledStatus" && FinalReads == 1)
                    await Task.Delay(Timeout.Infinite, ct);
                if (fault == "status400") return new(HttpStatusCode.BadRequest);
                if (fault == "lostStatus" || fault == "transient" && FinalReads == 1)
                    throw new HttpRequestException("final status unavailable");
                if (fault == "transient" && FinalReads == 2) throw new TaskCanceledException("read timeout");
                if (fault == "afterEraseLoss" && FinalReads == 2) throw new IOException("connection reset");
            }
            if (Step == 3) bootReads++;
            if (Step == 1) prepareReads++;
            if (Step == 2) uploadReads++;
            // A contradictory intermediate reply must stop the operation even if the next looks valid.
            HttpResponseMessage Pending(int state, int bytes = 0, int units = 0, int cleared = 0, int writtenBytes = 0) =>
                Text(System.Text.Json.JsonSerializer.Serialize(new {
                    phase = state, in_progress = state == 0 ? 0 : 1, error = 0, ok = 0, reboot = 0,
                    prepared = 0, done = cleared + writtenBytes, total = units == 0 ? 0 : units + bytes,
                    erase_done = cleared, erase_total = units, write_done = writtenBytes,
                    write_total = bytes, update_id = writeId, update_sha256 = "" }));
            if (Step == 3 && bootReads == 1 && fault == "lostBoot") return Pending(1, BootPins.SecondSize + 262144, 1000, 125);
            if (Step == 4 && LostReceipt(fault))
            {
                if (FinalReads == 1 && fault == "lostRam") return Pending(2, keep ? file.Length : 0);
                if (FinalReads == 1 && fault == "lostZero") return Pending(1, file.Length, 3000);
                if (FinalReads == 1 && fault == "lostBadPlan") return Pending(1, file.Length, 1000, 10);
                if (FinalReads == 1 && fault is "lostErase" or "lostWrite" or "lostRollback" or "lostForeign" or "lostRefusal")
                    return Pending(1, file.Length, 3000, 10);
                if (FinalReads == 2 && fault == "lostWrite") return Pending(2, file.Length, 3000, 3000, 512);
                if (FinalReads == 2 && fault == "lostRollback") return Pending(1, file.Length, 3000, 9);
                if (fault is "lostErase" or "lostWrite" or "lostZero" or "lostRam" or "lostBoot")
                    throw new HttpRequestException("lost final status");
            }
            if (Step == 1 && prepareReads == 1 && fault == "unexpectedErase") return Pending(1);
            if (Step == 3 && bootReads == 2 && fault == "bootReset") return Pending(0);
            if (Step == 3 && bootReads == 1 && fault == "lostPlan") return Pending(2, BootPins.SecondSize + 262144, 1000);
            if (Step == 4 && FinalReads == 1 && fault == "wrongPlan") return Pending(1, file.Length, 1000, 10);
            if (Step == 4 && FinalReads == 1 && fault == "emptyWrite") return Pending(2, file.Length, 3000, 3000);
            if (Step == 3 && bootReads == 1 && fault == "bootPartialErase") return Pending(2, BootPins.SecondSize + 262144, 1000, 10);
            if (Step == 3 && bootReads <= 2 && fault == "bootPlanReset")
                return Pending(bootReads, BootPins.SecondSize + 262144, 1000);
            if (fault == "progress")
            {
                if (Step == 1 && prepareReads == 1 || Step == 3 && bootReads == 1) return Pending(0);
                if (Step == 2 && uploadReads == 1) return Pending(2, file.Length);
                if (Step == 3 && bootReads == 2) return Pending(2, BootPins.SecondSize + 262144, 1000);
                if (Step == 3 && bootReads == 3) return Pending(1, BootPins.SecondSize + 262144, 1000, 125);
                if (Step == 3 && bootReads == 4) return Pending(2, BootPins.SecondSize + 262144, 1000, 1000, BootPins.SecondSize);
                if (FinalReads == 1) return Pending(2, keep ? file.Length : 0);
                if (FinalReads == 2) return Pending(1, file.Length, 3000, 10);
                if (FinalReads == 3) return Pending(2, file.Length, 3000, 3000, 512);
            }
            int phase = Step switch { 0 => fault == "busy" ? 2 : 0, 1 => 4, 2 => 5, _ => 3 };
            phase = (Posts, fault) switch
            {
                (1, "refusePrepare") or (2, "refuseUpload" or "badRefusal" or "missingError") or
                    (3, "refuseBoot" or "refuseBootPlanned" or "badBootRefusal" or "lostPlan") or (4, "refuseCommit") => -2,
                (3, "lateRefusal") when bootReads == 2 => -2,
                (2, "afterErase" or "afterEraseLoss") => FinalReads == 1 ? 1 : -2,
                (_, "lostRefusal") when Step == 4 => -2,
                (2, "unsafeError" or "validation") => -1,
                _ => phase
            };
            bool failed = Step == 4 && fault is "failedWrite" or "badFailureCount" or "busyFailure" or "rebootFailure" or "webFailure";
            bool bootFailure = Step == 3 && fault is "failedBoot" or "badBootFailure" or "failedGpt";
            if (failed || bootFailure || (Step == 4 && fault is "earlyFailure" or "staleFailure")) phase = -1;
            // API 4 reports FIT + APPSBLENV for boot and the whole upload for firmware.
            int total = Step == 3 ? BootPins.SecondSize + 262144 : file.Length;
            bool planned = phase is 1 or 3 || failed || bootFailure || (Step == 3 && fault is "refuseBootPlanned" or "badBootRefusal");
            if (Step == 0 || phase < 0 && Posts != 2 && !planned) total = 0;
            // Only the upload retains the prepared length; commit clears it.
            if (Step == 4 && fault == "staleFailure") total = keep ? 0 : file.Length;
            if (Step == 0 && fault == "staleIdle") total = file.Length;
            if (Step == 3 && (fault == "wrongBootTotal" || fault == "staleBoot" && bootReads == 2)) total--;
            if (Step == 4 && fault == "wrongTotal") total--;
            int written = phase == 3 ? total : failed ? total / 2 : 0;
            if (phase == 4 && fault == "stalePrepare" || phase == -2 && fault == "badRefusal") written = 1;
            if (Step == 3 && fault == "shortBoot" || Step == 4 && fault is "shortWrite" or "lostShort") written--;
            int erase = planned ? (Step == 3 ? 1000 : 3000) : 0;
            int erased = phase == 3 || failed ? erase : 0;
            if (phase == 1 && fault == "afterErase") erased = 10;
            if (bootFailure && fault != "failedGpt") { erased = erase; written = BootPins.SecondSize; }
            if (bootFailure && fault == "badBootFailure") total--;
            if (Step == 4 && fault == "shortErase") erased--;
            int done = erased + written;
            if (Step == 4 && fault is "wrongProgress" or "badFailureCount") done--;
            return Text(System.Text.Json.JsonSerializer.Serialize(new { phase, done,
                total = planned ? erase + total : 0, erase_done = erased,
                erase_total = Step == 3 && fault == "badBootRefusal" ? erase - 1 : erase,
                error = phase < 0 && fault is not ("validation" or "missingError") ? 1 : 0,
                in_progress = phase is 1 or 2 || failed && fault == "busyFailure" ? 1 : 0,
                update_id = Step == 4 && fault is "webId" or "lostWrongId" or "lostForeign" ? "foreign" : writeId,
                update_sha256 = (Step == 0 && fault == "webIdle" || Step == 3 && fault == "webBoot" ||
                    Step == 4 && fault is "webWrite" or "webFailure") ? new string('a', 64) : "",
                prepared = phase == 4 ? 1 : 0, ok = phase == 3 ? 1 : 0,
                reboot = Step == 4 && (phase == 3 && fault != "stale" || fault == "rebootFailure") ? 1 : 0,
                write_total = total, write_done = written }));
        }
    }
}
