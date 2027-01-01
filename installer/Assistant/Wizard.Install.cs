using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class Wizard
{
    Recovery.Plan Selection => KeepBoot.IsChecked == true ? Recovery.Plan.SystemOnly
        : Expanded.IsChecked == true ? Recovery.Plan.Expanded
        : Qwrt.IsChecked == true ? Recovery.Plan.Qwrt : Recovery.Plan.Mainline;

    static UiText ProfileName(string profile) => profile switch
    {
        "factory" => new("原厂布局", "Stock layout"),
        "mainline" => new("默认布局", "Mainline"),
        "expanded" => new("大分区", "Expanded"),
        "large" => new("旧版大分区（large）", "Legacy Large"),
        "qwrt" => new UiText("QWRT", "QWRT"),
        _ => throw new InvalidOperationException()
    };

    static UiText Verification(Images.Package package) => package.Pin != null
        ? new UiText("同版 · SHA-256 通过", "Same release · SHA-256 verified")
        : package.Info.HasFwtool ? new UiText("手选 · CRC32 通过", "Manual · CRC32 verified")
        : new UiText("手选 · 仅校验结构", "Manual · Structure checked only");

    bool ChoosePlan(Recovery.Backup saved, Images.Contents info)
    {
        var source = saved.Device;
        bool Fits(string profile) => (profile == "large" || saved.CanMainline) && info.Accepts(profile);
        var choices = new List<RadioButton>();
        if (source.Ready && Fits(source.Profile)) choices.Add(KeepBoot);
        if (Fits("mainline")) choices.Add(Standard);
        if (Fits("expanded")) choices.Add(Expanded);
        if (Fits("qwrt")) choices.Add(Qwrt);
        foreach (var option in new[] { KeepBoot, Standard, Expanded, Qwrt })
            option.Visibility = choices.Count > 1 && choices.Contains(option) ? Visibility.Visible : Visibility.Collapsed;
        if (choices.Count == 0) return false;
        var currentProfile = source.Profile switch { "expanded" => Expanded, "qwrt" => Qwrt, _ => Standard };
        var preferred = choices.Contains(KeepBoot) ? KeepBoot : choices.Contains(currentProfile) ? currentProfile : choices[0];
        if (preferred.IsChecked == true) UpdateImpact();
        else preferred.IsChecked = true; // Checked refreshes the preview.
        return true;
    }

    static UiText Compatibility(Images.Contents info, string profile)
    {
        if (!info.Accepts(profile)) return new UiText("布局或大小不匹配，请更换固件", "Wrong layout or size. Choose different firmware.");
        if (profile == "qwrt") return new UiText(
            "QWRT 可能擦除 CDT，导致无法启动。\n解锁方法：10 秒内短按 Reset 5 次。",
            "QWRT may erase CDT and prevent booting.\nSession unlock: press Reset 5 times within 10 seconds.");
        if (profile == "expanded")
        {
            var limits = Images.Limits("mainline");
            UiText reason = info.Kernel > limits.Kernel ? new UiText("内核超过默认上限。", "Kernel exceeds Mainline limits. ")
                : info.Root > limits.Root ? new UiText("根文件系统超过默认上限。", "Root filesystem exceeds Mainline limits. ")
                : info.Total > limits.Total ? new UiText("整包超过默认上限。", "Image exceeds Mainline limits. ") : new UiText("", "");
            return reason + new UiText("请确认固件支持大分区升级。",
                "Verify that the firmware supports Expanded upgrades.");
        }
        if (info.Layout is not (Images.Mark.Unspecified or Images.Mark.Spectrum)) return "";
        string kernel = profile == "large" ? "kernel" : "0:HLOS";
        return new UiText($"未声明布局，请确认可启动且升级写入 {kernel}。",
            $"No layout specified. Verify boot support and upgrades to {kernel}.");
    }

    static UiText EraseWarning(bool rebuild) => rebuild
        ? new UiText("原系统、配置和用户数据将丢失，请先备份", "Back up first. The system, settings and user data will be lost.")
        : new UiText("将清空系统和配置", "Erases the system and settings.");

    void UpdateImpact()
    {
        if (backup is not { } saved || firmware is not { } package) return;
        if (Notice.Visibility == Visibility.Visible) Notify("");
        bool keep = Selection == Recovery.Plan.SystemOnly;
        string profile = Recovery.Target(Selection, saved.Device);
        UiText action = keep ? new UiText("重装系统", "Reinstall System") : new UiText("完整安装", "Full Install");
        Caption(Write, Standard.Visibility == Visibility.Collapsed && Expanded.Visibility == Visibility.Collapsed &&
            Qwrt.Visibility == Visibility.Collapsed ? action + " · " + ProfileName(profile) : action);
        Write.IsEnabled = package.Info.Accepts(profile);
        UiText warning = Compatibility(package.Info, profile);
        Caption(FirmwareHint, warning);
        FirmwareHint.Visibility = warning.Zh.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var device = saved.Device;
        bool rebuild = !keep && device.ChangesGeometry(profile);
        UiText impact = keep ? new UiText("保留分区表、Web U-Boot 和启动设置。", "Keeps the partition table, Web U-Boot and boot settings.")
            : (rebuild ? new UiText("重建分区表，", "Rebuilds the partition table and ") : new UiText("保留分区表，", "Keeps the partition table and "))
                + new UiText("更新 Web U-Boot 和启动设置。", "updates Web U-Boot and boot settings.");
        UiText details = keep ? new UiText("仅重写系统分区并清空配置。", "Rewrites the system and clears settings.")
            : new UiText("目标 P40：Web U-Boot", "Target P40: Web U-Boot");
        if (!keep && device.Factory == "compact")
            details += new UiText("\n原分区：P26 rootfs、P39 rsvd_2", "\nSource partitions: P26 rootfs and P39 rsvd_2.");
        if (!keep && device.Factory is ("gap" or "compact"))
            details += new UiText("\n复制第 25 分区到空闲区，补建第 26 分区。", "\nCopies partition 25 to free space to recreate partition 26.");
        if (profile == "expanded")
        {
            details += rebuild ? new UiText("\n第 25 分区改名为 stock_hlos，保留内容。", "\nRenames partition 25 to stock_hlos without erasing it.")
                : new UiText("\n保留第 25 分区 stock_hlos。", "\nKeeps partition 25 (stock_hlos).");
            details += new UiText("不保证可恢复。\n升级目标：p28 0:HLOS、p27 rootfs", " Recovery is not guaranteed.\nUpgrade targets: p28 0:HLOS and p27 rootfs");
            details += new UiText("\n上限：内核 32 MiB · rootfs 512 MiB · 整包 545 MiB\np29 可写 1 GiB · p42 user_data 4.70 GiB，需手动挂载",
                "\nLimits: kernel 32 MiB · rootfs 512 MiB · image 545 MiB\np29: 1 GiB overlay · Mount p42 user_data (4.70 GiB) manually.");
        }
        else if (device.Profile == "expanded")
            impact += new UiText("\n覆盖第 25 分区 stock_hlos", "\nOverwrites partition 25 (stock_hlos).");
        else if (!keep && (device.Large || device.Factory != ""))
            impact += new UiText("\n覆盖第 25 分区的旧内核，不恢复原厂系统和数据", "\nOverwrites the old kernel on partition 25. Does not restore stock firmware or data.");
        Caption(Impact, impact);
        Caption(InstallHint, EraseWarning(rebuild));
        PartitionDetails.IsExpanded = false;
        PartitionDetails.Visibility = keep && profile != "expanded" ? Visibility.Collapsed : Visibility.Visible;
        Caption(PartitionInfo, details);
    }

    void ReportInstall(Recovery.Phase phase, long bytes = 0, long total = 0)
    {
        if (total == 0) Dispatcher.Invoke(() => InstallStage(phase));
        else if (phase is Recovery.Phase.Upload or Recovery.Phase.UploadAndWrite)
            TransferProgress(bytes, total, upload: true);
        else Dispatcher.Invoke(() =>
        {
            if (installPhase != phase) InstallStage(phase);
            Activity.IsIndeterminate = false;
            Activity.Maximum = total;
            Activity.Value = bytes;
            Caption(ProgressLabel, $"{bytes * 100 / total}%");
        });
    }

    void InstallStage(Recovery.Phase phase)
    {
        installPhase = phase;
        Activity.IsIndeterminate = true;
        Caption(ProgressLabel, "");
        attempted |= phase is Recovery.Phase.UploadAndWrite or Recovery.Phase.Repartition;
        writeRequestConfirmed |= phase == Recovery.Phase.AwaitWrite;
        UiText text = phase switch
        {
            Recovery.Phase.Check => new UiText("正在复核安装条件", "Checking installation requirements"),
            Recovery.Phase.Repartition => new UiText("正在安装 Web U-Boot", "Installing Web U-Boot"),
            Recovery.Phase.EraseBoot => new UiText("正在擦除引导分区", "Erasing boot partition"),
            Recovery.Phase.WriteBoot => new UiText("正在写入引导与启动设置", "Writing bootloader and settings"),
            Recovery.Phase.Commit => new UiText("正在提交固件写入请求", "Submitting firmware write request"),
            Recovery.Phase.EraseFirmware => new UiText("正在擦除系统分区", "Erasing system partitions"),
            Recovery.Phase.WriteFirmware => new UiText("正在写入固件", "Writing firmware"),
            Recovery.Phase.Confirm => new UiText("正在核对分区与写入权限", "Checking partitions and write access"),
            Recovery.Phase.Prepare => new UiText("设备准备接收固件", "Preparing the router for upload"),
            Recovery.Phase.Upload or Recovery.Phase.UploadAndWrite => new UiText("正在上传固件", "Uploading firmware"),
            Recovery.Phase.Reconcile or Recovery.Phase.AwaitWrite => new UiText("正在确认写入结果", "Checking write result"),
            _ => throw new InvalidOperationException()
        };
        Present(Press, text, new UiText("勿断电、拔线、重启或退出助手", "Do not disconnect power or Ethernet, reboot or exit."));
        Log(text);
    }

    string FlashSummary(Recovery.Device source, Recovery.Plan plan, Images.Package package, string profile)
    {
        bool rebuild = plan != Recovery.Plan.SystemOnly && source.ChangesGeometry(profile);
        string effect;
        if (plan == Recovery.Plan.SystemOnly)
            effect = T("保留分区表和 Web U-Boot。", "Keeps the partition table and Web U-Boot.");
        else
        {
            effect = T("更新 Web U-Boot 和启动设置。", "Updates Web U-Boot and boot settings. ");
            effect += rebuild ? T("重建分区表。", "Rebuilds the partition table.") : T("保留分区表。", "Keeps the partition table.");
            if (profile != "expanded" && (source.Profile == "expanded" || source.Large || source.Factory != ""))
                effect += T("覆盖第 25 分区。", " Overwrites partition 25.");
        }
        if (profile == "qwrt")
            effect += T("\n可能擦除 CDT，导致无法启动。", "\nQWRT may erase CDT and prevent booting.");
        if (package.Pin == null)
            effect += T("\n来源未验证，请确认可信且兼容。", "\nSource unverified. Use only trusted, compatible firmware.");
        var erase = EraseWarning(rebuild);
        return effect + "\n" + erase.Get(english) + T("\n备份不保证还原", "\nRecovery is not guaranteed.");
    }

    async void InstallNow(object sender, RoutedEventArgs e)
    {
        if (installing || attempted || done == null || done.Task.IsCompleted ||
            backup is not { } saved || current is not { } link || firmware is not { } package ||
            InstallOptions.Visibility != Visibility.Visible) return;
        var plan = Selection;
        string profile = Recovery.Target(plan, saved.Device);
        if (!package.Info.Accepts(profile)) return;
        string action = plan == Recovery.Plan.SystemOnly ? T("仅重装系统", "Reinstall System") : T("完整安装", "Full Install");
        string prompt = $"SBE1V1K · {ProfileName(profile).Get(english)}\n{imageName}\n\n" +
            FlashSummary(saved.Device, plan, package, profile) +
            T("\n底层引导已更换或不明，请选「否」。", "\nChoose No if the low-level bootloader was replaced or is unknown.");
        if (MessageBox.Show(this, prompt, T($"确认{action}？", $"Confirm: {action}?"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunInstall(() => Task.Run(() => Recovery.Install(link, saved, package, plan, ReportInstall)));
    }

    async Task RunInstall(Func<Task> install)
    {
        var previousStatus = captions[Status];
        var previousCue = captions[Cue];
        bool retryUnlock = false;
        installing = true;
        outcome = Outcome.Running;
        Notify("");
        Records.IsExpanded = false;
        InstallOptions.Visibility = ShowBackup.Visibility = Visibility.Collapsed;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        Stop.IsEnabled = false;
        try
        {
            await install();
        }
        catch (Recovery.QwrtLocked ex) when (!attempted)
        {
            // No POST was sent. Keep the verified bytes and let the operator retry or switch away.
            retryUnlock = true;
            outcome = Outcome.Locked;
            InstallOptions.Visibility = ShowBackup.Visibility = Visibility.Visible;
            Present(Check, previousStatus, previousCue);
            Notify(ex.Text);
            return;
        }
        catch (Exception ex)
        {
            Log(UiText.Error(ex));
            bool refused = ex is Recovery.Refused;
            writeFailed = ex is Recovery.WriteFailed;
            if (refused) attempted = writeRequestConfirmed = false;
            outcome = writeFailed ? Outcome.WriteFailed : refused ? Outcome.Refused :
                ex is Recovery.FirmwareInterrupted ? Outcome.FirmwareInterrupted :
                attempted && installPhase == Recovery.Phase.Confirm ? Outcome.BootOnly :
                attempted ? Outcome.Unconfirmed : ex is OperationCanceledException or TimeoutException ? Outcome.Timeout : Outcome.Failed;
            if (ex is Recovery.WriteFailed failure)
                Present("M48,25 V54 M48,68 V70", failure.Title,
                    new UiText("保持供电和网线连接，勿改网卡设置、手动重启或重复提交。\n请保留窗口和备份，点击「运行记录」中的「复制诊断摘要」。", "Keep power and Ethernet connected. Do not change network settings, reboot or resubmit.\nKeep this window open and retain your backup. In Activity Log, click Copy Diagnostic Summary."));
            else if (outcome == Outcome.BootOnly)
                Present("M48,25 V54 M48,68 V70", new UiText("引导已写入，固件尚未提交", "Bootloader written. Firmware not submitted."),
                    new UiText("复核未通过。保持供电和网线连接，勿改网卡设置、手动重启或重复提交。\n请保留窗口和备份，复制「运行记录」中的诊断摘要。",
                        "Verification failed. Keep power and Ethernet connected. Do not change network settings, reboot or resubmit.\nKeep this window open and retain your backup. Copy the diagnostic summary from the Activity Log."));
            else Present("M48,25 V54 M48,68 V70", attempted ? new UiText("写入结果未确认", "Write result unconfirmed") : refused ? new UiText("设备已拒绝，未写入", "Request refused. Nothing written.") : new UiText("尚未发起写入", "Write not started"),
                (attempted ? new UiText("保持供电和网线连接，勿改网卡设置、手动重启或重复提交。", "Keep power and Ethernet connected. Do not change network settings, reboot or resubmit.")
                           : new UiText("可安全退出。请根据「运行记录」排查原因。", "You can exit safely. Check the Activity Log for details.")) +
                (outcome == Outcome.FirmwareInterrupted ? new UiText("\n已开始擦写固件。确认设备自动重启后才可退出，手动恢复网卡并核对版本。",
                    "\nFirmware flashing started. Only after an automatic reboot, exit, restore the adapter manually and verify the version.")
                    : writeRequestConfirmed ? new UiText("\n设备已接受写入请求。请等待自动重启后再退出核对版本。", "\nFinal write request acknowledged. Wait for the router to reboot automatically, then exit and verify the version.")
                    : attempted ? new UiText("\n未确认最终写入请求，请保留窗口。", "\nFinal write request unconfirmed. Keep this window open.") : "") +
                (attempted ? new UiText("\n查看「运行记录」。", "\nSee Activity Log.") : ExitNetworkHint()));
            Symbol.Stroke = System.Windows.Media.Brushes.Firebrick;
            Halo.Fill = System.Windows.Media.Brushes.MistyRose;
            Caption(Stop, attempted ? new UiText("退出说明", "Exit Instructions") : new UiText("退出助手", "Exit Assistant"));
            Stop.IsEnabled = true;
            Stop.Visibility = Visibility.Visible;
            return;
        }
        finally
        {
            if (!retryUnlock) firmware = null;
            installing = false;
            progressGeneration++;
            Caption(ProgressLabel, "");
            Activity.Visibility = Visibility.Collapsed;
        }
        // Recovery.Install returns only after the final write length and reboot flag match.
        completed = true;
        outcome = Outcome.Written;
        Records.IsExpanded = false;
        if (temporary != null)
            Caption(RestoreTip, new UiText("点击「完成」将恢复自动获取 IP（DHCP）", "Click Finish to restore automatic IP assignment (DHCP)."));
        Navigate(Success);
        Log(new UiText("固件写入完成。等待设备自动重启，登录后核对系统版本。", "Firmware written. Wait for an automatic reboot, then sign in and verify the system version."));
    }

    bool ConfirmReboot()
    {
        if (writeFailed || !writeRequestConfirmed && outcome != Outcome.FirmwareInterrupted)
        {
            string reason = writeFailed ? T("设备报告写入失败或状态矛盾。", "Write failure or conflicting device status. ") :
                outcome == Outcome.BootOnly ? T("引导已写入，固件尚未提交。", "Bootloader written. Firmware not submitted. ") :
                T("未确认最终写入请求。", "Final write request unconfirmed. ");
            return MessageBox.Show(this, reason + T("请保留窗口、备份和记录。\n保持供电和网线连接，勿改网卡设置、手动重启或重复提交。\n仍要退出？", "Keep this window, backup and log.\nDo not disconnect power or Ethernet, change settings, reboot or resubmit.\nExit anyway?"),
                T("保留现场", "Keep the Session Open"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        return MessageBox.Show(this,
            (completed ? T("设备已自动重启吗？", "Has the router rebooted automatically?") :
                T("写入结果未确认，退出不代表成功。\n本次操作后，设备是否已自动重启？", "Write unconfirmed. Exiting does not mean success.\nHas the router rebooted automatically since this operation?")) +
            (!completed ? T("\n助手不会更改网卡设置。退出后手动恢复网卡并核对版本。", "\nThe assistant will not change network settings. After exit, restore them manually and verify the version.") :
                temporary != null ? T("\n确认后恢复自动获取 IP 并退出。", "\nConfirm to restore DHCP and exit.") :
                T("\n退出后请手动恢复原网络设置。", "\nAfter exiting, restore your original network settings.")),
            T("确认自动重启", "Confirm Automatic Reboot"), MessageBoxButton.YesNo,
            completed ? MessageBoxImage.Question : MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
