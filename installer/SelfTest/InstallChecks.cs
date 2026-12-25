using System.Net;
using System.Security.Cryptography;
using Assistant;

internal static class InstallChecks
{
    static void CheckArchive(Action<bool, string> check)
    {
        using var data = new MemoryStream();
        const string dir = "sysupgrade-askey_sbe1v1k/";
        using (var tar = new System.Formats.Tar.TarWriter(data, System.Formats.Tar.TarEntryFormat.Gnu, true))
        {
            tar.WriteEntry(new System.Formats.Tar.GnuTarEntry(System.Formats.Tar.TarEntryType.Directory, dir));
            void Add(string name, byte[] bytes) => tar.WriteEntry(new System.Formats.Tar.GnuTarEntry(
                System.Formats.Tar.TarEntryType.RegularFile, dir + name) { DataStream = new MemoryStream(bytes) });
            Add("CONTROL", "BOARD=askey_sbe1v1k\nSBE1V1K_LAYOUTS=mainline,large\n"u8.ToArray());
            Add("kernel", [0xd0,0x0d,0xfe,0xed]);
            Add("root", "hsqs"u8.ToArray());
        }
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            byte[] archive = data.ToArray();
            File.WriteAllBytes(Path.Combine(temp.FullName, "other.bin"), archive);
            check(Images.AdjacentFirmware(temp.FullName) == null, "do not guess another bin");
            string path = Path.Combine(temp.FullName, BootPins.FirmwareName);
            File.WriteAllBytes(path, archive);
            check(Images.AdjacentFirmware(temp.FullName) == path, "exact same-folder firmware");
            string folder = temp.CreateSubdirectory("boot").FullName;
            File.WriteAllText(Path.Combine(folder, "firmware.sha256"), Convert.ToHexString(SHA256.HashData(archive)) + "\n");
            var held = Images.Firmware(path, temp.FullName);
            archive[^1] ^= 1;
            File.WriteAllBytes(path, archive);
            check(held.SequenceEqual(data.ToArray()), "keep the checked bytes");
            try { Images.Firmware(path, temp.FullName); throw new Exception("accepted wrong release"); }
            catch (InvalidDataException) { check(true, "reject damaged release"); }
        }
        finally { temp.Delete(true); }
    }

    public static async Task Run(Recovery.Backup saved, string map, string largeMap, string about, Action<bool, string> check)
    {
        CheckArchive(check);
        byte[] original = [3, 7, 8];
        string pin = Convert.ToHexString(SHA256.HashData(original));
        Images.VerifyFirmware(original, pin);
        try { Images.VerifyFirmware([3, 7, 9], pin); throw new Exception("corrupt image"); }
        catch (InvalidDataException) { check(true, "image digest gate"); }
        foreach (bool large in new[] { false, true })
        foreach (var (fault, expected) in new[] { ("",3), ("old",0), ("device",0), ("busy",0),
            ("migration",1), ("profile",1), ("map",1), ("prepare",2),
            ("beforeBody",3), ("upload",3), ("rejected",3), ("lostStatus",3), ("stale",3) })
        {
            var fake = new Protocol(large, fault, map, largeMap, about, original);
            using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
            bool success = false;
            var phases = new List<Recovery.Phase>();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                await Recovery.Install(client, saved, original, large, phases.Add, limit.Token);
                success = true;
            }
            catch (Exception ex) when (fault != "" && ex is InvalidDataException or HttpRequestException) { }
            check(success == (fault == "") && fake.Posts == expected, $"{large} {fault}: no duplicate POST");
            if (expected == 3)
            {
                bool acknowledged = fault is "" or "lostStatus" or "stale";
                check(phases.Contains(Recovery.Phase.Upload) &&
                    phases.Contains(Recovery.Phase.AwaitWrite) == acknowledged &&
                    fake.FinalReads == (acknowledged ? 1 : 0), $"{large} {fault}: upload acknowledgement");
            }
        }
    }

    sealed class Protocol(bool large, string fault, string map, string largeMap, string about, byte[] file) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public int FinalReads { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string path = req.RequestUri!.PathAndQuery;
            string layout = large ? "large" : "mainline";
            string suffix = $"?format=tar&profile={layout}&board=askey_sbe1v1k";
            static HttpResponseMessage Text(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s) };
            if (req.Method == HttpMethod.Post)
            {
                Posts++;
                if (Posts == 3 && fault == "beforeBody") throw new HttpRequestException("connection failed");
                var (url, payload) = Posts switch {
                    1 => ("/action/repartition?layout=" + layout, "SBE1V1K_REPARTITION"u8.ToArray()),
                    2 => ("/action/prepare/firmware" + suffix, System.Text.Encoding.ASCII.GetBytes(file.Length.ToString())),
                    3 => ("/upload/firmware" + suffix, file),
                    _ => throw new Exception("write replay") };
                if (path != url || !(await req.Content!.ReadAsByteArrayAsync(ct)).SequenceEqual(payload))
                    throw new Exception("incorrect POST");
                if (Posts == 1 && fault == "migration" || Posts == 2 && fault == "prepare" || Posts == 3 && fault == "upload")
                    throw new HttpRequestException("ambiguous write");
                if (Posts == 3 && fault == "rejected") return Text("ERROR");
                return Text("OK");
            }
            if (path == "/partitions") return Text(Posts == 0 ? map : fault == "map" ? map.Replace("0:HLOS", "bad") : large ? largeMap : map);
            if (path == "/about")
            {
                string profile = large && Posts != 0 ? about.Replace("mainline","large").Replace("7340032","33554432")
                    .Replace("/dev/mmcblk0p27","PARTLABEL=rootfs").Replace("0#rsvd_2","0#chainloader") : about;
                if (fault == "old") profile = profile.Replace("sbe_api\":2", "sbe_api\":1");
                if (Posts != 0 && fault == "profile") profile = profile.Replace("locked\":0", "locked\":1");
                return Text(profile);
            }
            if (path == "/backup/partition-20.bin")
            {
                var art = new byte[1048576]; art[0] = (byte)(fault == "device" ? 1 : 23);
                var body = new ByteArrayContent(art);
                body.Headers.ContentType = new("application/octet-stream");
                body.Headers.ContentDisposition = new("attachment") { FileName = "sbe1v1k-p20-0_ART.img" };
                return new(HttpStatusCode.OK) { Content = body };
            }
            if (path != "/status") throw new Exception(path);
            if (Posts == 3)
            {
                FinalReads++;
                if (fault == "lostStatus") throw new HttpRequestException("final status unavailable");
            }
            int phase = Posts switch { 0 => fault == "busy" ? 2 : 0, 2 => 4, _ => 3 };
            return Text(System.Text.Json.JsonSerializer.Serialize(new { phase, done = phase == 4 ? file.Length : 0, error = 0, in_progress = phase == 2 ? 1 : 0,
                prepared = phase == 4 ? 1 : 0, ok = phase == 3 ? 1 : 0, reboot = Posts == 3 && fault != "stale" ? 1 : 0,
                write_total = file.Length, write_done = phase == 3 ? file.Length : 0 }));
        }
    }
}
