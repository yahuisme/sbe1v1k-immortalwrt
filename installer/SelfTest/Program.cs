using System.Security.Cryptography;
using System.Net;
using System.Text;
using Assistant;

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"{++count}: {name}");
}
void Reject(Action work, string name)
{
    try { work(); }
    catch (InvalidDataException) { Check(true, name); return; }
    throw new Exception($"accepted: {name}");
}

LinkChecks.Run(Check);
await LeaseChecks.Run(Check);
try
{
    await Tftp.BootAsync(new Link("cancelled", 0, "", ""), [], [],
        _ => throw new Exception("ready after stop"), _ => throw new Exception("power cue after stop"),
        new CancellationToken(true));
    throw new Exception("ignored stop before boot");
}
catch (OperationCanceledException) { Check(true, "stop before opening listeners"); }
Reject(() => Images.Verify(Images.First, [1, 2]), "wrong image digest");
if (args.Length == 1)
{
    var images = Images.Load(args[0]);
    Check(images.First.Length == BootPins.FirstSize && images.Second.Length == BootPins.SecondSize, "offline boot bundle");
    Check(Recovery.IsPage(File.ReadAllText(Path.Combine(args[0], BootPins.Page))), "bundled recovery page");
    images.Second[^1] ^= 1;
    Reject(() => Images.Verify(Images.Second, images.Second), "modified offline chainloader");
}
byte[] packet = new byte[240];
packet[0] = packet[1] = 1;
packet[2] = 6;
packet[7] = 45;
packet[28] = 2;
packet[33] = 5;
new byte[] { 99, 130, 83, 99 }.CopyTo(packet, 236);
byte[] discover = [..packet, 53, 1, 1, 255];
byte[] request = [..packet, 53, 1, 3, 50, 4, 172, 16, 252, 10, 54, 4, 172, 16, 252, 252, 255];
var lease = new Dhcp();
Check(lease.Reply(request) == null && !lease.Ready, "no unsolicited lease");
Check(lease.Reply(discover[..^1]) == null, "truncated option");
var offer = lease.Reply(discover)!;
Check(offer[0] == 2 && offer[7] == 45 && offer[242] == 2 && !lease.Ready &&
    offer.AsSpan(16, 8).SequenceEqual(new byte[] { 172, 16, 252, 10, 172, 16, 252, 252 }) &&
    offer.AsSpan(243, 12).SequenceEqual(new byte[] { 54, 4, 172, 16, 252, 252, 1, 4, 255, 255, 0, 0 }) &&
    offer.AsSpan(108).StartsWith("rtq7300t_boot_auto_upgrade_fw.img\0"u8) &&
    offer.AsSpan().IndexOf("\u002b\u0005askey"u8) > 0 &&
    offer.AsSpan().IndexOf("B\u000e172.16.252.252"u8) > 0, "offer: xid, yiaddr, options 43 and 66");
var wrongSubnet = request.ToArray();
wrongSubnet[246] = 17;
Check(lease.Reply(wrongSubnet) == null && !lease.Ready, "reject non-stock subnet");
var alien = request.ToArray();
alien[33]++;
Check(lease.Reply(alien) == null, "different client");
request[^2]--;
Check(lease.Reply(request) == null, "foreign DHCP server");
request[^2]++;
var ack = lease.Reply(request)!;
offer[242] = 5;
Check(ack.AsSpan().SequenceEqual(offer) && lease.Ready, "ack matches offered network");
byte[] Rrq(string path) => Encoding.ASCII.GetBytes($"\0\u0001{path}\0octet\0blksize\01468\0");
Check(Tftp.ReadRequest(Rrq(Images.First)) == Images.First &&
      Tftp.ReadRequest(Rrq(Images.Second)) == Images.Second, "RRQ octet with options");
Check(Tftp.ReadRequest(Rrq("../" + Images.Second)) == null &&
      Tftp.ReadRequest(Rrq(Images.Second)[..^1]) == null &&
      Tftp.ReadRequest("\0\u0002initramfs.itb\0octet\0"u8) == null, "paths, truncated RRQ, WRQ refused");
Check(Tftp.Data(new byte[512], 1).Length == 516 &&
    Tftp.Data(new byte[512], 2).AsSpan().SequenceEqual(new byte[] { 0, 3, 0, 2 }), "final empty DATA");
Check(Tftp.Ack(new byte[] { 0, 4, 1, 0 }, 256) && !Tftp.Ack(new byte[] { 0, 4, 1, 0 }, 255), "exact ACK");
// Replay the same lease/request gate used by the two listening sockets.
var session = new Dhcp();
Check(session.Reply(discover) != null && session.Request(Rrq(Images.First)) == null, "no transfer before ACK");
Check(session.Reply(request)!.SequenceEqual(ack) && session.Request(Rrq(Images.Second)) == null &&
    session.Request(Rrq(Images.First)[..^1]) == null && session.Reply(alien) == null &&
    session.Reply(request)!.SequenceEqual(ack), "lost DHCP ACK: same client until valid first RRQ");
var restart = discover.ToArray();
restart[7]++;
Check(session.Reply(restart)?[242] == 2 && session.Reply(request) == null &&
    session.Request(Rrq(Images.First)) == null, "new discovery requires matching request");
var renewed = request.ToArray();
renewed[7]++;
Check(session.Reply(renewed)?[242] == 5, "lease renewed");
Check(session.Reply(restart)?[242] == 2 && session.Ready, "late duplicate discovery preserves ACK before RRQ");
var sent = new List<string>();
foreach (string name in new[] { Images.Second, Images.First, Images.First, Images.First, Images.Second, Images.First, Images.Second })
{
    if (session.Request(Rrq(name)) is not string file) continue;
    sent.Add(file); // BootAsync prompts once, then finishes this transfer before reading queued RRQs.
    var reply = new byte[] { 0, 4, 0, 1 };
    Check(await Tftp.Transfer([1], reply, (data, _) => ValueTask.FromResult(data.Length),
            _ => ValueTask.FromResult<int?>(4), CancellationToken.None),
        "confirmed transfer: " + file);
    Check(session.Started && session.Reply(renewed) == null && session.Reply(restart) == null, "DHCP stays closed");
}
Check(sent.SequenceEqual(new[] { Images.First, Images.Second }), "late first RRQ cannot repeat a Reset cue");

foreach (string fault in new[] { "first", "middle", "last", "empty", "error", "bad", "stale", "cancel", "retry", "success" })
{
    using var cancel = new CancellationTokenSource();
    int attempts = 0, reads = 0;
    bool firstBlock = false;
    var buffer = new byte[2048];
    CancellationToken deadline = default;
    ValueTask<int> Send(byte[] data, CancellationToken token)
    {
        firstBlock = data.Length == 516 && fault != "middle";
        if (!firstBlock) attempts++;
        reads = 0;
        return ValueTask.FromResult(data.Length);
    }
    ValueTask<int?> Receive(CancellationToken token)
    {
        if (++reads == 1) deadline = token;
        Check(token == deadline && token.CanBeCanceled, "fixed receive deadline");
        if (firstBlock)
        {
            new byte[] { 0, 4, 0, 1 }.CopyTo(buffer, 0);
            return ValueTask.FromResult<int?>(4);
        }
        if (fault == "cancel" && attempts == 6) cancel.Cancel();
        if (fault == "first" && attempts == 1 && reads == 1)
        {
            new byte[] { 0, 4, 0, 1 }.CopyTo(buffer, 0);
            return ValueTask.FromResult<int?>(4); // delayed duplicate before final ACK loss
        }
        if (fault == "retry" && attempts == 1 || fault == "bad" && reads > 1)
            return ValueTask.FromResult<int?>(null);
        if (fault is "bad" or "stale" or "error" or "success" or "retry")
        {
            bool duplicate = fault == "bad" || fault == "stale" && reads <= 7;
            new byte[] { 0, (byte)(fault == "error" ? 5 : 4), 0, (byte)(duplicate ? 1 : 2) }.CopyTo(buffer, 0);
            return ValueTask.FromResult<int?>(4);
        }
        return ValueTask.FromResult<int?>(null);
    }
    try
    {
        if (fault == "first") Check(lease.Request(Rrq(Images.First)) == Images.First, "request launcher before transfer");
        bool confirmed = await Tftp.Transfer(new byte[fault == "empty" ? 512 : 513], buffer, Send, Receive, cancel.Token);
        if (fault == "first")
        {
            Check(!confirmed && attempts == 6 &&
                lease.Request(Rrq(Images.First)) == null && lease.Request(Rrq(Images.Second)[..^1]) == null &&
                lease.Request(Rrq(Images.Second)) == Images.Second && lease.Request(Rrq(Images.Second)) == null,
                "lost first final ACK: require one valid second RRQ");
            continue;
        }
        Check(confirmed ? (fault, attempts) is ("success", 1) or ("retry", 2) or ("stale", 1)
                        : (fault is "last" or "empty") && attempts == 6,
            "final block outcome: " + fault);
    }
    catch (IOException) when (fault is "middle" or "error" or "bad")
    {
        Check(attempts == (fault == "error" ? 1 : 6), "transfer stopped: " + fault);
    }
    catch (OperationCanceledException) when (fault == "cancel" && cancel.IsCancellationRequested)
    {
        Check(attempts == 6, "cancellation wins over final timeout");
    }
}
// Synthetic fixtures; no adapter, socket, HTTP server or real device needed.
var rows = new List<object>();
for (int i = 0; i < 2; i++)
    rows.Add(new { id = $"boot{i}", kind = "hardware", path = $"/backup/boot{i}.bin", name = $"eMMC boot{i}", start = 0, blocks = 8192, block_size = 512, size = 4194304 });
long sector = 34;
foreach (var (name, length) in Layout.Mainline)
{
    int number = rows.Count - 1;
    long blocks = length == 0 ? 4096 : length;
    rows.Add(new { id = $"partition-{number}", kind = "gpt", path = $"/backup/partition-{number}.bin", number, name, start = sector, blocks, block_size = 512, size = blocks * 512 });
    sector += blocks;
}
string Table(IEnumerable<object> entries) => System.Text.Json.JsonSerializer.Serialize(new { partitions = entries });
string json = Table(rows);
var live = Layout.Parse(json);
Check(rows.Count == 45 && live.Images.Count == 29 && live.TotalBytes == 94L * 1048576,
    "validate all 45 entries but select only the two 4 MiB test boots and 54 MiB GPT prefix plus p40");
var all = Layout.Parse(json, full: true);
Check(all.Images.Count == 45 && all.Images[43].Size > uint.MaxValue, "all partitions with 64-bit lengths");
Reject(() => Layout.Parse(json.Replace("\"start\":360482,", "\"start\":360481,")), "overlap p28");
Reject(() => Layout.Parse(Table(rows.SkipLast(1))), "missing p43");
Reject(() => Layout.Parse(json.Replace("rsvd_2", "other")), "wrong p40");
Reject(() => Layout.Parse(json.Replace("/backup/partition-2.bin", "/backup/partition-1.bin")), "wrong partition URL");
Reject(() => Layout.Parse(json.Replace("/backup/boot0.bin", "/reboot")), "wrong boot URL");
Reject(() => Layout.Parse(Table(rows.Skip(1))), "missing boot0");
Reject(() => Layout.Parse(Table(rows.Take(28))), "p26 is not the final partition");
Reject(() => Layout.Parse(json.Replace("0:HLOS_1", "kernel")), "wrong label");
Reject(() => Layout.Parse(json.Replace("\"start\":110626,", "\"start\":110627,")), "wrong offset");
Reject(() => Layout.Parse(json.Replace("\"number\":26,", "\"number\":25,")), "duplicate partition");
Reject(() => Layout.Parse("{\"partitions\":[]," + json[1..]), "duplicate partition list");
Reject(() => Layout.Parse(json.Replace("\"block_size\":512", "\"block_size\":4096")), "wrong block size");
Reject(() => Layout.Parse(json.Replace("\"size\":4194304", "\"size\":0")), "wrong boot size");
const string profileJson = """{"sbe_api":4,"backup_active":0,"u_boot":"U-Boot test","layout":"mainline","kernel_pad":7340032,"firmware_max":135266304,"firmware_locked":0,"rootarg":"/dev/mmcblk0p27","uboot_part":"0#rsvd_2"}""";
Check(!Recovery.CheckProfile(profileJson).Paired, "older recovery is backup only");
string about = profileJson[..^1] + ",\"boot_ready\":1,\"boot_sha256\":\"" + BootPins.SecondSha + "\"}";
Check(Recovery.CheckProfile(about) == new Recovery.Device("mainline", true, true), "paired mainline");
string expandedAbout = InstallChecks.Expanded(about);
Check(Recovery.CheckProfile(expandedAbout, 545 << 20) == new Recovery.Device("expanded", true, true), "paired expanded");
Reject(() => Recovery.CheckProfile(expandedAbout, (545 << 20) + 1), "expanded device capacity");
Reject(() => Recovery.CheckProfile(expandedAbout.Replace("571473920", "571473921")), "expanded advertised maximum");
Reject(() => Recovery.CheckProfile(expandedAbout.Replace("0#rsvd_2", "0#chainloader")), "expanded loader");
Reject(() => Recovery.CheckProfile(expandedAbout.Replace("33554432", "7340032")), "expanded kernel pad");
Reject(() => Recovery.CheckProfile(expandedAbout.Replace("/dev/mmcblk0p27", "PARTLABEL=rootfs")), "expanded rootarg");
string qwrtLocked = InstallChecks.Session(about, true, false);
string qwrtOpen = InstallChecks.Session(about, true, true);
Check(Recovery.CheckProfile(qwrtLocked) == new Recovery.Device("qwrt", true, true) &&
    Recovery.CheckProfile(qwrtOpen) == Recovery.CheckProfile(qwrtLocked), "unlock is not identity or boot readiness");
Reject(() => Recovery.CheckProfile(qwrtLocked.Replace("firmware_locked\":1", "firmware_locked\":0")), "QWRT missing lock");
Reject(() => Recovery.CheckProfile(qwrtOpen.Replace("qwrt_unlocked\":1", "qwrt_unlocked\":2")), "non-binary unlock");
Reject(() => Recovery.CheckProfile(qwrtOpen.Replace("/dev/mmcblk0p27", "PARTLABEL=rootfs")), "QWRT rootarg");
Reject(() => Recovery.CheckProfile(qwrtOpen, (129 << 20) + 1), "QWRT device capacity");
string locked = profileJson.Replace("locked\":0", "locked\":1")[..^1] +
    ",\"boot_ready\":0,\"boot_sha256\":\"\",\"install_block\":\"gpt\"}";
Check(Recovery.CheckProfile(locked) == new Recovery.Device("mainline", false, false, Block: "gpt"), "read-only geometry");
Reject(() => Recovery.CheckProfile(locked, 1024), "read-only firmware");
Reject(() => Recovery.CheckProfile(locked.Replace("locked\":1", "locked\":0")), "inconsistent lock");
Reject(() => Recovery.CheckProfile("{\"firmware_locked\":1," + about[1..]), "ambiguous device lock");
Check(!Recovery.CheckProfile(about.Replace("sbe_api\":4", "sbe_api\":3")).Paired, "API 3 backup only");
Check(Recovery.CheckProfile(InstallChecks.Large(about), 1024 << 20).Paired, "large device capacity");
Reject(() => Recovery.CheckProfile(about, (129 << 20) + 1), "mainline device capacity");
var englishPage = FakeDevice.Page.Replace("SBE1V1K 恢复中心", "<meta name=\"sbe-recovery\" content=\"SBE1V1K\">Recovery");
Check(Recovery.IsPage(englishPage) && !Recovery.IsPage(englishPage.Replace("SBE1V1K", "other")) &&
      !Recovery.IsPage(englishPage.Replace("partition-select", "missing")), "language-neutral recovery page");
Check(Recovery.IsPage(FakeDevice.Page) && !Recovery.IsPage(FakeDevice.Page.Replace("firmware-actions", "missing")) &&
    !Recovery.IsPage(FakeDevice.Page.Replace("backup-button", "missing")) &&
    !Recovery.IsPage("<html>U-Boot</html>"), "recovery page markers");
string[] routes = ["/about", "/partitions", "/backup/boot0.bin", "/backup/boot1.bin",
    .. Enumerable.Range(1, 26).Select(i => $"/backup/partition-{i}.bin"), "/backup/partition-40.bin"];
string[] names = ["emmc-boot0.img", "emmc-boot1.img",
    .. Layout.Mainline.Take(26).Select((p, i) => $"p{i+1:00}-{p.Name.Replace(':', '_')}.img"), "p40-rsvd_2.img"];
Check(live.Images.Select(p => p.FileName).SequenceEqual(names), "canonical image names");
// Independent physical LBAs; p30 is absent, p36 onwards match mainline.
object Partition(int number, string name, long start, long blocks) => new {
    id = $"partition-{number}", kind = "gpt", path = $"/backup/partition-{number}.bin", number,
    name, start, blocks, block_size = 512, size = blocks * 512
};
object[] expandedRows = [.. rows.Take(26), Partition(25, "stock_hlos", 81954, 14336), rows[27],
    Partition(27, "rootfs", 110626, 1048576), Partition(28, "0:HLOS", 1159202, 65536),
    Partition(29, "rootfs_data", 1224738, 2097152), Partition(31, "econfig", 3321890, 16384),
    Partition(32, "edata", 3338274, 32768), Partition(33, "log", 3371042, 262144),
    Partition(34, "persist", 3633186, 32768), Partition(35, "usr_app", 3665954, 1482752), .. rows.Skip(37)];
string expandedJson = Table(expandedRows);
var fullExpanded = Layout.Parse(expandedJson, full: true, profile: "expanded");
Check(fullExpanded.CanMainline && fullExpanded.Images.Count == 44 && fullExpanded.TotalBytes == all.TotalBytes &&
    fullExpanded.Images[26] == new BackupImage("/backup/partition-25.bin", "p25-stock_hlos.img", 7L << 20) &&
    fullExpanded.Images[28] == new BackupImage("/backup/partition-27.bin", "p27-rootfs.img", 512L << 20) &&
    fullExpanded.Images[29] == new BackupImage("/backup/partition-28.bin", "p28-0_HLOS.img", 32L << 20) &&
    fullExpanded.Images[30] == new BackupImage("/backup/partition-29.bin", "p29-rootfs_data.img", 1L << 30) &&
    fullExpanded.Images.Skip(36).SequenceEqual(all.Images.Skip(37)) && fullExpanded.Images[42].Size == 9850846L * 512,
    "expanded full map skips p30 and preserves p42 user_data");
string[] expandedNames = [.. names];
expandedNames[26] = "p25-stock_hlos.img";
var criticalExpanded = Layout.Parse(expandedJson, profile: "expanded");
Check(criticalExpanded.Images.Select(p => p.FileName).SequenceEqual(expandedNames) && criticalExpanded.TotalBytes == live.TotalBytes &&
    Layout.Parse(expandedJson, profile: "expanded", criticalOnly: true).Images.SequenceEqual(criticalExpanded.Images), "expanded critical p25 and p40");
Reject(() => Layout.Parse(expandedJson), "expanded is not mainline");
Reject(() => Layout.Parse(expandedJson.Replace("stock_hlos", "0:HLOS"), profile: "expanded"), "expanded stale p25");
Reject(() => Layout.Parse(expandedJson.Replace("\"0:HLOS\"", "\"kernel\""), profile: "expanded"), "expanded wrong kernel");
Reject(() => Layout.Parse(Table(expandedRows.Take(31).Append(rows[31]).Concat(expandedRows.Skip(31))), profile: "expanded"), "expanded must omit p30");
Reject(() => Layout.Parse(Table(expandedRows.Take(30).Append(Partition(29, "rootfs_data", 1224738, 1048576))
    .Concat(expandedRows.Skip(31))), profile: "expanded"), "expanded short p29");
Reject(() => Layout.Parse(expandedJson.Replace("partition-31", "partition-30"), profile: "expanded"), "expanded compact route");
Reject(() => Layout.Parse(expandedJson.Replace("\"number\":31,", "\"number\":30,"), profile: "expanded"), "expanded compact number");
Reject(() => Layout.Parse(expandedJson.Replace("user_data", "other"), profile: "expanded"), "expanded p42 label");
Reject(() => Layout.Parse(json, profile: "large"), "wrong post-migration map");
var largeRows = rows.Take(28).ToList();
sector = 110626;
foreach (var (label, blocks) in new[] { ("chainloader",8192L), ("kernel",65536L), ("rootfs",2097152L), ("rootfs_data",12988349L) })
{
    int number = largeRows.Count - 1;
    largeRows.Add(new { id = $"partition-{number}", kind = "gpt", path = $"/backup/partition-{number}.bin", number,
        name = label, start = sector, blocks, block_size = 512, size = blocks * 512 });
    sector += blocks;
}
string largeJson = Table(largeRows);
var fullLarge = Layout.Parse(largeJson, full: true, profile: "large");
Check(fullLarge.Images.Count == 32 && fullLarge.CanMainline, "full YYH large map");
long tooSmall = Layout.Mainline.Sum(p => p.Blocks) + 34 - 2281506;
string smallMap = largeJson.Replace("12988349", tooSmall.ToString())
    .Replace((12988349L * 512).ToString(), (tooSmall * 512).ToString());
Check(!Layout.Parse(smallMap, profile: "large").CanMainline, "no space for p43");
Reject(() => Layout.Parse(Table(largeRows.Append(rows[^1])), profile: "large"), "large stale GPT tail");
var maps = new InstallChecks.Maps(json, expandedJson, largeJson);
var sandbox = Directory.CreateTempSubdirectory();
try
{
    Recovery.CheckFolder(sandbox.FullName);
    Check(!sandbox.EnumerateFileSystemInfos().Any(), "write probe cleaned up");
    try { Recovery.CheckFolder(sandbox.FullName, required: long.MaxValue); throw new Exception("accepted insufficient space"); }
    catch (IOException ex) when (ex.Message.Contains("空间")) { Check(true, "insufficient space"); }
    var missing = sandbox.CreateSubdirectory("removed");
    missing.Delete();
    try { Recovery.CheckFolder(missing.FullName); throw new Exception("recreated missing destination"); }
    catch (IOException) { Check(!Directory.Exists(missing.FullName), "directory disappeared before boot"); }
    var removed = sandbox.CreateSubdirectory("removed-after-identification");
    Recovery.CheckFolder(removed.FullName);
    var probe = new FakeDevice(about, json, routes, names, "");
    using (var client = new HttpClient(probe) { BaseAddress = new Uri(Recovery.Home) })
    {
        try
        {
            await Recovery.Save(client, removed.FullName, _ => { }, () => removed.Delete(), (_, _) => { }, CancellationToken.None);
            throw new Exception("accepted a destination removed after identification");
        }
        catch (Recovery.FolderUnavailable ex)
        {
            Check(ex.InnerException is IOException && probe.Calls == 2 && !Directory.Exists(removed.FullName),
                "report invalid destination after inventory, before any partition download");
        }
    }
    foreach (string fault in new[] { "old-page", "inventory" })
    {
        var device = new FakeDevice(about, json, routes, names, fault);
        using var client = new HttpClient(device) { BaseAddress = new Uri(Recovery.Home) };
        bool ready = false;
        try
        {
            await Recovery.Save(client, sandbox.FullName, _ => { }, () => ready = true, (_, _) => { }, CancellationToken.None);
            throw new Exception("accepted broken recovery");
        }
        catch (Recovery.Incompatible) when (fault == "old-page")
        {
            Check(!ready && device.Calls == 0, "wrong page: stop before release and inventory");
        }
        catch (InvalidDataException ex) when (fault == "inventory" && ex.Message.Contains("HTTP 503"))
        {
            Check(ready && device.Probes == 2 && device.Calls == 2, "retry busy home only, not inventory");
        }
    }
    string[] invalidProfiles = ["{}", qwrtOpen.Replace("qwrt_unlocked\":1", "qwrt_unlocked\":true"),
        qwrtLocked.Replace("qwrt_unlocked\":0", "qwrt_unlocked\":\"0\""), about.Replace("mainline", "large"), about.Replace("locked\":0", "locked\":1"),
        about.Replace("7340032", "33554432"), about.Replace("/dev/mmcblk0p27", "PARTLABEL=rootfs"),
        about.Replace("0#rsvd_2", "0#chainloader"), about.Replace("firmware_locked", "missing"),
        about.Replace("u_boot", "missing"), about.Replace("U-Boot test", " "), about.Replace("\"U-Boot test\"", "true"),
        about.Replace("firmware_max", "missing"), about.Replace("135266304", "0"), about.Replace("135266304", "-1"),
        about.Replace("135266304", "1.5"),
        about.Replace("135266304", "135266305"), about.Replace("135266304", "\"135266304\"")];
    foreach (var (profile, table, calls) in invalidProfiles.Select(value => (value, json, 1))
        .Append((expandedAbout, json, 2)).Append((about, expandedJson, 2))
        .Append((about, "[", 2)).Append((about, json.Replace("rsvd_2", "other"), 2)))
    {
        var device = new FakeDevice(profile, table, routes, names, "");
        using var client = new HttpClient(device) { BaseAddress = new Uri(Recovery.Home) };
        try
        {
            await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
            throw new Exception("accepted incompatible recovery");
        }
        catch (Recovery.Incompatible ex)
        {
            Check(ex.Message.Contains(calls == 1 ? "/about" : "/partitions"), "identify failed endpoint");
            Check(device.Calls == calls && !sandbox.EnumerateFileSystemInfos().Any(), "incompatible: no backup requests");
        }
    }
    // Unselected tail labels are not prerequisites for a locked critical backup.
    {
        string changedTail = json.Replace("rsvd_3", "vendor_tail");
        Reject(() => Layout.Parse(changedTail), "changed install map");
        Reject(() => Layout.Parse(changedTail, full: true, criticalOnly: true), "changed full backup map");
        Reject(() => Layout.Parse(changedTail.Replace("rsvd_2", "other"), criticalOnly: true), "changed boot partition");
        Reject(() => Layout.Parse(changedTail.Replace("\"start\":5201954,", "\"start\":5201953,"), criticalOnly: true), "shifted boot partition");
        foreach (var (profile, table, offerCritical) in new[] {
            (locked, changedTail, true), (about, changedTail, false),
            (locked.Replace("gpt", "env_crc"), changedTail, false),
            (locked, changedTail.Replace("rsvd_2", "other"), false),
            (locked, changedTail.Replace("partition-42.bin", "other.bin"), false),
            (locked, changedTail.Replace("0:ART", "other"), false) })
        {
            var fullProbe = new FakeDevice(profile, table, routes, names, "");
            using var http = new HttpClient(fullProbe) { BaseAddress = new Uri(Recovery.Home) };
            try
            {
                await Recovery.SaveCritical(http, sandbox.FullName, _ => { }, CancellationToken.None, full: true);
                throw new Exception("silently downgraded a full backup");
            }
            catch (Recovery.CriticalOnly ex) when (offerCritical)
            {
                Check(ex.Text.Zh.Contains("关键分区") && ex.Text.En.Contains("Critical partitions"), "offer critical backup only");
            }
            catch (Recovery.Incompatible) when (!offerCritical) { }
            Check(fullProbe.Calls == 2 && !sandbox.EnumerateFileSystemInfos().Any(), "no download before explicit scope change");
        }
        var device = new FakeDevice(locked, changedTail, routes, names, "");
        using var client = new HttpClient(device) { BaseAddress = new Uri(Recovery.Home) };
        var snapshot = await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
        Check(!snapshot.Device.Paired && !snapshot.CanMainline && device.Calls == routes.Length, "locked critical backup only");
        Directory.Delete(snapshot.Folder, true);
    }
    // Stream across 4 GiB without materializing a partition or writing it to disk.
    var big = all.Images[43] with { Size = (1L << 32) + 512 };
    using (var client = new HttpClient(new FullDevice([big], false)) { BaseAddress = new Uri(Recovery.Home) })
    {
        long measured = 0;
        var meter = new Recovery.ByteProgress(big.Size, (n, _) => measured = n);
        string digest = await Recovery.Download(client, Stream.Null, big, new byte[131072], CancellationToken.None, progress: meter);
        meter.Finish();
        Check(measured == big.Size && digest.Length == 64, "stream beyond 4 GiB without wrapping");
    }
    // Keep every full-layout route and filename, but serve one sector per image.
    foreach (var (layout, profile, table) in new[] { (all, about, json), (fullExpanded, expandedAbout, expandedJson),
        (fullLarge, InstallChecks.Large(about), largeJson) })
    foreach (bool truncate in new[] { false, true })
    {
        var images = layout.Images.Select(item => item with { Size = 512 }).ToArray();
        var device = new FullDevice(images, truncate);
        using var client = new HttpClient(device) { BaseAddress = new Uri(Recovery.Home) };
        string folder = sandbox.CreateSubdirectory(Guid.NewGuid().ToString()).FullName;
        var progress = new List<(long, long)>();
        try
        {
            var saved = await Recovery.SavePartitions(client, folder, _ => { }, CancellationToken.None,
                (n, total) => progress.Add((n, total)), full: true, images,
                (profile, table, Recovery.CheckProfile(profile), layout.CanMainline));
            Check(!truncate && Directory.GetDirectories(folder).Single() == saved.Folder &&
                Path.GetFileName(saved.Folder).StartsWith("SBE1V1K-Partitions-") && !saved.Folder.EndsWith(".partial") &&
                saved.Manifest.Select(row => row.FileName).SequenceEqual(images.Select(item => item.FileName)
                    .Prepend("partitions.json").Prepend("about.json").Append("SHA256SUMS")) &&
                File.ReadAllLines(Path.Combine(saved.Folder, "SHA256SUMS")).Length == images.Length + 2,
                "full backup published with all images and inventories");
            await saved.VerifyAsync();
        }
        catch (InvalidDataException ex) when (truncate && ex.Message.Contains("备份下载不完整：" + images[^1].FileName))
        {
            Check(Directory.GetDirectories(folder).Single().EndsWith(".partial"), "short final partition not published");
        }
        long totalBytes = images.Sum(item => item.Size);
        Check(device.Calls == images.Length && progress[0] == (512, totalBytes) &&
            progress.All(p => p.Item2 == totalBytes && p.Item1 <= totalBytes) &&
            progress.Zip(progress.Skip(1)).All(pair => pair.First.Item1 < pair.Second.Item1) &&
            (progress[^1].Item1 == totalBytes) == !truncate, "full backup GETs and byte progress");
    }
    foreach (string variant in new[] { "tail", "gap", "compact" })
    {
        string profile = InstallChecks.Factory(variant);
        bool missingSlot = variant != "tail";
        int slot = variant == "compact" ? 39 : 40;
        var factoryRows = rows.Take(27).ToList();
        long start = 96290;
        for (int i = 25; i < Layout.Mainline.Length; i++)
        {
            var (name, length) = Layout.Mainline[i];
            long blocks = length == 0 ? 20480 : length;
            int number = i + (variant == "compact" ? 0 : 1);
            if (!missingSlot || i != 25)
                factoryRows.Add(new { id = $"partition-{number}", kind = "gpt", path = $"/backup/partition-{number}.bin",
                    number, name, start, blocks, block_size = 512, size = blocks * 512 });
            start += blocks;
        }
        string table = Table(factoryRows);
        Check(start == 15269888 && Layout.Parse(table, full: true, profile: "factory", factory: variant).Images.Count == factoryRows.Count,
            "OEM factory inventory " + variant);
        Reject(() => Layout.Parse(table.Replace("110626", "110625"), profile: "factory", factory: variant), "overlapping factory rootfs");
        Reject(() => Layout.Parse(table, profile: "factory", factory: missingSlot ? "tail" : "gap"), "changed factory variant");
        Reject(() => Recovery.CheckProfile(profile.Replace("locked\":1", "locked\":0")), "unlocked factory");
        Check(!Recovery.CheckProfile(profile.Replace(BootPins.SecondSha, "wrong")).Paired, "unpaired factory backup only");
        if (variant == "tail")
        {
            string blockedProfile = profile.Replace(BootPins.SecondSha, "")[..^1] + ",\"install_block\":\"env_crc\"}";
            var readOnly = new FakeDevice(blockedProfile, table, routes, names, "");
            using var backupClient = new HttpClient(readOnly) { BaseAddress = new Uri(Recovery.Home) };
            var snapshot = await Recovery.SaveCritical(backupClient, sandbox.FullName, _ => { }, CancellationToken.None);
            Check(snapshot.Device == new Recovery.Device("factory", false, false, "tail", "env_crc"), "OEM backup without write permission");
            Directory.Delete(snapshot.Folder, true);
        }
        var fake = new FakeDevice(profile, table,
            [.. routes.Take(missingSlot ? 29 : 30), $"/backup/partition-{slot}.bin"],
            [.. names.Take(missingSlot ? 27 : 28), $"p{slot}-rsvd_2.img"], "");
        using var client = new HttpClient(fake) { BaseAddress = new Uri(Recovery.Home) };
        var saved = await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
        Check(saved.Device == new Recovery.Device("factory", false, true, variant), "paired OEM source");
        await InstallChecks.FactoryInstall(saved, table, maps, about, Check);
    }
    var qwrtDevice = new FakeDevice(qwrtLocked, json, routes, names, "");
    using (var client = new HttpClient(qwrtDevice) { BaseAddress = new Uri(Recovery.Home) })
    {
        var saved = await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
        Check(saved.Device.Profile == "qwrt" && saved.Device.Ready && saved.Manifest.Any(r => r.FileName == "p40-rsvd_2.img"),
            "locked QWRT critical backup");
        await InstallChecks.QwrtInstall(saved, maps, about, Check);
    }
    var expandedDevice = new FakeDevice(expandedAbout, expandedJson, routes, expandedNames, "");
    using (var client = new HttpClient(expandedDevice) { BaseAddress = new Uri(Recovery.Home) })
    {
        var saved = await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
        Check(saved.Device == new Recovery.Device("expanded", true, true) &&
            saved.Manifest.Single(r => r.FileName == "p25-stock_hlos.img").Size == 7 << 20 &&
            saved.Manifest.Single(r => r.FileName == "p40-rsvd_2.img").Size == 32 << 20, "expanded critical backup");
        await InstallChecks.Run(saved, maps, about, Check);
    }
    var largeDevice = new FakeDevice(InstallChecks.Large(about), largeJson,
        [.. routes[..^1], "/backup/partition-27.bin"], [.. names[..^1], "p27-chainloader.img"], "");
    using (var client = new HttpClient(largeDevice) { BaseAddress = new Uri(Recovery.Home) })
    {
        var saved = await Recovery.SaveCritical(client, sandbox.FullName, _ => { }, CancellationToken.None);
        Check(saved.Device == new Recovery.Device("large", true, true) &&
            saved.Manifest.Single(r => r.FileName == "p27-chainloader.img").Size == 4194304, "large critical backup");
        await InstallChecks.Run(saved, maps, about, Check);
    }
    foreach (string fault in new[] { "status", "filename", "encoding", "length", "short", "cancel", "" })
    {
        string folder = sandbox.CreateSubdirectory(fault == "" ? "success" : fault).FullName;
        var device = new FakeDevice(about, json, routes, names, fault);
        using var client = new HttpClient(device) { BaseAddress = new Uri(Recovery.Home) };
        using var stop = new CancellationTokenSource();
        var progress = new List<(long, long)>();
        try
        {
            bool ready = false;
            var backup = await Recovery.Save(client, folder, _ =>
            {
                if (fault == "cancel" && device.Calls >= 3) stop.Cancel();
                if (fault == "" && Directory.EnumerateDirectories(folder).Any(dir => !dir.EndsWith(".partial"))) stop.Cancel();
            }, () => ready = true, (completed, total) => progress.Add((completed, total)), stop.Token);
            string saved = backup.Folder;
            Check(ready && stop.IsCancellationRequested && Directory.Exists(saved), "cancellation after publish keeps success");
            long totalBytes = backup.Manifest.Where(row => row.FileName.EndsWith(".img")).Sum(row => row.Size);
            Check(progress[0] == (131072, totalBytes) && progress[^1] == (totalBytes, totalBytes) &&
                progress.All(p => p.Item2 == totalBytes) &&
                progress.Zip(progress.Skip(1)).All(pair => pair.First.Item1 < pair.Second.Item1),
                "progress inside first partition through final flush");
            Check(fault == "" && device.Calls == routes.Length && !saved.EndsWith(".partial"), "only expected GETs and atomic publish");
            var sums = File.ReadAllLines(Path.Combine(saved, "SHA256SUMS"));
            Check(sums.Length == 31 && Directory.GetFiles(saved, "*.img").Length == 29, "29 images plus two inventories");
            foreach (var file in names.Append("about.json").Append("partitions.json"))
            {
                using var input = File.OpenRead(Path.Combine(saved, file));
                string digest = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
                if (!sums.Contains($"{digest}  {file}")) throw new Exception("bad saved checksum: " + file);
            }
            await backup.VerifyAsync();
            Check(true, "published backup verifies");
            await InstallChecks.Run(backup, maps, about, Check);
            foreach (string file in new[] { "about.json", "partitions.json", names[0], names[^1], "SHA256SUMS" })
            {
                string path = Path.Combine(saved, file);
                byte[] data = File.ReadAllBytes(path);
                if (file == names[0]) File.Delete(path);
                else if (file == "partitions.json") File.WriteAllBytes(path, data[..^1]);
                else
                {
                    data[0] ^= 1;
                    File.WriteAllBytes(path, data);
                    data[0] ^= 1;
                }
                try
                {
                    var bytes = InstallChecks.Archive();
                    await Recovery.Install(client, backup, new Images.Package(bytes, Images.Inspect(bytes)),
                        Recovery.Plan.Mainline, (_, _, _) => { }, CancellationToken.None);
                    throw new Exception("accepted changed backup: " + file);
                }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                {
                    Check(device.Calls == routes.Length && ex.Message.Contains(file) &&
                        (ex is FileNotFoundException || UiText.Error(ex).En.Contains("SHA-256")),
                        "changed backup blocked install: " + file);
                }
                File.WriteAllBytes(path, data);
            }
            // A matching, edited SHA256SUMS cannot authorize a same-length replacement.
            string imagePath = Path.Combine(saved, names[0]);
            string sumsPath = Path.Combine(saved, "SHA256SUMS");
            byte[] imageBytes = File.ReadAllBytes(imagePath);
            imageBytes[0] ^= 1;
            File.WriteAllBytes(imagePath, imageBytes);
            string forged = Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant();
            File.WriteAllLines(sumsPath, sums.Select(line => line.EndsWith("  " + names[0]) ? $"{forged}  {names[0]}" : line));
            try { await backup.VerifyAsync(); throw new Exception("trusted an edited checksum file"); }
            catch (InvalidDataException ex) { Check(ex.Message.Contains(names[0]), "verify images against the in-memory manifest"); }
            imageBytes[0] ^= 1;
            File.WriteAllBytes(imagePath, imageBytes);
            File.WriteAllLines(sumsPath, sums);
            await backup.VerifyAsync();
        }
        catch (InvalidDataException) when (fault != "" && fault != "cancel") { }
        catch (OperationCanceledException) when (fault == "cancel" && stop.IsCancellationRequested) { }
        if (fault != "")
            // Cancellation is requested at the start of the second partition, after the first flush.
            Check((fault is "cancel" or "short" ? progress.Count > 0 && progress.All(p => p.Item1 <= 4194304 && p.Item1 < p.Item2)
                    : progress.Count == 0) && device.Calls == 3 &&
                  Directory.GetDirectories(folder).Single().EndsWith(".partial"),
                "failed backup not published: " + fault);
    }
}
finally { sandbox.Delete(true); }
Console.WriteLine($"{count} offline checks passed");

sealed class ZeroPartition(long length) : MemoryStream
{
    long remaining = length;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int n = (int)Math.Min(remaining, buffer.Length);
        buffer.Span[..n].Clear();
        remaining -= n;
        return ValueTask.FromResult(n);
    }
}

sealed class FullDevice(BackupImage[] images, bool truncate) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var item = images[Calls++];
        if (request.Method != HttpMethod.Get || request.RequestUri?.PathAndQuery != item.Route)
            throw new Exception("Unexpected full backup operation");
        var body = new byte[truncate && Calls == images.Length ? 511 : 512];
        body[0] = (byte)Calls;
        HttpContent content = item.Size > uint.MaxValue ? new StreamContent(new ZeroPartition(item.Size)) : new ByteArrayContent(body);
        content.Headers.ContentLength = item.Size;
        content.Headers.ContentType = new("application/octet-stream");
        content.Headers.ContentDisposition = new("attachment") { FileName = "sbe1v1k-" + item.FileName };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

sealed class FakeDevice(string about, string json, string[] routes, string[] names, string fault) : HttpMessageHandler
{
    public const string Page = """SBE1V1K 恢复中心 U-Boot id="partition-select" id="backup-button" id="firmware-actions" /partitions /about""";
    public int Calls { get; private set; }
    public int Probes { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == Recovery.Home && Calls == 0)
        {
            if (++Probes == 1 && fault == "inventory")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            string page = fault == "old-page" ? Page.Replace("partition-select", "missing") : Page;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page) });
        }
        int n = Calls++;
        if (request.Method != HttpMethod.Get || n >= routes.Length ||
            request.RequestUri?.AbsoluteUri != "http://172.16.252.1" + routes[n])
            throw new Exception("Unexpected recovery operation");
        if (n == 1 && fault == "inventory") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        if (n < 2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(n == 0 ? about : json) });
        int bytes = n < 4 || names[n - 2] == "p27-chainloader.img" ? 4194304 : checked((int)Layout.Mainline[n == routes.Length - 1 ? 39 : n - 4].Blocks * 512);
        byte[] body = new byte[fault == "short" ? bytes - 1 : bytes];
        body[0] = (byte)n;
        var content = new ByteArrayContent(body);
        content.Headers.ContentLength = fault == "length" ? bytes + 1 : bytes;
        content.Headers.ContentType = new("application/octet-stream");
        string name = fault == "filename" ? names[1] : names[n - 2];
        content.Headers.ContentDisposition = new("attachment") { FileName = $"\"sbe1v1k-{name}\"" };
        if (fault == "encoding") content.Headers.ContentEncoding.Add("gzip");
        return Task.FromResult(new HttpResponseMessage(fault == "status" ? HttpStatusCode.Conflict : HttpStatusCode.OK)
            { Content = content });
    }
}
