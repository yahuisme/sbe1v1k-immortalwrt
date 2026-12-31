using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant;

internal static partial class Recovery
{
    const string Address = "172.16.252.1";
    public const string Home = "http://" + Address + "/";
    internal sealed class Incompatible(UiText message, Exception? cause = null) : UiException(message, cause) { }

    internal sealed class CriticalOnly() : UiException(new UiText(
        "非关键分区名称不符，无法备份所有分区。请改选「备份关键分区」，勿刷写。",
        "A noncritical partition name differs. Select Critical partitions instead. Do not flash.")) { }

    public static bool IsPage(string html) =>
        (html.Contains("<meta name=\"sbe-recovery\" content=\"SBE1V1K\">", StringComparison.Ordinal) ||
         html.Contains("SBE1V1K 恢复中心", StringComparison.Ordinal)) &&
        html.Contains("U-Boot", StringComparison.OrdinalIgnoreCase) &&
        html.Contains("id=\"partition-select\"", StringComparison.Ordinal) &&
        html.Contains("id=\"backup-button\"", StringComparison.Ordinal) &&
        html.Contains("id=\"firmware-actions\"", StringComparison.Ordinal) &&
        html.Contains("/partitions", StringComparison.Ordinal) && html.Contains("/about", StringComparison.Ordinal);

    // Session authorization is deliberately not part of backup identity.
    internal sealed record Device(string Profile, bool Ready, bool Paired, string Factory = "", string Block = "")
    {
        public bool Large => Profile == "large";
        // Only QWRT and mainline share a GPT. Profile identity still differs.
        static string Geometry(string profile) => profile == "qwrt" ? "mainline" : profile;
        public bool ChangesGeometry(string target) => Factory != "" || Geometry(Profile) != Geometry(target);
    }

    // GetProperty otherwise accepts the last occurrence of a conflicting field.
    internal static void RequireUniqueFields(JsonElement data)
    {
        var names = new HashSet<string>();
        foreach (var field in data.EnumerateObject())
            if (!names.Add(field.Name)) throw new UiText("设备响应字段重复。",
                "Duplicate field in device response.").Invalid();
    }

    internal static Device CheckProfile(string json, int bytes = 0) => CheckProfile(json, bytes, out _);

    static Device CheckProfile(string json, int bytes, out bool qwrtUnlocked)
    {
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement;
        RequireUniqueFields(data);
        string? layout = data.GetProperty("layout").GetString();
        bool large = layout == "large";
        // Older recovery pages have no QWRT grant. Never infer one from boot_ready.
        int grant = data.TryGetProperty("qwrt_unlocked", out var unlock) ? unlock.GetInt32() : 0;
        if (grant is not (0 or 1)) throw new UiText("QWRT 解锁状态无效。", "Invalid QWRT unlock state.").Invalid();
        qwrtUnlocked = grant == 1;
        string? factory = data.TryGetProperty("factory_source", out var variant) ? variant.GetString() : "";
        if (layout == "unknown") throw new UiText("未识别到受支持的分区布局。",
            "Unsupported partition layout.").Invalid();
        string block = data.TryGetProperty("install_block", out var reason) ? reason.GetString() ?? "invalid" : "";
        bool blocked = block != "";
        if (blocked && (bytes != 0 || data.GetProperty("sbe_api").GetInt32() != 4 ||
            data.GetProperty("boot_ready").GetInt32() != 0 || data.GetProperty("boot_sha256").GetString() != ""))
            throw new UiText("写入锁与引导状态不符。",
                "Write lock conflicts with bootloader status.").Invalid();
        if (layout == "factory")
        {
            // Locked to direct flashing. Only the paired full-install path can migrate it.
            if (factory is not ("tail" or "gap" or "compact") || bytes != 0 ||
                data.GetProperty("sbe_api").GetInt32() != 4 || data.GetProperty("boot_ready").GetInt32() != 0 ||
                data.GetProperty("firmware_locked").GetInt32() != 1 || data.GetProperty("firmware_max").GetInt64() != 0 ||
                data.GetProperty("kernel_pad").GetInt64() != 0 || data.GetProperty("rootarg").GetString() != "" ||
                data.GetProperty("uboot_part").GetString() != "" || string.IsNullOrWhiteSpace(data.GetProperty("u_boot").GetString()))
                throw new UiText("原厂布局未通过迁移检查。",
                    "Stock layout failed migration checks.").Invalid();
            return new(layout, false, data.GetProperty("boot_sha256").GetString() == BootPins.SecondSha, factory, block);
        }
        if (factory != "") throw new UiText("布局与迁移状态冲突。",
            "Layout conflicts with migration status.").Invalid();
        // Backup-only also works with earlier project recovery pages. Never write to those.
        long max = data.GetProperty("firmware_max").GetInt64();
        var limits = Images.Limits(layout ?? "");
        if (string.IsNullOrWhiteSpace(data.GetProperty("u_boot").GetString()) || max <= 0 || max < bytes || max > limits.Total ||
            layout is not ("mainline" or "expanded" or "large" or "qwrt") ||
            data.GetProperty("kernel_pad").GetInt64() != limits.Kernel ||
            data.GetProperty("rootarg").GetString() != (large ? "PARTLABEL=rootfs" : "/dev/mmcblk0p27") ||
            data.GetProperty("uboot_part").GetString() != (large ? "0#chainloader" : "0#rsvd_2") ||
            data.GetProperty("firmware_locked").GetInt32() != (blocked || layout == "qwrt" && !qwrtUnlocked ? 1 : 0))
            throw new UiText("恢复环境、容量或分区布局不符，停止安装。",
                "Unexpected recovery environment, capacity or layout. Installation stopped.").Invalid();
        int ready = data.TryGetProperty("boot_ready", out var state) ? state.GetInt32() : -1;
        bool paired = ready is 0 or 1 && data.TryGetProperty("sbe_api", out var api) && api.GetInt32() == 4 &&
            data.TryGetProperty("boot_sha256", out var pin) && pin.GetString() == BootPins.SecondSha;
        return new(layout, paired && ready == 1, paired, Block: block);
    }

    static HttpClient Client(Link link) => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        ConnectCallback = async (_, token) =>
        {
            link.Check();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(link.Index));
                socket.Bind(new IPEndPoint(Link.Boot, 0));
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(Address), 80), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    }) { BaseAddress = new Uri(Home), Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024 };

    static bool GatewayError(HttpStatusCode code) =>
        code is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    static async Task<string> Read(HttpClient client, string path, CancellationToken token, bool install = false)
    {
        using var response = await client.GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new Incompatible(new UiText($"恢复页缺少 {path}。", $"Missing recovery endpoint: {path}."));
        if ((path == "/" || install) && GatewayError(response.StatusCode))
            response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new UiText($"恢复页请求失败：{path} HTTP {(int)response.StatusCode}。",
                $"Recovery request failed: {path} HTTP {(int)response.StatusCode}.").Invalid();
        return await response.Content.ReadAsStringAsync(token);
    }

    static async Task WaitPage(HttpClient client, CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            try
            {
                string html = await Read(client, "/", probe.Token);
                if (!IsPage(html)) throw new Incompatible(new UiText("未识别到 SBE1V1K 恢复页。", "SBE1V1K recovery page not recognized."));
                return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!probe.IsCancellationRequested) { }
            await Task.Delay(1500, probe.Token);
        }
    }

    public static async Task<Backup> Save(Link link, string folder, Action<UiText> log, Action pageReady,
        Action<long, long> progress, CancellationToken token, bool full = false)
    {
        using var client = Client(link);
        return await Save(client, folder, log, pageReady, progress, token, full);
    }

    internal static async Task<Backup> Save(HttpClient client, string folder, Action<UiText> log, Action pageReady,
        Action<long, long> progress, CancellationToken token, bool full = false)
    {
        log(new UiText("正在识别 ", "Checking ") + Home);
        await WaitPage(client, token);
        pageReady();
        log(new UiText("已识别恢复页。", "Recovery page recognized."));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(full ? 180 : 15));
        var saved = await SaveCritical(client, folder, log, lifetime.Token, progress, full);
        log(new UiText("备份已保存：", "Backup saved to: ") + saved.Folder);
        return saved;
    }

    static DriveInfo CheckLocation(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder[1] != ':')
            throw new UiText("请选择现有的本地固定磁盘目录。",
                "Choose an existing folder on a local fixed drive.").Io();
        var drive = new DriveInfo(folder);
        if (drive.DriveType != DriveType.Fixed) throw new UiText("请选择本地固定磁盘。",
            "Choose a local fixed drive.").Io();
        if (!Directory.Exists(folder)) throw new UiText("目录不存在或无法访问。",
            "Folder missing or inaccessible.").Io();
        // DriveInfo reports the drive root, not a mounted volume or a redirected directory.
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UiText("请选择非链接、不同步的本地目录。",
                    "Choose a local folder that is not synced or linked.").Io();
        return drive;
    }

    internal static void CheckFolder(string folder, bool full = false, long required = 0)
    {
        var drive = CheckLocation(folder);
        if (full && drive.DriveFormat is "FAT" or "FAT32")
            throw new UiText("备份所有分区请使用 NTFS 或 exFAT 磁盘。",
                "Use NTFS or exFAT to back up all partitions.").Io();
        required = Math.Max(required, full ? 9L << 30 : 256L << 20);
        if (drive.AvailableFreeSpace < required)
            throw new UiText($"磁盘空间不足，请预留至少 {Math.Ceiling(required / 1048576d)} MiB。",
                $"Not enough space. Free at least {Math.Ceiling(required / 1048576d)} MiB.").Io();

        string probe = Path.Combine(folder, $".sbe1v1k-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.WriteByte(1);
                file.Flush(flushToDisk: true);
            }
        }
        finally { File.Delete(probe); }
    }

    // Never trust filenames or checksums read back from an editable SHA256SUMS.
    internal sealed record Backup(string Folder, IReadOnlyList<(string FileName, long Size, string Digest)> Manifest, Device Device)
    {
        public bool CanMainline { get; init; } = true;

        public async Task VerifyAsync(CancellationToken token = default)
        {
            if (Manifest.Count == 0) throw new UiText("备份清单为空。",
                "Empty backup manifest.").Invalid();
            CheckLocation(Folder);
            foreach (var (name, size, digest) in Manifest)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(Folder, name);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new UiText("备份文件不能是链接：" + name,
                        $"Backup files cannot be links: {name}").Invalid();
                using var input = File.OpenRead(path);
                if (input.Length != size || Convert.ToHexString(await SHA256.HashDataAsync(input, token))
                    .ToLowerInvariant() != digest)
                    throw new UiText("备份长度或 SHA-256 不符，请勿刷写：" + name,
                        $"Backup size or SHA-256 mismatch. Do not flash: {name}").Invalid();
            }
        }
    }

    internal static async Task<Backup> SaveCritical(HttpClient client, string folder, Action<UiText> log,
        CancellationToken token, Action<long, long>? progress = null, bool full = false)
    {
        static T Validate<T>(UiText endpoint, string data, Func<string, T> parse)
        {
            try { return parse(data); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException
                or KeyNotFoundException or FormatException)
            {
                UiText reason = ex is InvalidDataException ? UiText.Error(ex) : new UiText("响应缺少必要字段或格式错误。", "Invalid response or missing fields.");
                throw new Incompatible(endpoint + new UiText("：", ": ") + reason, ex);
            }
        }
        string about = await Read(client, "/about", token);
        var device = Validate(new UiText("恢复环境 /about", "Recovery environment /about"), about, value => CheckProfile(value));
        string json = await Read(client, "/partitions", token);
        bool gptLocked = device.Block == "gpt" && !device.Paired;
        var layout = Validate(new UiText("分区清单 /partitions", "Partition list /partitions"), json, value => Layout.Parse(value, full, device.Profile, device.Factory,
            criticalOnly: gptLocked && !full, checkCriticalRetry: gptLocked && full && device.Factory == ""));
        return await SavePartitions(client, folder, log, token, progress, full, layout.Images,
            (about, json, device, layout.CanMainline));
    }

    // One counter per transfer, across partition boundaries. Report the first chunk
    // promptly and the final count only after the caller has finished the stream.
    internal sealed class ByteProgress(long total, Action<long, long>? report)
    {
        long bytes, next;

        public void Add(int count)
        {
            bytes += count;
            long now = Environment.TickCount64;
            if (bytes == total || now < next) return;
            next = now + 200;
            report?.Invoke(bytes, total);
        }

        public void Finish() => report?.Invoke(bytes, total);
    }

    internal sealed class FolderUnavailable(Exception cause) : UiException(UiText.Error(cause), cause) { }

    internal static async Task<Backup> SavePartitions(HttpClient client, string folder, Action<UiText> log,
        CancellationToken token, Action<long, long>? progress, bool full, IReadOnlyList<BackupImage> images,
        (string About, string Json, Device Device, bool CanMainline) inventory)
    {
        token.ThrowIfCancellationRequested();
        long total = images.Sum(item => item.Size);
        string final, temp;
        try
        {
            CheckFolder(folder, full, total + (64L << 20));
            string scope = full ? "Partitions" : "Critical";
            final = Path.Combine(folder, $"SBE1V1K-{scope}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            temp = Directory.CreateDirectory(final + ".partial").FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new FolderUnavailable(ex);
        }
        var sums = new List<(string FileName, long Size, string Digest)>();
        async Task SaveText(string name, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            await File.WriteAllBytesAsync(Path.Combine(temp, name), data, token);
            sums.Add((name, data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()));
        }
        log(new UiText($"备份 {images.Count} 个分区（{total / 1048576d:0.##} MiB）。未完成目录：{temp}", $"Backing up {images.Count} partitions ({total / 1048576d:0.##} MiB). Temporary folder: {temp}"));
        await SaveText("about.json", inventory.About);
        await SaveText("partitions.json", inventory.Json);

        // YYH serves a single backup stream at a time. Close it before the next GET.
        var transferred = new ByteProgress(total, progress);
        var buffer = new byte[131072];
        int index = 0;
        foreach (var item in images)
        {
            token.ThrowIfCancellationRequested();
            log($"[{++index}/{images.Count}] {item.FileName}");
            token.ThrowIfCancellationRequested();
            using var file = new FileStream(Path.Combine(temp, item.FileName), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, buffer.Length, true);
            string digest = await Download(client, file, item, buffer, token, progress: transferred);
            file.Flush(flushToDisk: true);
            sums.Add((item.FileName, item.Size, digest));
        }
        transferred.Finish();

        log(new UiText("正在回读分区和清单，核对 SHA-256…", "Reading back partitions and manifest to verify SHA-256…"));
        await SaveText("SHA256SUMS", string.Concat(sums.Select(row => $"{row.Digest}  {row.FileName}{Environment.NewLine}")));
        var backup = new Backup(temp, sums.AsReadOnly(), inventory.Device) { CanMainline = inventory.CanMainline };
        await backup.VerifyAsync(token);
        token.ThrowIfCancellationRequested();
        Directory.Move(temp, final);
        return backup with { Folder = final };
    }

    internal static async Task<string> Download(HttpClient client, Stream file, BackupImage item, byte[] buffer, CancellationToken token,
        bool install = false, ByteProgress? progress = null)
    {
        using var response = await client.GetAsync(item.Route, HttpCompletionOption.ResponseHeadersRead, token);
        if (install && GatewayError(response.StatusCode)) response.EnsureSuccessStatusCode();
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentEncoding.Count != 0 ||
            headers.ContentType?.MediaType != "application/octet-stream" || headers.ContentLength != item.Size ||
            headers.ContentDisposition?.FileName?.Trim('"') != "sbe1v1k-" + item.FileName)
            throw new UiText($"{item.FileName} 响应状态、格式、名称或长度异常。",
                $"{item.FileName}: unexpected response status, format, name or size.").Invalid();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            int n = await stream.ReadAsync(buffer.AsMemory(), idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (n == 0) break;
            received += n;
            if (received > item.Size) throw new UiText("下载超过分区清单上限。",
                "Download exceeds the size listed in the manifest.").Invalid();
            hash.AppendData(buffer, 0, n);
            await file.WriteAsync(buffer.AsMemory(0, n), token);
            progress?.Add(n);
        }
        if (received != item.Size) throw new UiText("备份下载不完整：" + item.FileName,
            $"Incomplete backup download: {item.FileName}").Invalid();
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}