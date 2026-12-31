using System.Globalization;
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
    internal enum Plan { SystemOnly, Mainline, Expanded, Qwrt }
    internal static string Target(Plan plan, Device source) => plan switch
    {
        Plan.SystemOnly => source.Profile,
        Plan.Mainline => "mainline",
        Plan.Expanded => "expanded",
        Plan.Qwrt => "qwrt",
        _ => throw new UiText("未知安装方式。", "Unknown installation mode.").Invalid()
    };

    internal sealed class QwrtLocked() : UiException(new UiText("QWRT 尚未解锁，未写入。", "QWRT is still locked. Nothing written.")) { }

    internal enum Phase { Check, Prepare, Upload, UploadAndWrite, Repartition, EraseBoot, WriteBoot,
        Confirm, Commit, Reconcile, AwaitWrite, EraseFirmware, WriteFirmware }
    internal sealed class Refused() : UiException(new UiText("设备拒绝了本次操作，未写入。",
        "The device rejected the request. Nothing was written.")) { }
    internal sealed class WriteFailed(bool boot = false, bool conflict = false) : UiException(conflict
        ? new UiText("设备报告的失败或拒绝状态与本次擦写信息不符。", "The reported failure or refusal conflicts with this operation’s write status.")
        : boot ? new UiText("设备报告分区表或引导写入失败，未提交固件。", "Partition table or bootloader write failed. Firmware not submitted.")
        : new UiText("设备报告固件写入失败，未安排自动重启。", "Firmware write failed. No automatic reboot scheduled."))
    {
        public UiText Title { get; } = conflict ? new UiText("设备写入状态矛盾", "Conflicting device write status")
            : new UiText("设备报告写入失败", "Device reports a write failure");
    }

    internal sealed class FirmwareInterrupted(Exception cause) : UiException(new UiText(
        "已开始擦写固件，但状态读取中断。", "Firmware flashing started, but status was lost."), cause) { }

    static bool TransientRead(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } => GatewayError(code),
        HttpRequestException http => (http.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded) &&
            (http.InnerException is null || TransientRead(http.InnerException)),
        HttpIOException io => io.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded,
        IOException or SocketException or OperationCanceledException or TimeoutException => true,
        _ => false
    };

    // Bound each GET (including the streamed ART body) without extending the
    // enclosing idle timer or install deadline. Validation and POSTs never retry.
    static async Task<string> InstallRead(Func<CancellationToken, Task<string>> get, CancellationToken token,
        int pollMs, bool fastPoll = false)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            // Success is visible for only 3 s before reboot. Leave the last GET
            // its full budget in case the device is still busy with an eMMC operation.
            read.CancelAfter(fastPoll && attempt < 3 ? 1500 : 45000);
            try
            {
                string value = await get(read.Token);
                read.Token.ThrowIfCancellationRequested();
                return value;
            }
            catch (Exception ex) when (attempt < 3 && !token.IsCancellationRequested && TransientRead(ex))
            {
                await Task.Delay(pollMs, token);
            }
        }
    }

    // Phase changes are synchronous safety barriers. Byte samples are display-only.
    internal delegate void InstallReport(Phase phase, long bytes = 0, long total = 0);

    // Keep the checked snapshot and fixed Content-Length. Never reopen the file,
    // buffer another copy or infer a device acknowledgement from a socket write.
    sealed class FirmwareContent(byte[] image, ByteProgress? progress, CancellationTokenSource? receipt) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = image.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            for (int offset = 0; offset < image.Length; )
            {
                int size = Math.Min(131072, image.Length - offset);
                await stream.WriteAsync(image.AsMemory(offset, size), token);
                offset += size;
                progress?.Add(size);
            }
            if (receipt != null)
            {
                // Do not charge connect or upload time against the 3 s reboot window.
                await stream.FlushAsync(token);
                receipt.CancelAfter(800);
            }
            progress?.Finish();
        }
    }

    public static async Task Install(Link link, Backup saved, Images.Package package, Plan plan, InstallReport report)
    {
        using var client = Client(link);
        client.Timeout = TimeSpan.FromMinutes(5);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        await Install(client, saved, package, plan, report, deadline.Token);
    }

    // One session, no parallel readers or write retries. Only the exact status of
    // the previous POST can arm its successor. Never infer refusal from a lost reply.
    internal static async Task Install(HttpClient client, Backup saved, Images.Package package, Plan plan,
        InstallReport report, CancellationToken token, int pollMs = 350)
    {
        var source = saved.Device;
        byte[] image = package.Bytes;
        bool keep = plan == Plan.SystemOnly;
        string target = Target(plan, source);
        bool large = target == "large";
        if (!source.Paired || (keep && (!source.Ready || source.Factory != "")) || (!large && !saved.CanMainline))
            throw new UiText("当前引导或分区布局不支持此操作。",
                "The current bootloader or layout does not support this operation.").Invalid();
        string suffix = "?format=tar&profile=" + target + "&board=askey_sbe1v1k";
        async Task Identify(bool migrated)
        {
            // Before conversion /about describes the source, not the target partitions.
            int required = migrated || !source.ChangesGeometry(target) ? image.Length : 0;
            var device = CheckProfile(await InstallRead(ct => Read(client, "/about", ct, install: true), token, pollMs), required, out bool unlocked);
            if (device != (migrated ? new Device(target, true, true) : source))
                throw new UiText("引导或布局与预期不符。",
                    "Unexpected bootloader or partition layout.").Invalid();
            if (target == "qwrt" && !unlocked)
            {
                if (!migrated) throw new QwrtLocked();
                throw new UiText("QWRT 解锁已失效，未提交固件。", "QWRT unlock lost. Firmware not committed.").Invalid();
            }
            string json = await InstallRead(ct => Read(client, "/partitions", ct, install: true), token, pollMs);
            var live = Layout.Parse(json, profile: device.Profile, factory: device.Factory);
            string Expected(string name) => saved.Manifest.Single(row => row.FileName == name).Digest;
            if (!large && !live.CanMainline) throw new UiText("容量不足，无法使用目标布局。",
                "Not enough storage for the target layout.").Invalid();
            if ((!migrated || !source.ChangesGeometry(target)) && !string.Equals(Expected("partitions.json"),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))), StringComparison.OrdinalIgnoreCase))
                throw new UiText("当前分区表与备份不符。",
                    "The partition table no longer matches the backup.").Invalid();
            // Compare the device's calibration partition without logging its contents.
            var art = live.Images.Single(p => p.Route == "/backup/partition-20.bin");
            string artDigest = await InstallRead(ct => Download(client, Stream.Null, art, new byte[131072], ct, install: true), token, pollMs);
            if (artDigest != Expected(art.FileName))
                throw new UiText("设备校准数据与本次备份不符。",
                    "Device calibration data does not match this backup.").Invalid();
        }

        string writeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        using var receipt = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool acknowledged = false;
        async Task Post(string path, HttpContent body, bool final = false)
        {
            if (final) path += "&id=" + writeId;
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body };
            request.Headers.ConnectionClose = true;
            try
            {
                var sendToken = final ? receipt.Token : token;
                using var response = await client.SendAsync(request, sendToken);
                bool ok = response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync(sendToken) == "OK";
                if (final) acknowledged = ok;
                else if (!ok) throw new UiText("设备未确认本次请求。",
                    "The device did not acknowledge the request.").Invalid();
            }
            catch (Exception ex) when (final && !token.IsCancellationRequested && TransientRead(ex))
            {
                // Only the terminal request may fall through to read-only verification.
            }
        }

        bool bootInstalled = false;
        async Task Expect(int expected, int reboot = 0)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            const int idleMinutes = 4;
            int lastDone = -1, lastPhase = -1;
            bool canRefuse = expected != 0 && !bootInstalled;
            bool planSeen = false;
            // API 4: boot writes the paired FIT and APPSBLENV; firmware counts the whole upload.
            bool complete = expected == 3;
            bool boot = complete && reboot == 0;
            int bytes = expected == 0 ? 0 : boot ? BootPins.SecondSize + (256 << 10) : image.Length;
            int erase = !complete ? 0 : boot ? 1000 : 3000;
            int progress = complete ? erase + bytes : 0;
            // Only upload retains the prepared byte count. Commit resets all counters.
            int reserved = expected == 5 || (keep && reboot == 1) ? image.Length : 0;
            wait.CancelAfter(TimeSpan.FromMinutes(idleMinutes));
            while (true)
            {
                string json;
                try
                {
                    json = await InstallRead(ct => Read(client, "/status", ct, install: true),
                        wait.Token, pollMs, fastPoll: reboot == 1);
                }
                catch (Exception ex) when (reboot == 1 && !acknowledged && planSeen && lastDone > 0 &&
                    !wait.IsCancellationRequested && TransientRead(ex))
                {
                    // Only a lost read after validated firmware progress, never a malformed or conflicting reply.
                    throw new FirmwareInterrupted(ex);
                }
                using var status = JsonDocument.Parse(json);
                RequireUniqueFields(status.RootElement);
                int Field(string name) => status.RootElement.GetProperty(name).GetInt32();
                if (status.RootElement.GetProperty("update_sha256").GetString() != "" ||
                    status.RootElement.GetProperty("update_id").GetString() != (reboot == 1 ? writeId : ""))
                    throw new UiText("设备状态不属于本次操作。",
                        "Device status does not match this operation.").Invalid();
                int phase = Field("phase");
                int done = Field("done");
                int erased = Field("erase_done"), written = Field("write_done");
                var totals = (Field("erase_total"), Field("write_total"), Field("total"));
                // API 4 sets storage_touched on entering erase, even before its first
                // unit completes, and retains it across commit. An OK cannot undo this.
                if (phase == 1 || done != 0 || erased != 0 || written != 0)
                    canRefuse = false;
                if (canRefuse && phase == -2 && Field("error") == 1 &&
                    (!planSeen && totals == (0, reserved, 0) || complete && totals == (erase, bytes, progress)) &&
                    Field("in_progress") == 0 && Field("prepared") == 0 && Field("ok") == 0 && Field("reboot") == 0)
                    throw new Refused();
                // GPT/boot always sets its own totals before touching storage.
                // Only firmware commit can fail before allocating an erase plan.
                if (complete && phase == -1 && Field("error") == 1 &&
                    Field("in_progress") == 0 && Field("prepared") == 0 && Field("ok") == 0 && Field("reboot") == 0 &&
                    done >= lastDone && erased >= 0 && written >= 0 && written <= bytes &&
                    (!boot && totals == (0, reserved, 0) && !planSeen && erased == 0 && written == 0 ||
                     totals == (erase, bytes, progress) && erased <= erase && (written == 0 || erased == erase)) &&
                    done == erased + written)
                    throw new WriteFailed(boot);
                // A contradictory failure or refusal cannot promise a reboot, even after an OK receipt.
                if (complete && phase is -1 or -2) throw new WriteFailed(conflict: true);
                if (Field("error") != 0 || phase < 0) throw new UiText("设备报告操作失败。",
                    "The device reported a failure.").Invalid();
                if (phase == expected && Field("in_progress") == 0 && Field("reboot") == reboot &&
                    Field("prepared") == (expected == 4 ? 1 : 0) && Field("ok") == (complete ? 1 : 0) &&
                    totals == (erase, bytes, progress) && erased == erase &&
                    written == (complete ? bytes : 0) && done == progress) return;
                // Only prepare and repartition have a delayed start. Phase 2 also
                // covers RAM validation, before the firmware erase plan exists.
                bool pending = phase == 0 && (expected == 4 || boot) && lastPhase <= 0 &&
                    totals == (0, 0, 0) && erased == 0 && written == 0;
                bool validating = phase == 2 && (expected == 5 || reboot == 1) && !planSeen &&
                    totals == (0, reserved, 0) && erased == 0 && written == 0;
                // Only the boot plan is served in phase 2 before erasing.
                // After erase, the first phase 2 reply already counts a write.
                bool writing = complete && totals == (erase, bytes, progress) &&
                    (phase == 1 && erased >= 0 && erased <= erase && written == 0 ||
                     phase == 2 && boot && lastPhase != 1 && erased == 0 && written == 0 ||
                     phase == 2 && erased == erase && written > 0 && written <= bytes);
                if ((boot && bootInstalled) || !(pending || validating || writing) ||
                    done != erased + written || done < lastDone || Field("in_progress") != (phase == 0 ? 0 : 1) ||
                    Field("prepared") != 0 || Field("reboot") != 0 || Field("ok") != 0)
                    throw new UiText("设备状态与本次操作不匹配。",
                        "Device status does not match this operation.").Invalid();
                planSeen |= writing;
                if (phase != lastPhase || done > lastDone)
                {
                    // The boot plan may precede erase. Neither it nor RAM validation
                    // is evidence of bytes written. Never mix erase units and bytes.
                    if (writing && phase == 1) report(boot ? Phase.EraseBoot : Phase.EraseFirmware, erased, erase);
                    if (writing && written > 0) report(boot ? Phase.WriteBoot : Phase.WriteFirmware, written, bytes);
                    lastPhase = phase;
                    lastDone = done;
                    wait.CancelAfter(TimeSpan.FromMinutes(idleMinutes));
                }
                await Task.Delay(pollMs, wait.Token);
            }
        }

        report(Phase.Check);
        package.Recheck(target);
        await saved.VerifyAsync(token);
        await Identify(false);
        await Expect(0);
        string migration = $"?from={source.Profile}&layout={target}";
        string digest = keep ? "" : Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
        report(Phase.Prepare);
        await Post("/action/prepare/firmware" + (keep ? suffix : migration),
            new StringContent(image.Length.ToString(CultureInfo.InvariantCulture), Encoding.ASCII));
        await Expect(4);
        var upload = new FirmwareContent(image, new ByteProgress(image.Length,
            (n, total) => report(keep ? Phase.UploadAndWrite : Phase.Upload, n, total)), keep ? receipt : null);
        upload.Headers.ContentType = new("application/octet-stream");
        // A full install stages the upload in RAM. System-only can erase on receipt.
        report(keep ? Phase.UploadAndWrite : Phase.Upload);
        await Post("/upload/firmware" + suffix, upload, final: keep);
        if (!keep)
        {
            await Expect(5);
            report(Phase.Repartition);
            await Post("/action/repartition" + migration, new StringContent("SBE1V1K_REPARTITION:" + digest, Encoding.ASCII));
            await Expect(3);
            bootInstalled = true;
            report(Phase.Confirm);
            await Identify(true);
            await Expect(3);
            report(Phase.Commit);
            var commit = new FirmwareContent(Encoding.ASCII.GetBytes(digest), null, receipt);
            commit.Headers.ContentType = new("text/plain") { CharSet = Encoding.ASCII.WebName };
            await Post("/action/commit" + suffix, commit, final: true);
        }
        report(acknowledged ? Phase.AwaitWrite : Phase.Reconcile);
        await Expect(3, reboot: 1);
        if (!acknowledged) report(Phase.AwaitWrite);
    }
}