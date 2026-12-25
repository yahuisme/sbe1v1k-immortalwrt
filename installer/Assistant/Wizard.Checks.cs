using System.Windows;

namespace Assistant;

public partial class Wizard
{
    // Exercise the published window without opening a socket or a folder picker.
    internal async Task CheckPresentation()
    {
        void LayoutPage()
        {
            // The smoke-test Window is never shown. Lay out its content at a narrow client size.
            var size = new Size(MinWidth - 16, MinHeight - 40);
            Shell.Measure(size);
            Shell.Arrange(new Rect(size));
            // With unchanged root bounds WPF can skip the subtree that just became visible.
            // Drain pending child layout before inspecting ActualWidth in this hidden window.
            double before = FinishInstall.ActualWidth;
            Shell.UpdateLayout();
            if (Success.Visibility == Visibility.Visible)
                Console.Error.WriteLine($"Completion layout: button={before}->{FinishInstall.ActualWidth}, " +
                    $"page={Success.ActualWidth}, viewport={Viewport.ActualWidth}");
        }

        void CheckSteps(int current, bool backupOnly = false, bool manual = false)
        {
            var steps = Steps.Items.Cast<Stage>().ToArray();
            string[] labels = backupOnly ? ["连接设备", "安装准备", "备份分区", "备份完成"]
                : manual ? ["连接设备", "安装准备", "引导与备份", "网页安装"]
                : ["连接设备", "安装准备", "引导与备份", "刷入固件", "刷机完成"];
            if ((Success.Visibility == Visibility.Visible) != (current == 5))
                throw new InvalidOperationException("Premature or missing completion page");
            if (steps.Length != labels.Length || Repository.IsEnabled != (current < 3))
                throw new InvalidOperationException("Wrong wizard route");
            for (int i = 0; i < steps.Length; i++)
                if (steps[i] != new Stage(i + 1, labels[i], i + 1 == current, i + 1 < current))
                    throw new InvalidOperationException("Wrong step indicator");
        }

        LayoutPage();
        CheckSteps(1);
        if (Next.IsEnabled || Records.IsExpanded || ManualAddress.Visibility != Visibility.Collapsed ||
            Destination.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Unexpected initial state");
        var valid = new Link("offline", 1, new string('W', 200));
        var invalid = new Link("invalid", 0, "Other");
        ListAdapters([valid, valid with { Index = 2 }]);
        if (Adapters.SelectedIndex != -1) throw new InvalidOperationException("Ambiguous adapter selected");
        ListAdapters([invalid, valid]);
        if (Adapters.SelectedIndex != 1 || ManualAddress.Visibility != Visibility.Collapsed ||
            !Confirmed.IsEnabled || Confirmed.IsChecked == true || Next.IsEnabled)
            throw new InvalidOperationException("Expected manual confirmation for only eligible adapter");
        Adapters.SelectedIndex = 0;
        if (Confirmed.IsEnabled || Next.IsEnabled || NetworkHint.Visibility != Visibility.Visible ||
            ManualAddress.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Unknown adapter accepted");
        Adapters.SelectedIndex = 1;
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled) throw new InvalidOperationException("Missing next action");
        Adapters.SelectedIndex = -1;
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Changed adapter");
        Adapters.SelectedIndex = 1;
        Confirmed.IsChecked = true;
        ChooseDestination();
        CheckSteps(2);
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled)
            throw new InvalidOperationException("Expected a directory choice");
        FullBackup.IsChecked = true;
        if (!FolderHint.Text.Contains("9 GiB") || FolderHint.Text.Contains("256 MiB"))
            throw new InvalidOperationException("Stale full-backup requirements");
        FullBackup.IsChecked = false;
        if (!FolderHint.Text.Contains("256 MiB")) throw new InvalidOperationException("Missing backup requirements");
        GoBack(Back, new RoutedEventArgs());
        CheckSteps(1);
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Stale confirmation");
        Confirmed.IsChecked = true;
        SetFolder(AppContext.BaseDirectory);
        SelectFolder("relative");
        if (Output.Text.Length != 0 || EmptyPath.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled ||
            !Notice.Text.Contains("目录不可用")) throw new InvalidOperationException("Stale backup destination");
        SetFolder(AppContext.BaseDirectory);
        BeginSession(false);
        ReturnToSetup(valid, "下载失败", true, true);
        CheckSteps(2, true);
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Output.Text != AppContext.BaseDirectory || !Connected ||
            Modes.Visibility != Visibility.Collapsed || BootHint.Visibility != Visibility.Collapsed ||
            !Resume.IsEnabled || Resume.Style != FindResource("Primary") || Start.Visibility != Visibility.Collapsed ||
            !Notice.Text.Contains("仅备份（已在恢复页）") || !Notice.Text.Contains(Restore))
            throw new InvalidOperationException("Missing backup retry or network instructions");
        ReturnToSetup(valid, "目录不可用", true, false);
        CheckSteps(2);
        if (Destination.Visibility != Visibility.Visible || !Connected || Output.Text != AppContext.BaseDirectory ||
            Modes.Visibility != Visibility.Visible || BootHint.Visibility != Visibility.Visible ||
            Start.Visibility != Visibility.Visible || Resume.Style != FindResource("Plain"))
            throw new InvalidOperationException("Pre-boot directory failure lost settings");
        Adapters.SelectedIndex = 0;
        NetworkResult(null);
        Confirmed.IsChecked = true;
        ReturnToSetup(invalid, "下载失败", true, true);
        if (Connection.Visibility != Visibility.Visible || Confirmed.IsChecked == true || Next.IsEnabled || Confirmed.IsEnabled)
            throw new InvalidOperationException("Isolation not rechecked");
        Adapters.SelectedIndex = 1;
        ReturnToSetup(valid, "不兼容，已停止。", false, false);
        if (Connection.Visibility != Visibility.Visible || Notice.Text.Contains("仅备份") || !Notice.Text.Contains("已停止"))
            throw new InvalidOperationException("Unsafe retry");
        BeginSession(false);
        foreach (var (cue, expected) in new[] { (Tftp.Cue.Ready, "按住 Reset，接通电源"),
                     (Tftp.Cue.FirstImage, "保持按住 Reset"), (Tftp.Cue.SecondImage, "保持按住 Reset") })
        {
            Prompt(cue);
            LayoutPage();
            if (Status.Text != expected || Open.IsEnabled || !resetPrompted || Symbol.Stroke != System.Windows.Media.Brushes.DarkOrange)
                throw new InvalidOperationException("Wrong Reset cue");
        }
        WaitingForPage(false);
        if (Status.Text != "保持按住 Reset" || !ProgressLabel.Text.Contains("链路"))
            throw new InvalidOperationException("Lost hold cue");
        WaitingForPage(true);
        if (Status.Text != "保持按住 Reset" || !ProgressLabel.Text.Contains("识别"))
            throw new InvalidOperationException("Early release");
        PageReady(false);
        if (Symbol.Stroke != System.Windows.Media.Brushes.SeaGreen || Status.Text != "松开 Reset" || ProgressLabel.Text != "")
            throw new InvalidOperationException("Missing release");
        ReturnToSetup(valid, StopMessage("不兼容，已停止。"), false, true);
        if (!Notice.Text.Contains("若仍按住 Reset，请松手")) throw new InvalidOperationException("Missing release on failure");
        BeginSession(true);
        PageReady(true);
        if (StopMessage("已停止。") != "已停止。") throw new InvalidOperationException("Unexpected Reset cue");
        BeginSession(false);
        Prompt(Tftp.Cue.Ready);
        PageReady(false);
        BackupProgress(1, 29);
        LayoutPage();
        if (Activity.IsIndeterminate || Activity.Value != 1 || Activity.Maximum != 29)
            throw new InvalidOperationException("Missing partition progress");
        BackupProgress(29, 29);
        if (Open.IsEnabled || !Activity.IsIndeterminate) throw new InvalidOperationException("Unverified backup");
        CheckSteps(3);
        if (Handoff.Visibility != Visibility.Collapsed || backup != null)
            throw new InvalidOperationException("Early handoff");
        if (Manual.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Early install link");
        // Use a real pinned file for the UI gate; the full backup is exercised in SelfTest.
        var saved = new Recovery.Backup(System.IO.Path.Combine(AppContext.BaseDirectory, "boot"),
            [(Images.First, BootPins.FirstSize, BootPins.FirstSha)], new(false, false, true));
        foreach (bool large in new[] { false, true })
        {
            BeginSession(false);
            firmware = [1];
            Verified(saved with { Device = new(large, true, true) }, false);
            LayoutPage();
            if (Selection != Recovery.Plan.SystemOnly || KeepBoot.Visibility != Visibility.Visible ||
                Standard.Visibility != Visibility.Visible || Expanded.Visibility != Visibility.Visible ||
                Write.ActualWidth <= 0 || Write.ActualWidth > Session.ActualWidth || Session.ActualWidth > Viewport.ActualWidth)
                throw new InvalidOperationException("Unsafe reinstall default or narrow layout");
            Expanded.IsChecked = true;
            if (Selection != Recovery.Plan.Large || Impact.Text.Contains("重建") == large)
                throw new InvalidOperationException("Wrong GPT impact");
            Standard.IsChecked = true;
            if (Selection != Recovery.Plan.Mainline || Impact.Text.Contains("重建") != large ||
                Impact.Text.Contains("不恢复原厂") != large || !Impact.Text.Contains("40"))
                throw new InvalidOperationException("Wrong mainline target or reverse warning");
            KeepBoot.IsChecked = true;
            ReportInstall(Recovery.Phase.Erase);
            if (!attempted) throw new InvalidOperationException("Erase must lock exit even without boot installation");
        }
        BeginSession(false);
        firmware = [1];
        Verified(saved with { Device = new(true, false, true) }, false);
        if (Selection != Recovery.Plan.Large || KeepBoot.Visibility != Visibility.Collapsed || Impact.Text.Contains("重建"))
            throw new InvalidOperationException("Never default to a layout change");
        BeginSession(false);
        firmware = [1];
        Verified(saved with { Device = new(false, false, false) }, false);
        CheckSteps(4, true);
        if (Open.IsEnabled || Automatic.Visibility == Visibility.Visible || Stop.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Unpaired recovery allowed a write");
        BeginSession(false);
        firmware = [1];
        imageName = BootPins.FirmwareName;
        var automatic = Published(valid, saved, false);
        LayoutPage();
        if (Automatic.Visibility != Visibility.Visible || Open.IsEnabled || Open.Visibility == Visibility.Visible ||
            Standard.IsChecked != true || !CheckedFile.Text.Contains(imageName) || !Impact.Text.Contains("40") ||
            await PrepareHandoff()) throw new InvalidOperationException("Automatic and browser routes overlap");
        Expanded.IsChecked = true;
        if (!Impact.Text.Contains("27")) throw new InvalidOperationException("Missing destructive warning");
        CheckSteps(4);
        // Drive the same async UI boundary as InstallNow. No device calls or modal prompts.
        foreach (var last in Enum.GetValues<Recovery.Phase>())
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingWrite = RunInstall(() => result.Task);
            foreach (var phase in Enum.GetValues<Recovery.Phase>())
            {
                ReportInstall(phase);
                CheckSteps(4);
                if (RequestStop() || automatic.IsCompleted || Handoff.Visibility != Visibility.Collapsed ||
                    attempted != (phase != Recovery.Phase.Check) || uploaded != (phase == Recovery.Phase.AwaitWrite))
                    throw new InvalidOperationException("Unsafe install progress");
                if (phase == Recovery.Phase.Upload && !Status.Text.Contains("正在上传固件"))
                    throw new InvalidOperationException("Premature upload acknowledgement");
                if (phase == last) break;
            }
            result.SetException(new TimeoutException("offline"));
            await pendingWrite;
            CheckSteps(4);
            if (Cue.Text.Contains("退出核对版本") != (last == Recovery.Phase.AwaitWrite))
                throw new InvalidOperationException("Unexpected reboot guidance after failure");
            if (completed || installing || firmware != null || !Stop.IsEnabled || Equals(Stop.Content, "完成") ||
                Status.Text != (attempted ? "写入结果未确认" : "复核未通过"))
                throw new InvalidOperationException("Failure presented as success");
            done = null;
            BeginSession(false);
            firmware = [1];
            automatic = Published(valid, saved, false);
        }
        Notify("stale notice");
        await RunInstall(() =>
        {
            foreach (var phase in Enum.GetValues<Recovery.Phase>()) ReportInstall(phase);
            CheckSteps(4);
            return Task.CompletedTask;
        });
        LayoutPage();
        CheckSteps(5);
        if (!completed || installing || firmware != null || !attempted || !uploaded || automatic.IsCompleted ||
            Session.Visibility != Visibility.Collapsed || Notice.Visibility != Visibility.Collapsed ||
            LoginDetails.IsExpanded || !FinishInstall.IsEnabled || FinishInstall.Visibility != Visibility.Visible ||
            !Equals(FinishInstall.Content, "完成") || await PrepareHandoff())
            throw new InvalidOperationException("Unsafe completion page");
        if (!FinishInstall.IsMeasureValid || !FinishInstall.IsArrangeValid ||
            FinishInstall.ActualWidth <= 0 || FinishInstall.ActualWidth > Success.ActualWidth ||
            Success.ActualWidth > Viewport.ActualWidth)
            throw new InvalidOperationException("Invalid completion layout");
        LoginDetails.IsExpanded = true;
        LayoutPage();
        if (LoginDetails.ActualWidth <= 0 || LoginDetails.ActualWidth > Success.ActualWidth ||
            FinishInstall.ActualWidth <= 0 || Success.ActualWidth > Viewport.ActualWidth)
            throw new InvalidOperationException("Invalid expanded login layout");
        LoginDetails.IsExpanded = false;
        done = null;
        ChooseDestination();
        CheckSteps(2);
        UseWeb.IsChecked = true;
        CheckSteps(2, manual: true);
        BackupOnly.IsChecked = true;
        CheckSteps(2, true);
        BeginSession(false);
        CheckSteps(3, true);
        Verified(saved, true);
        CheckSteps(4, true);
        if (Open.IsEnabled || Automatic.Visibility != Visibility.Collapsed || !Equals(Stop.Content, "完成"))
            throw new InvalidOperationException("Cold backup offered installation");
        ChooseDestination();
        UseAssistant.IsChecked = true;
        CheckSteps(2);
        UseWeb.IsChecked = true;
        BeginSession(false);
        CheckSteps(3, manual: true);
        if (attempted || installing || uploaded || firmware != null || Standard.IsChecked != true ||
            Automatic.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Stale install");
        var pending = Published(valid, saved, false);
        LayoutPage();
        CheckSteps(4, manual: true);
        if (Handoff.Visibility != Visibility.Visible || backup != saved)
            throw new InvalidOperationException("Missing backup folder");
        if (!Open.IsEnabled || Open.Visibility != Visibility.Visible || InstallHint.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Missing recovery action");
        if (Stop.Visibility != Visibility.Collapsed || Status.Text != "备份已完成")
            throw new InvalidOperationException("Unexpected backup exit");
        foreach (var invalidBackup in new[] { saved with { Manifest = [] },
            saved with { Manifest = [(Images.First, BootPins.FirstSize, "wrong digest")] } })
        {
            backup = invalidBackup;
            if (await PrepareHandoff() || browserOpened || !Open.IsEnabled || !Notice.Text.Contains("请勿刷写") ||
                Manual.Visibility != Visibility.Collapsed || InstallAddress.Text.Length != 0)
                throw new InvalidOperationException("Changed backup allowed installation");
        }
        backup = saved;
        if (!await PrepareHandoff() || await PrepareHandoff() || pending.IsCompleted)
            throw new InvalidOperationException("Expected a single handoff");
        LayoutPage();
        CheckSteps(4, manual: true);
        if (Open.IsEnabled || Open.Visibility != Visibility.Collapsed || Handoff.Visibility != Visibility.Collapsed ||
            Stop.Visibility != Visibility.Visible || !Stop.IsEnabled || !Equals(Stop.Content, "完成") ||
            !Cue.Text.Contains("192.168.6.1") || !Cue.Text.Contains("固件写入完成") ||
            Session.Visibility != Visibility.Visible || Manual.Visibility != Visibility.Visible ||
            Fallback.IsExpanded || !InstallAddress.IsReadOnly ||
            InstallAddress.Text != "http://172.16.252.1/#layout")
            throw new InvalidOperationException("Missing browser instructions");
        Fallback.IsExpanded = true;
        LayoutPage();
        if (InstallAddress.Visibility != Visibility.Visible) throw new InvalidOperationException("Missing install link");
        done = null;
        BeginSession(true);
        if (Fallback.IsExpanded || InstallAddress.Text.Length != 0)
            throw new InvalidOperationException("Stale manual install link");
        CheckSteps(3, true);
        using var stop = active = new CancellationTokenSource();
        closeAfterStop = RequestStop(); // Cancellation raced with publication on the worker.
        var hold = Published(valid, saved, true);
        CheckSteps(4, true);
        LayoutPage();
        if (Open.IsEnabled || Open.Visibility != Visibility.Collapsed || InstallHint.Visibility != Visibility.Collapsed ||
            closeAfterStop || hold.IsCompleted || backup != saved || Manual.Visibility != Visibility.Collapsed ||
            Handoff.Visibility != Visibility.Visible || Stop.Visibility != Visibility.Visible ||
            !Stop.IsEnabled || !Equals(Stop.Content, "完成") || browserOpened || !Cue.Text.Contains(Restore) ||
            await PrepareHandoff())
            throw new InvalidOperationException("Unexpected install action");
        if (!RequestStop() || !hold.IsCompletedSuccessfully) throw new InvalidOperationException("Cannot finish backup");
        active = null;
    }
}
