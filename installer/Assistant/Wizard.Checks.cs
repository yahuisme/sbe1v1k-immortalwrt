using System.Net.NetworkInformation;
using System.Windows;

namespace Assistant;

public partial class Wizard
{
    static readonly Link.IPv4 CachedApipa = new(System.Net.IPAddress.Parse("169.254.31.42"), 16,
        DuplicateAddressDetectionState.Tentative, PrefixOrigin.WellKnown, SuffixOrigin.LinkLayerAddress);

    // Simulate the Windows snapshot, not the result of address validation.
    internal static (UiText? Error, bool Pending, UiText? Block) CheckSnapshot(Link link, bool allowDown)
    {
        if (link.Label == "Other network") return (Link.OtherNetwork, false, null);
        var address = new Link.IPv4(Link.Boot, 16, DuplicateAddressDetectionState.Preferred,
            PrefixOrigin.Manual, SuffixOrigin.Manual);
        if (link.Label == "Auto") address = CachedApipa;
        else if (link.Index is 0 or 3 || link.Label == "DHCP")
            address = address with { Prefix = PrefixOrigin.Dhcp, Suffix = SuffixOrigin.OriginDhcp };
        try
        {
            bool pending = Link.CheckAddress(link.Index == 3 || link.Label == "Offline" ? OperationalStatus.Down : OperationalStatus.Up,
                allowDown, true, link.Label == "Multiple" ? [address, CachedApipa] : [address]);
            int? stored = link.Label is "Auto" or "Boot lease" ? 1 : null;
            return (null, pending, pending ? AdapterLease.SetupReason(stored, true, [address]) : null);
        }
        catch (System.IO.IOException ex) { return (UiText.Error(ex), false, null); }
    }

    sealed class SimulatedLease(Link link) : IAdapterLease
    {
        public Link Adapter => link;
        public List<bool> Requests { get; } = new();
        public Task Finish(bool restore) { Requests.Add(restore); return Task.CompletedTask; }
    }

    // Exercise the published window without opening a socket or a folder picker.
    internal async Task CheckPresentation()
    {
        void StartSession(bool resume)
        {
            PrepareRun();
            BeginSession(resume);
        }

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

        void CheckViewport(FrameworkElement action, string state, bool allowShortScroll = false)
        {
            bool savedEnglish = english;
            foreach (bool useEnglish in new[] { false, true })
            {
                SetLanguage(useEnglish);
                foreach (var size in new[] { new Size(1008, 728), new Size(784, 560),
                    new Size(464, 728), new Size(1008, 416), new Size(464, 416) })
                {
                    Viewport.ScrollToTop();
                    Shell.Measure(size);
                    Shell.Arrange(new Rect(size));
                    Shell.UpdateLayout();
                    FrameworkElement pane = action == Write ? WriteBar : Viewport;
                    Rect Bounds(FrameworkElement item) => item.TransformToAncestor(pane)
                        .TransformBounds(new Rect(item.RenderSize));
                    var rect = Bounds(action);
                    if (action == Start || action == Resume || action == Stop)
                    {
                        if (!action.IsEnabled || action.Visibility != Visibility.Visible ||
                            (action == Stop ? Session : Destination).Visibility != Visibility.Visible)
                            throw new InvalidOperationException("Inactive action: " + state);
                        // Long preparation forms can scroll; verify the action at the end too.
                        if (rect.Bottom > Viewport.ViewportHeight + 1)
                        {
                            Viewport.ScrollToEnd();
                            Shell.UpdateLayout();
                            rect = Bounds(action);
                        }
                    }
                    var height = action == Write ? pane.ActualHeight : Viewport.ViewportHeight;
                    var width = action == Write ? pane.ActualWidth : Viewport.ViewportWidth;
                    if (action == Write && (WriteBar.Visibility != Visibility.Visible || !Write.IsEnabled ||
                        Bounds(InstallHint).Bottom > rect.Top || Viewport.ActualHeight <= 0 ||
                        WriteBar.TranslatePoint(new Point(0, height), MainPane).Y > MainPane.ActualHeight + 1))
                        throw new InvalidOperationException("Write action or data-loss warning clipped");
                    Console.Error.WriteLine($"{state} en={useEnglish} client={size} viewport={width}x{height} action={rect}");
                    if (rect.Width <= 0 || rect.Height <= 0 || rect.Left < -1 || rect.Right > width + 1 ||
                        rect.Top < -1 || rect.Bottom > height + 1 && !(allowShortScroll && size.Height == 416))
                        throw new InvalidOperationException($"Action clipped: {state} {size} {rect}");
                    if (action == FinishInstall)
                    {
                        var tip = Bounds(RestoreTip);
                        if (RestoreTip.Visibility != Visibility.Visible || tip.Height <= 0 || tip.Width <= 0 ||
                            tip.Left < -1 || tip.Right > width + 1 || tip.Top < Bounds(LoginDetails).Bottom - 1 ||
                            tip.Bottom > rect.Top || !RestoreTip.Text.Contains("DNS"))
                            throw new InvalidOperationException($"Network reminder clipped or incorrect: {state} {tip}");
                    }
                    if (action == Next)
                    {
                        var option = Bounds(AutoIp);
                        if (AutoIp.Visibility != Visibility.Visible || option.Height < 20 || option.Width <= 0 ||
                            option.Top < -1 || option.Bottom > height + 1 || option.Right > width + 1 ||
                            option.Top < Bounds(Adapters).Bottom || option.Bottom > Bounds(Confirmed).Top ||
                            Bounds(Confirmed).Bottom > rect.Top)
                            throw new InvalidOperationException($"Automatic IP clipped: {state} {size} {option}");
                    }
                    if (rect.Bottom > height + 1)
                    {
                        Confirmed.IsChecked = true;
                        Shell.UpdateLayout();
                        var end = Bounds(action);
                        if (!Next.IsEnabled || end.Bottom > height + 1 || end.Top < -1 ||
                            end.Left < -1 || end.Right > width + 1)
                            throw new InvalidOperationException($"Action unreachable: {state} {size}");
                        Confirmed.IsChecked = false;
                    }
                }
            }
            SetLanguage(savedEnglish);
            Viewport.ScrollToTop();
            LayoutPage();
        }

        void CheckSteps(int current, bool backupOnly = false)
        {
            var steps = Steps.Items.Cast<Stage>().ToArray();
            string[] labels = backupOnly ? ["连接设备", "备份准备", "备份分区", "备份完成"]
                : ["连接设备", "安装准备", "引导与备份", "刷入固件", "刷机完成"];
            if ((Success.Visibility == Visibility.Visible) != (current == 5))
                throw new InvalidOperationException("Premature or missing completion page");
            if (steps.Length != labels.Length || Repository.IsEnabled != (current < 3) ||
                Author.IsEnabled != Repository.IsEnabled)
                throw new InvalidOperationException("Wrong wizard route");
            for (int i = 0; i < steps.Length; i++)
                if (steps[i] != new Stage(i + 1, labels[i], i + 1 == current, i + 1 < current))
                    throw new InvalidOperationException("Wrong step indicator");
        }

        SetLanguage(false);
        LayoutPage();
        CheckSteps(1);
        if (Repository.NavigateUri != new Uri("https://github.com/yahuisme/sbe1v1k-immortalwrt") ||
            Author.NavigateUri != new Uri("https://ryanz.de"))
            throw new InvalidOperationException("Wrong sidebar links");
        if (AutoIp.Visibility != Visibility.Visible || AutoIp.IsEnabled || AutoIp.IsChecked == true ||
            AutoIp.ActualWidth <= 0 || AutoIp.ActualHeight <= 0)
            throw new InvalidOperationException("Automatic IP must be visible before adapter selection");
        if (Next.IsEnabled || Records.IsExpanded || ManualAddress.Visibility != Visibility.Collapsed ||
            Destination.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Unexpected initial state");
        CheckViewport(Next, "initial");
        var valid = new Link("offline", 1, new string('W', 200), "001122334455");
        var invalid = new Link("invalid", 0, "Other", "001122334456");
        ListAdapters([valid, valid with { Index = 2 }]);
        if (Adapters.SelectedIndex != -1) throw new InvalidOperationException("Ambiguous adapter selected");
        ListAdapters([invalid, valid]);
        if (Adapters.SelectedIndex != 1 || ManualAddress.Visibility != Visibility.Collapsed ||
            !Confirmed.IsEnabled || Confirmed.IsChecked == true || Next.IsEnabled)
            throw new InvalidOperationException("Expected manual confirmation for only eligible adapter");
        ListAdapters([invalid, valid with { Label = "DHCP" }]);
        if (Adapters.SelectedIndex != 1 || Confirmed.IsEnabled || !NetworkHint.Text.Contains("DHCP"))
            throw new InvalidOperationException("Live lease accepted");
        ListAdapters([invalid, valid]);
        if (Adapters.SelectedIndex != 1 || !Confirmed.IsEnabled || Next.IsEnabled || ManualAddress.Visibility != Visibility.Collapsed ||
            ConfirmLabel.Text != DirectConnection.Zh)
            throw new InvalidOperationException("Refresh after manual IP retained the old error");
        Adapters.SelectedIndex = 0;
        if (Confirmed.IsEnabled || Next.IsEnabled || !NetworkHint.Text.Contains("DHCP") || NetworkHint.Visibility != Visibility.Visible ||
            ManualAddress.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Unknown adapter accepted");
        var pending = valid with { Id = "other", Index = 3, Mac = "001122334457" };
        ListAdapters([invalid, pending with { Label = "Other network" }]);
        Adapters.SelectedIndex = 1;
        if (!waitingForIsolation || AutoIp.Visibility != Visibility.Visible || AutoIp.IsEnabled || AutoIp.IsChecked == true ||
            !NetworkHint.Text.Contains("VPN") || ManualAddress.Visibility != Visibility.Collapsed || Confirmed.IsEnabled)
            throw new InvalidOperationException("Isolation failure hid automatic setup or prompted manual configuration");
        CheckViewport(Next, "isolation");
        ListAdapters([invalid, pending with { Label = "Boot lease" }]);
        foreach (bool en in new[] { true, false })
        {
            SetLanguage(en);
            if (!Automatic || !AutoIp.IsEnabled || !Confirmed.IsEnabled || Confirmed.IsChecked == true || Next.IsEnabled ||
                ManualAddress.Visibility != Visibility.Collapsed || !NetworkHint.Text.Contains("LAN1") ||
                ConfirmLabel.Text != DirectConnection.Get(en))
                throw new InvalidOperationException("A cached recovery lease must offer automatic setup and require LAN1 confirmation");
        }
        ListAdapters([invalid, pending with { Label = "Auto" }]);
        LayoutPage();
        if (waitingForIsolation || !AutoIp.IsEnabled || !Automatic || ManualAddress.Visibility != Visibility.Collapsed || Next.IsEnabled ||
            !Summary().Contains("preflight=pending") || !NetworkHint.Text.Contains("勾选") || !NetworkHint.Text.Contains("LAN1") ||
            NetworkHint.Text.Contains("继续") || !ConfirmLabel.Text.Contains("LAN1") || ConfirmLabel.Text.Contains("手动"))
            throw new InvalidOperationException("Missing DHCP shortcut or stale confirmation");
        CheckViewport(Next, "automatic");
        SetLanguage(true);
        if (Next.IsEnabled || !NetworkHint.Text.Contains("LAN1") || NetworkHint.Text.Contains("Continue"))
            throw new InvalidOperationException("Continue suggested before LAN1 confirmation");
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled || !NetworkHint.Text.Contains("Continue") || !NetworkHint.Text.Contains("temporary"))
            throw new InvalidOperationException("Missing automatic setup instruction");
        SetLanguage(false);
        if (!Next.IsEnabled || !NetworkHint.Text.Contains("继续") || !NetworkHint.Text.Contains("授权"))
            throw new InvalidOperationException("Language switch lost IP setup instruction");
        CheckViewport(Next, "automatic-confirmed");
        Confirmed.IsChecked = false;
        if (Next.IsEnabled || !NetworkHint.Text.Contains("勾选") || NetworkHint.Text.Contains("继续"))
            throw new InvalidOperationException("Stale automatic setup instruction");
        Confirmed.IsChecked = true;
        SetupUnverified(pending with { Label = "Auto" });
        if (Confirmed.IsChecked == true || !Confirmed.IsEnabled || Next.IsEnabled || Automatic ||
            ManualAddress.Visibility != Visibility.Visible || !NetworkHint.Text.Contains("核对") ||
            !ConfirmLabel.Text.Contains("已核对 IP") || Notice.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Unverified setup must recheck without retrying or keeping consent");
        CheckViewport(Next, "recheck", allowShortScroll: true);
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled) throw new InvalidOperationException("Recheck still requires Refresh");
        ListAdapters([invalid, pending with { Label = "Auto" }]);
        if (Automatic || Next.IsEnabled || !Confirmed.IsEnabled || ConfirmLabel.Text != "已核对 IP 并直连 LAN1")
            throw new InvalidOperationException("Refresh changed IP source or retried setup");
        AutoIp.IsChecked = true;
        if (!Automatic || Next.IsEnabled) throw new InvalidOperationException("Explicit retry unavailable");
        Confirmed.IsChecked = true;
        AutoIp.IsChecked = false;
        if (Next.IsEnabled || ManualAddress.Visibility != Visibility.Visible || !ConfirmLabel.Text.Contains("手动"))
            throw new InvalidOperationException("Switch to manual IP kept automatic consent");
        ListAdapters([invalid, pending with { Label = "Auto" }]);
        if (!AutoIp.IsEnabled || Automatic || Next.IsEnabled || ManualAddress.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Refresh discarded an explicit manual choice");
        Adapters.SelectedIndex = 0;
        ListAdapters([invalid, pending]);
        if (Adapters.SelectedIndex != 0 || Next.IsEnabled || Confirmed.IsEnabled)
            throw new InvalidOperationException("Disconnected adapter replaced the selection");
        Adapters.SelectedIndex = 1;
        if (Next.IsEnabled || !Confirmed.IsEnabled || AutoIp.IsEnabled || AutoIp.Visibility != Visibility.Visible || !NetworkHint.Text.Contains("DHCP") ||
            !NetworkHint.Text.Contains("手动") ||
            ManualAddress.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Pending address bypassed confirmation or lost cue");
        CheckViewport(Next, "manual", allowShortScroll: true);
        LayoutPage();
        string? copied = null;
        copyText = text => copied = text;
        try
        {
            void ClickValue(System.Windows.Controls.Button button, string expected)
            {
                copied = null;
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                if (!button.IsEnabled || button.ActualWidth <= 0 || copied != expected ||
                    CopyHint.Text != "已复制" || Confirmed.IsChecked == true || Next.IsEnabled)
                    throw new InvalidOperationException("Network value copy failed or changed confirmation");
            }
            ClickValue(CopyIp, "172.16.252.252");
            ClickValue(CopyMask, "255.255.0.0");
            English.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            LayoutPage();
            if (CopyHint.Text != "Copied" || !NetworkHint.Text.Contains("DHCP unverified") || Next.IsEnabled ||
                !Equals(Next.Content, "Continue") || !Equals(CopyLink.Header, "Copy Repository Link"))
                throw new InvalidOperationException("Language switch changed pending network setup");
            Chinese.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            copyText = _ => throw new System.Runtime.InteropServices.ExternalException();
            CopyIp.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!CopyHint.Text.Contains("复制失败")) throw new InvalidOperationException("Clipboard error hidden");
        }
        finally { copyText = Clipboard.SetText; }
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled) throw new InvalidOperationException("Missing next action");
        ContinueSetup(Next, new RoutedEventArgs());
        BackupOnly.IsChecked = true;
        SetFolder(AppContext.BaseDirectory);
        if (Destination.Visibility != Visibility.Visible || !Start.IsEnabled || Resume.IsEnabled ||
            Resume.Visibility != Visibility.Visible || !BootHint.Text.Contains("返回"))
            throw new InvalidOperationException("Offline preparation must allow boot, not recovery-only backup");
        Run(Resume, new RoutedEventArgs());
        if (active != null || retryBackup || !Start.IsEnabled)
            throw new InvalidOperationException("Offline resume started a run or locked the route");
        BackupOnly.IsChecked = false;
        SetFolder("");
        GoBack(Back, new RoutedEventArgs());
        Confirmed.IsChecked = true;
        var renamed = pending with { Label = "LAN1" };
        ListAdapters([renamed, valid]);
        if (!ReferenceEquals(Adapters.SelectedItem, renamed) || Next.IsEnabled || Confirmed.IsChecked == true)
            throw new InvalidOperationException("Refresh lost adapter identity or retained consent");
        ListAdapters([valid]);
        if (Adapters.SelectedItem != null || Confirmed.IsEnabled || Next.IsEnabled)
            throw new InvalidOperationException("Silently switched adapter on removal");
        Adapters.SelectedIndex = 0;
        Confirmed.IsChecked = true;
        Adapters.SelectedIndex = -1;
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Changed adapter");
        ListAdapters([invalid, valid]);
        Confirmed.IsChecked = true;
        // The live check required only LAN1 consent. A disconnected adapter now needs manual IP confirmation.
        if (CheckNetwork(valid with { Label = "Offline" }) || Connected || Next.IsEnabled ||
            Confirmed.IsChecked == true || ManualAddress.Visibility != Visibility.Visible || !ConfirmLabel.Text.Contains("手动"))
            throw new InvalidOperationException("Direct connection consent reused for offline manual setup");
        SetLanguage(true);
        if (!ConfirmLabel.Text.Contains("Manual IP")) throw new InvalidOperationException("Missing manual IP confirmation");
        SetLanguage(false);
        Confirmed.IsChecked = true;
        if (!CheckNetwork(valid with { Label = "Offline" }) || !Connected)
            throw new InvalidOperationException("Repeated manual confirmation on unchanged adapter");
        ListAdapters([invalid, valid]);
        Confirmed.IsChecked = true;
        ChooseDestination();
        CheckSteps(2);
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled ||
            Start.Visibility != Visibility.Visible || Resume.Visibility != Visibility.Collapsed ||
            Start.ActualWidth <= 0 || Start.ActualWidth > Destination.ActualWidth ||
            PrepTitle.Text != "安装准备" || BackupMode || CriticalBackup.IsChecked != true ||
            FullBackup.IsChecked != false || !FolderHint.Text.Contains("256 MiB"))
            throw new InvalidOperationException("Unexpected default preparation");
        FullBackup.IsChecked = true;
        if (CriticalBackup.IsChecked != false || !FolderHint.Text.Contains("9 GiB") ||
            !FolderHint.Text.Contains("NTFS") || !FolderHint.Text.Contains("exFAT") || FolderHint.Text.Contains("256 MiB"))
            throw new InvalidOperationException("Stale full-backup requirements");
        BackupOnly.IsChecked = true;
        CheckSteps(2, true);
        LayoutPage();
        if (ChooseImage.Visibility != Visibility.Collapsed || !BackupMode || PrepTitle.Text != "备份准备" || FullBackup.IsChecked != true ||
            Start.Visibility != Visibility.Visible || Resume.Visibility != Visibility.Visible ||
            !Equals(Resume.Content, "仅备份（已在恢复页）") || Resume.Style != FindResource("Plain") ||
            Resume.ActualWidth <= 0 || Resume.ActualWidth > Destination.ActualWidth)
            throw new InvalidOperationException("Missing independent backup entry");
        CriticalBackup.IsChecked = true;
        if (!BackupMode || FullBackup.IsChecked != false || !FolderHint.Text.Contains("256 MiB") || FolderHint.Text.Contains("9 GiB"))
            throw new InvalidOperationException("Scope changed the backup route or kept stale requirements");
        BackupOnly.IsChecked = false;
        CheckSteps(2);
        if (PrepTitle.Text != "安装准备" || Resume.Visibility != Visibility.Collapsed || CriticalBackup.IsChecked != true)
            throw new InvalidOperationException("Stale backup mode");
        GoBack(Back, new RoutedEventArgs());
        CheckSteps(1);
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Stale confirmation");
        Confirmed.IsChecked = true;
        SetFolder(AppContext.BaseDirectory);
        SelectFolder("relative");
        if (Output.Text.Length != 0 || EmptyPath.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled ||
            !Notice.Text.Contains("目录不可用")) throw new InvalidOperationException("Stale backup destination");
        SetFolder(AppContext.BaseDirectory);
        ChooseDestination();
        PrepareRun();
        for (int pick = 0; pick < 2; pick++)
        {
            WaitForFirmware();
            CheckSteps(2);
            if (Destination.Visibility != Visibility.Visible || Session.Visibility != Visibility.Collapsed ||
                Activity.IsIndeterminate || Output.Text != AppContext.BaseDirectory)
                throw new InvalidOperationException("Busy while choosing firmware");
            VerifyFirmware();
            CheckSteps(2);
            if (Session.Visibility != Visibility.Visible || !Activity.IsIndeterminate || Status.Text != "正在校验固件")
                throw new InvalidOperationException("Premature boot while verifying firmware");
        }
        WaitForFirmware();
        ReturnToSetup(valid, "", true, false);
        if (Notice.Visibility != Visibility.Collapsed || !Start.IsEnabled || !Connected || BackupMode ||
            Destination.Visibility != Visibility.Visible || Output.Text != AppContext.BaseDirectory)
            throw new InvalidOperationException("Cancelling the picker should return quietly");
        CheckViewport(Start, "preparation");
        BackupOnly.IsChecked = true;
        if (!Resume.IsEnabled) throw new InvalidOperationException("Live recovery backup unavailable");
        StartSession(true);
        outcome = Outcome.Timeout;
        ReturnToSetup(valid, "超时", false, retryBackup);
        if (retryBackup || Connection.Visibility != Visibility.Visible || !Adapters.IsEnabled || Next.IsEnabled)
            throw new InvalidOperationException("Choosing resume is not page identification");
        Confirmed.IsChecked = true;
        ContinueSetup(Next, new RoutedEventArgs());
        BackupOnly.IsChecked = false;
        StartSession(false);
        outcome = Outcome.Stopped;
        ReturnToSetup(valid, "已停止。", true, true);
        if (Destination.Visibility != Visibility.Visible || !Connected || !retryBackup || !Resume.IsEnabled ||
            Output.Text != AppContext.BaseDirectory || Start.Visibility == Visibility.Visible ||
            !BootHint.Text.Contains("仅备份") || !BootHint.Text.Contains("重新开始"))
            throw new InvalidOperationException("Stop should keep only the recovery backup retry");
        CheckViewport(Resume, "stopped-backup");
        GoBack(Back, new RoutedEventArgs());
        if (Connection.Visibility != Visibility.Visible || Next.IsEnabled || !retryBackup)
            throw new InvalidOperationException("Cancelled backup lost the recovery page");
        ListAdapters([valid with { Label = "Other network" }]);
        if (!CanRecheckIsolation || Adapters.IsEnabled || AutoIp.IsEnabled || Confirmed.IsEnabled)
            throw new InvalidOperationException("Isolation recheck disabled during backup retry");
        ListAdapters([pending, valid with { Index = 2 }]);
        if (Adapters.SelectedItem != null || Next.IsEnabled || Adapters.IsEnabled)
            throw new InvalidOperationException("Backup retry switched adapters on removal");
        ListAdapters([valid with { Label = "Offline" }]);
        if (Confirmed.IsEnabled || Next.IsEnabled || NetworkHint.Text.Contains("通电后"))
            throw new InvalidOperationException("Recovery retry needs a live link");
        ListAdapters([invalid, valid, pending]);
        if (!ReferenceEquals(Adapters.SelectedItem, valid) || !Confirmed.IsEnabled || Automatic || Next.IsEnabled)
            throw new InvalidOperationException("Recovery retry did not recheck the original adapter");
        Confirmed.IsChecked = true;
        ContinueSetup(Next, new RoutedEventArgs());
        if (Start.Visibility == Visibility.Visible || Resume.Visibility != Visibility.Visible || !Resume.IsEnabled)
            throw new InvalidOperationException("Cancelled backup allowed a fresh installation");
        StartSession(true);
        ReturnToSetup(valid with { Label = "Old name" }, "下载失败", true, true);
        CheckSteps(2, true);
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Output.Text != AppContext.BaseDirectory || !Connected ||
            !BackupMode || BackupOnly.Visibility != Visibility.Collapsed || !BootHint.Text.Contains("保持供电") ||
            Resume.Visibility != Visibility.Visible || !Equals(Resume.Content, "重新备份") ||
            !Resume.IsEnabled || Resume.Style != FindResource("Primary") || Start.Visibility != Visibility.Collapsed ||
            !Notice.Text.Contains("重新备份") || Notice.Text.Contains("恢复原网络设置"))
            throw new InvalidOperationException("Missing backup retry or network instructions");
        GoBack(Back, new RoutedEventArgs());
        CheckSteps(1, true);
        if (Connected || Next.IsEnabled) throw new InvalidOperationException("Stale retry confirmation");
        Confirmed.IsChecked = true;
        ContinueSetup(Next, new RoutedEventArgs());
        CheckSteps(2, true);
        if (!retryBackup || Start.Visibility != Visibility.Collapsed || ChooseImage.Visibility != Visibility.Collapsed ||
            BackupOnly.Visibility != Visibility.Collapsed || Resume.Visibility != Visibility.Visible || !Resume.IsEnabled ||
            !Equals(Resume.Content, "重新备份") || !BootHint.Text.Contains("保持供电"))
            throw new InvalidOperationException("Back enabled boot or installation during backup retry");
        StartSession(true);
        CheckSteps(3, true);
        PageReady(true);
        if (resetPrompted || Status.Text != "正在备份") throw new InvalidOperationException("Retry requested Reset");
        var unavailable = new Recovery.FolderUnavailable(new System.IO.IOException("offline"));
        ReturnToSetup(valid, RejectFolder(unavailable), true, true);
        if (!retryBackup || Output.Text.Length != 0 || Resume.IsEnabled || Start.Visibility != Visibility.Collapsed ||
            !Notice.Text.Contains("重新选择") || Notice.Text.Contains("重新备份") || !Pick.IsEnabled)
            throw new InvalidOperationException("Late destination failure must require reselection before retry");
        SetFolder(AppContext.BaseDirectory);
        if (!Resume.IsEnabled || Start.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Folder reselection lost the recovery-only route");
        ReturnToSetup(valid, "目录不可用", true, false);
        CheckSteps(2);
        if (Destination.Visibility != Visibility.Visible || !Connected || Output.Text != AppContext.BaseDirectory ||
            BackupMode || BackupOnly.Visibility != Visibility.Visible || Resume.Visibility != Visibility.Collapsed ||
            Start.Visibility != Visibility.Visible || Resume.Style != FindResource("Plain"))
            throw new InvalidOperationException("Pre-boot directory failure lost settings");
        Adapters.SelectedIndex = 0;
        NetworkResult(null);
        Confirmed.IsChecked = true;
        ReturnToSetup(invalid, "下载失败", true, true);
        if (Connection.Visibility != Visibility.Visible || Confirmed.IsChecked == true || Next.IsEnabled || Confirmed.IsEnabled ||
            Notice.Text.Contains("重新备份"))
            throw new InvalidOperationException("Isolation not rechecked");
        Adapters.SelectedIndex = 1;
        StartSession(false);
        outcome = Outcome.Incompatible;
        ReturnToSetup(valid, "请勿刷写或重试。", false, false);
        CheckViewport(Stop, "incompatible");
        GoBack(Back, new RoutedEventArgs());
        Confirmed.IsChecked = true;
        ContinueSetup(Next, new RoutedEventArgs());
        if (Session.Visibility != Visibility.Visible || Destination.Visibility == Visibility.Visible || Connected || Next.IsEnabled ||
            !Stop.IsEnabled || !Equals(Stop.Content, "退出助手") || Status.Text != "已停止" || !Cue.Text.Contains("请勿刷写或重试"))
            throw new InvalidOperationException("Unsafe retry");
        StartSession(false);
        using (var stopped = active = new CancellationTokenSource())
        {
            RequestStop();
            Prompt(Tftp.Cue.Ready);
            if (resetPrompted || Status.Text.Contains("接通电源"))
                throw new InvalidOperationException("Power cue after cancellation");
        }
        active = null;
        StartSession(false);
        addressPending = true;
        System.Windows.Media.Transform? held = null;
        foreach (var (cue, expected) in new[] { (Tftp.Cue.Ready, "按住 Reset，接通电源"),
                     (Tftp.Cue.FirstImage, "保持按住 Reset"), (Tftp.Cue.SecondImage, "保持按住 Reset") })
        {
            Prompt(cue);
            CheckViewport(Cue, "reset-" + cue);
            if (cue == Tftp.Cue.Ready && (!addressPending || ProgressLabel.Text.Contains("IP 已核对")))
                throw new InvalidOperationException("IP confirmed before power-on");
            if (cue == Tftp.Cue.FirstImage && (addressPending || !ProgressLabel.Text.Contains("IP 已核对")))
                throw new InvalidOperationException("Missing live IP confirmation before transfer");
            held ??= Symbol.RenderTransform;
            if (held != Symbol.RenderTransform || held.Value.OffsetY <= 0 ||
                cue != Tftp.Cue.Ready && !ProgressLabel.Text.Contains(cue == Tftp.Cue.FirstImage ? "1 / 2" : "2 / 2"))
                throw new InvalidOperationException("Reset gesture restarted or transfer missing");
            if (Status.Text != expected || !Stop.IsEnabled || !resetPrompted || Symbol.Stroke != System.Windows.Media.Brushes.DarkOrange)
                throw new InvalidOperationException("Wrong Reset cue");
        }
        WaitingForPage(false);
        if (Status.Text != "保持按住 Reset" || !ProgressLabel.Text.Contains("链路"))
            throw new InvalidOperationException("Lost hold cue");
        WaitingForPage(true);
        if (Status.Text != "保持按住 Reset" || !ProgressLabel.Text.Contains("识别"))
            throw new InvalidOperationException("Early release");
        PageReady(false);
        CheckViewport(Cue, "release");
        if (Symbol.RenderTransform.Value.OffsetY >= 0 || Symbol.Stroke != System.Windows.Media.Brushes.SeaGreen ||
            Status.Text != "松开 Reset" || ProgressLabel.Text != "")
            throw new InvalidOperationException("Missing release");
        outcome = Outcome.Incompatible;
        ReturnToSetup(valid, StopMessage("不兼容，已停止。"), false, false);
        if (!Cue.Text.Contains("若仍按住 Reset，请松手")) throw new InvalidOperationException("Missing release on failure");
        SetRetry(null);
        StartSession(true);
        PageReady(true);
        if (StopMessage("已停止。").Zh != "已停止。") throw new InvalidOperationException("Unexpected Reset cue");
        StartSession(false);
        Prompt(Tftp.Cue.Ready);
        PageReady(false);
        BackupProgress(3L << 30, 7L << 30);
        await System.Windows.Threading.Dispatcher.Yield();
        LayoutPage();
        if (Activity.IsIndeterminate || Activity.Value != (3L << 30) || Activity.Maximum != (7L << 30) ||
            !ProgressLabel.Text.Contains("3072") || Status.Text != "松开 Reset")
            throw new InvalidOperationException("Missing backup byte progress or release cue");
        SetLanguage(true);
        if (!ProgressLabel.Text.Contains("MiB") || Status.Text != "Release Reset")
            throw new InvalidOperationException("Lost transfer state on language change");
        SetLanguage(false);
        BackupProgress(7L << 30, 7L << 30);
        await System.Windows.Threading.Dispatcher.Yield();
        CheckSteps(3);
        if (!Activity.IsIndeterminate || !ProgressLabel.Text.Contains("SHA-256") || InstallOptions.Visibility != Visibility.Collapsed ||
            ShowBackup.Visibility != Visibility.Collapsed || backup != null)
            throw new InvalidOperationException("Unverified backup");
        var sample = new Images.Package([1], new(Images.Mark.Unspecified, 512, 96, 4608));
        imageName = new string('W', 200);
        var saved = new Recovery.Backup(System.IO.Path.Combine(AppContext.BaseDirectory, "boot"),
            [(Images.First, BootPins.FirstSize, BootPins.FirstSha)], new("mainline", false, true));
        SetRetry(valid);
        StartSession(true);
        Verified(saved, true);
        if (InstallOptions.Visibility != Visibility.Collapsed || !Cue.Text.Contains("仅备份") || !Cue.Text.Contains("重新开始"))
            throw new InvalidOperationException("Backup retry implied installation could resume");
        SetFolder("");
        FullBackup.IsChecked = true;
        criticalRetry = true;
        Destination.IsEnabled = true;
        SetRetry(valid);
        ChooseDestination();
        SetFolder(AppContext.BaseDirectory);
        if (FullBackup.IsEnabled || Resume.IsEnabled || Start.Visibility != Visibility.Collapsed ||
            !BootHint.Text.Contains("关键分区") || !BootHint.Text.Contains("勿刷写"))
            throw new InvalidOperationException("Full backup retry unlocked before scope change");
        SetFolder("");
        CriticalBackup.IsChecked = true;
        SetFolder(AppContext.BaseDirectory);
        if (!Resume.IsEnabled || !BackupMode || ChooseImage.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Missing critical-only retry");
        StartSession(true);
        Verified(saved with { Device = new("mainline", false, false, Block: "gpt") }, true);
        if (InstallOptions.Visibility != Visibility.Collapsed || !Cue.Text.Contains("请勿刷写") || Cue.Text.Contains("重新开始"))
            throw new InvalidOperationException("GPT lock lost after critical backup");
        SetRetry(null);
        foreach (string profile in new[] { "mainline", "expanded", "large" })
        {
            bool large = profile == "large";
            StartSession(false);
            firmware = sample;
            Verified(saved with { Device = new(profile, true, true) }, false);
            LayoutPage();
            if (!Cue.Text.Contains(ExitNetworkHint().Zh) || Selection != Recovery.Plan.SystemOnly || KeepBoot.Visibility != Visibility.Visible ||
                Standard.Visibility != Visibility.Visible || Expanded.Visibility != Visibility.Visible || Qwrt.Visibility != Visibility.Collapsed ||
                !Equals(Expanded.Content, "完整安装 · 大分区") ||
                Write.ActualWidth <= 0 || Write.ActualWidth > Session.ActualWidth || Session.ActualWidth > Viewport.ActualWidth)
                throw new InvalidOperationException("Unsafe reinstall default or narrow layout");
            bool targetShown = profile == "expanded"
                ? FirmwareHint.Text.Contains("大分区升级") && PartitionDetails.Visibility == Visibility.Visible &&
                    PartitionInfo.Text.Contains("p28 0:HLOS") && PartitionInfo.Text.Contains("p27 rootfs")
                : FirmwareHint.Text.Contains(large ? "kernel" : "0:HLOS");
            if (!Write.IsEnabled || FirmwareHint.Visibility != Visibility.Visible || !targetShown || !CheckedFile.Text.Contains("手选"))
                throw new InvalidOperationException("Missing target-specific upgrade warning");
            string keepSummary = FlashSummary(backup!.Device, Selection, sample, profile);
            if (!keepSummary.Contains("保留分区表和 Web U-Boot") || keepSummary.Contains("重建") || !keepSummary.Contains("来源未验证"))
                throw new InvalidOperationException("Misleading reinstall confirmation");
            Expanded.IsChecked = true;
            string expandedSummary = FlashSummary(backup!.Device, Selection, sample, "expanded");
            if (!expandedSummary.Contains("更新 Web U-Boot") || expandedSummary.Contains("用户数据将丢失") != (profile != "expanded") ||
                expandedSummary.Contains("MiB") || expandedSummary.Contains("挂载"))
                throw new InvalidOperationException("Wrong expanded confirmation");
            if (Selection != Recovery.Plan.Expanded || Impact.Text.Contains("重建") != (profile != "expanded") ||
                PartitionInfo.Text.Contains("改名") != (profile != "expanded") || !PartitionInfo.Text.Contains("stock_hlos") ||
                Impact.Text.Contains("覆盖第 25 分区") || !PartitionInfo.Text.Contains("40") || !PartitionInfo.Text.Contains("1 GiB") ||
                !PartitionInfo.Text.Contains("32 MiB") || !PartitionInfo.Text.Contains("512 MiB") || !PartitionInfo.Text.Contains("545 MiB") ||
                !PartitionInfo.Text.Contains("4.70 GiB") || !FirmwareHint.Text.Contains("大分区升级") || !PartitionInfo.Text.Contains("手动挂载") || !PartitionInfo.Text.Contains("p28 0:HLOS"))
                throw new InvalidOperationException("Wrong expanded GPT impact or upgrade target");
            Standard.IsChecked = true;
            if (Selection != Recovery.Plan.Mainline || Impact.Text.Contains("重建") != (profile != "mainline") ||
                Impact.Text.Contains("覆盖第 25 分区") != (profile != "mainline") || Impact.Text.Contains("不恢复原厂") != large ||
                Impact.Text.Contains("stock_hlos") != (profile == "expanded") || !PartitionInfo.Text.Contains("40"))
                throw new InvalidOperationException("Wrong mainline target or reverse warning");
            firmware = sample with { Info = sample.Info with { Layout = Images.Mark.Large } };
            UpdateImpact();
            if (Write.IsEnabled || !FirmwareHint.Text.Contains("不匹配")) throw new InvalidOperationException("Wrong target enabled");
            Expanded.IsChecked = true;
            if (Write.IsEnabled) throw new InvalidOperationException("Large-only image accepted on expanded");
            firmware = sample;
            UpdateImpact();
            if (!Write.IsEnabled || FirmwareHint.Text.Contains("不匹配")) throw new InvalidOperationException("Stale refusal");
            KeepBoot.IsChecked = true;
            ReportInstall(Recovery.Phase.Prepare);
            if (attempted || !Status.Text.Contains("准备接收") || Status.Text.Contains("擦除"))
                throw new InvalidOperationException("Prepare is RAM only");
        }
        StartSession(false);
        firmware = sample with { Info = sample.Info with { Layout = Images.Mark.Spectrum, HasFwtool = false } };
        Verified(saved with { Device = new("qwrt", true, true) }, false);
        LayoutPage();
        if (Selection != Recovery.Plan.SystemOnly || !Cue.Text.Contains("QWRT") || !FirmwareHint.Text.Contains("CDT") ||
            !FirmwareHint.Text.Contains("10 秒") || !FirmwareHint.Text.Contains("5 次") || CheckedFile.Text.Contains("CRC32") ||
            Expanded.Visibility != Visibility.Visible || Qwrt.Visibility != Visibility.Visible || Standard.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Missing QWRT reinstall safeguards");
        var lockedInstall = RunInstall(() =>
        {
            ReportInstall(Recovery.Phase.Check);
            throw new Recovery.QwrtLocked();
        });
        await lockedInstall;
        if (attempted || installing || firmware == null || InstallOptions.Visibility != Visibility.Visible ||
            ShowBackup.Visibility != Visibility.Visible || !Notice.Text.Contains("尚未解锁") || !Cue.Text.Contains("QWRT") ||
            !Write.IsEnabled || Selection != Recovery.Plan.SystemOnly)
            throw new InvalidOperationException("Locked preflight must preserve the session without starting a write");
        Standard.IsChecked = true;
        if (!Write.IsEnabled || Notice.Visibility != Visibility.Collapsed || Impact.Text.Contains("重建") ||
            FirmwareHint.Text.Contains("Reset") || FirmwareHint.Text.Contains("CDT"))
            throw new InvalidOperationException("Leaving QWRT must not require unlock or rewrite GPT");
        Expanded.IsChecked = true;
        if (!Impact.Text.Contains("重建") || FirmwareHint.Text.Contains("Reset") || !Write.IsEnabled)
            throw new InvalidOperationException("Leaving QWRT for expanded must change GPT without unlock");
        Qwrt.IsChecked = true;
        SetLanguage(true);
        LayoutPage();
        if (Selection != Recovery.Plan.Qwrt || !FirmwareHint.Text.Contains("CDT") || !FirmwareHint.Text.Contains("Reset") ||
            !PartitionInfo.Text.Contains("40") || Write.ActualWidth <= 0 || Write.ActualWidth > Session.ActualWidth)
            throw new InvalidOperationException("Missing English QWRT warning");
        SetLanguage(false);
        StartSession(false);
        firmware = sample with { Info = new(Images.Mark.Mainline, 8 << 20, 123 << 20, 132 << 20) };
        Verified(saved with { Device = new("large", true, true) }, false);
        LayoutPage();
        if (Selection != Recovery.Plan.Expanded || KeepBoot.Visibility != Visibility.Collapsed || Standard.Visibility != Visibility.Collapsed ||
            Expanded.Visibility != Visibility.Collapsed || Qwrt.Visibility != Visibility.Collapsed || !Write.IsEnabled ||
            !Equals(Write.Content, "完整安装 · 大分区") || !PartitionInfo.Text.Contains("改名") || !PartitionInfo.Text.Contains("不保证") ||
            !FirmwareHint.Text.Contains("内核") || !PartitionInfo.Text.Contains("p28 0:HLOS"))
            throw new InvalidOperationException("Oversized mainline pin must offer only expanded and warn about p25");
        Verified(saved with { Device = new("expanded", true, true) }, false);
        if (Selection != Recovery.Plan.SystemOnly || !Write.IsEnabled || PartitionInfo.Text.Contains("改名") || Impact.Text.Contains("重建"))
            throw new InvalidOperationException("Expanded reinstall must keep the existing GPT");
        firmware = sample with { Info = sample.Info with { Layout = Images.Mark.Qwrt } };
        Verified(saved with { Device = new("expanded", true, true) }, false);
        if (Selection != Recovery.Plan.Qwrt || !Impact.Text.Contains("覆盖第 25 分区") || !FirmwareHint.Text.Contains("CDT"))
            throw new InvalidOperationException("Leaving expanded for QWRT must warn about p25 and CDT");
        string qwrtSummary = FlashSummary(backup!.Device, Selection, firmware!, "qwrt");
        if (!qwrtSummary.Contains("CDT") || !qwrtSummary.Contains("覆盖第 25 分区"))
            throw new InvalidOperationException("Missing QWRT confirmation warnings");
        Verified(saved, false);
        if (Selection != Recovery.Plan.Qwrt || Standard.Visibility != Visibility.Collapsed || Qwrt.Visibility != Visibility.Collapsed ||
            !Write.Content.ToString()!.Contains("QWRT") || Impact.Text.Contains("重建") || !FirmwareHint.Text.Contains("CDT"))
            throw new InvalidOperationException("Single QWRT choice must name the target and keep GPT");
        Verified(saved with { Device = new("large", true, true), CanMainline = false }, false);
        if (InstallOptions.Visibility != Visibility.Collapsed || Stop.Visibility != Visibility.Visible ||
            !Cue.Text.Contains("布局") || !Cue.Text.Contains("退出后") || !Cue.Text.Contains("手动恢复"))
            throw new InvalidOperationException("No compatible layout must leave only backup actions");
        StartSession(false);
        firmware = sample;
        Verified(saved with { Device = new("factory", false, true, "compact") }, false);
        if (!InstallHint.Text.Contains("用户数据将丢失") || InstallHint.Text.Contains("第 27 分区起") ||
            !FlashSummary(backup!.Device, Selection, sample, "mainline").Contains("用户数据将丢失"))
            throw new InvalidOperationException("Compact source must warn about data loss regardless of numbering");
        foreach (bool en in new[] { true, false })
        {
            SetLanguage(en);
            if (!PartitionInfo.Text.Contains("P26 rootfs") || !PartitionInfo.Text.Contains("P39 rsvd_2") ||
                !PartitionInfo.Text.Contains("P40") || !PartitionInfo.Text.Contains("Web U-Boot"))
                throw new InvalidOperationException("Compact source confused with the target partition numbers");
        }
        Verified(saved with { Device = new("large", false, true) }, false);
        if (Selection != Recovery.Plan.Mainline || KeepBoot.Visibility != Visibility.Collapsed || !Impact.Text.Contains("重建") ||
            !Impact.Text.Contains("第 25 分区") || !Cue.Text.Contains("旧版"))
            throw new InvalidOperationException("Legacy large must migrate when boot is not ready");
        Verified(saved with { Device = new("expanded", false, true) }, false);
        if (Selection != Recovery.Plan.Expanded || KeepBoot.Visibility != Visibility.Collapsed || Impact.Text.Contains("重建"))
            throw new InvalidOperationException("Never default away from expanded");
        firmware = sample with { Info = sample.Info with { Layout = Images.Mark.Large } };
        Verified(saved with { Device = new("large", true, true), CanMainline = false }, false);
        if (Selection != Recovery.Plan.SystemOnly || !Write.IsEnabled || !Write.Content.ToString()!.Contains("旧版") ||
            Expanded.Visibility != Visibility.Collapsed || Standard.Visibility != Visibility.Collapsed || Impact.Text.Contains("重建"))
            throw new InvalidOperationException("Legacy large-only image must keep existing boot and GPT");
        Verified(saved with { Device = new("large", false, true) }, false);
        if (InstallOptions.Visibility != Visibility.Collapsed || ShowBackup.Visibility != Visibility.Visible)
            throw new InvalidOperationException("No new large installation");
        StartSession(false);
        firmware = sample;
        Verified(saved with { Device = new("mainline", false, false) }, false);
        CheckSteps(4, true);
        if (InstallOptions.Visibility != Visibility.Collapsed || Stop.Visibility != Visibility.Visible ||
            ShowBackup.Visibility != Visibility.Visible || !Cue.Text.Contains("请勿刷写") || !Cue.Text.Contains("手动恢复"))
            throw new InvalidOperationException("Unpaired recovery allowed a write");
        StartSession(false);
        firmware = sample;
        Verified(saved with { Device = new("factory", false, false, "tail", "env_crc") }, false);
        if (InstallOptions.Visibility != Visibility.Collapsed || !Cue.Text.Contains("CRC") ||
            !LogBox.Text.Contains("原厂布局") || !LogBox.Text.ReplaceLineEndings("\n").Contains(Cue.Text))
            throw new InvalidOperationException("Missing read-only reason in the log");
        ListAdapters([valid]);
        Adapters.SelectedItem = valid;
        NetworkResult(null);
        Records.IsExpanded = true;
        Log(@"C:\private\secret.key 172.16.252.252 001122334455 key=secret");
        copyText = text => copied = text;
        try
        {
            SetLanguage(true);
            LayoutPage();
            CopyDiagnostics.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!Equals(CopyDiagnostics.Content, "Copied") || CopyDiagnostics.ActualWidth <= 0 ||
                CopyDiagnostics.ActualWidth > Records.ActualWidth || !LogBox.Text.Contains("secret.key") ||
                copied != $"SBE1V1K {ToolVersion.Text} | stage=Backup | result=Blocked | preflight=checked | source=factory | block=env_crc | reboot=unobserved" ||
                InstallOptions.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Unsafe or missing diagnostic summary");
            SetLanguage(false);
            Verified(saved with { Device = new("mainline", false, false, Block: "key=secret") }, false);
            CopyDiagnostics.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (copied == null || !copied.Contains("block=unknown") || copied.Contains("secret"))
                throw new InvalidOperationException("Copied an unrecognized device field");
            copyText = _ => throw new System.Runtime.InteropServices.ExternalException();
            CopyDiagnostics.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!Equals(CopyDiagnostics.Content, "复制失败，请重试") || !Records.IsExpanded)
                throw new InvalidOperationException("Missing inline clipboard error");
        }
        finally { copyText = Clipboard.SetText; }
        StartSession(false);
        Verified(saved, false);
        CheckSteps(4, true);
        if (InstallOptions.Visibility != Visibility.Collapsed || !Equals(Stop.Content, "完成"))
            throw new InvalidOperationException("No firmware but write available");
        // Stop may reach the dispatcher after Directory.Move but before Published.
        StartSession(false);
        firmware = sample;
        using (var stop = active = new CancellationTokenSource())
        {
            if (!RequestStop() || !stop.IsCancellationRequested) throw new InvalidOperationException("Stop missed backup");
            var hold = Published(valid, saved, false);
            CheckSteps(4, true);
            if (hold.IsCompleted || backup != saved || firmware != null || InstallOptions.Visibility != Visibility.Collapsed ||
                ShowBackup.Visibility != Visibility.Visible || Stop.Visibility != Visibility.Visible || !Stop.IsEnabled ||
                !Equals(Stop.Content, "完成") || !RequestStop() || !hold.IsCompletedSuccessfully)
                throw new InvalidOperationException("Stopped installation must keep only the published backup");
        }
        active = null;
        done = null;
        StartSession(false);
        firmware = sample;
        var missingBackup = Published(valid, saved with { Folder = System.IO.Path.Combine(saved.Folder, Guid.NewGuid().ToString("N")) }, false);
        if (!Write.IsEnabled) throw new InvalidOperationException("Missing writable control case");
        ShowBackup.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Expanded.IsChecked = true;
        if (Write.IsEnabled || firmware != null || InstallOptions.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Missing backup did not revoke write access");
        Write.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (attempted || installing || !Notice.Text.Contains("勿刷写") ||
            Notice.Visibility != Visibility.Visible || !Stop.IsEnabled || Stop.Visibility != Visibility.Visible ||
            !RequestStop() || !missingBackup.IsCompletedSuccessfully)
            throw new InvalidOperationException("Layout change bypassed missing backup lock or blocked safe exit");
        done = null;
        StartSession(false);
        firmware = sample with { Pin = new string('a', 64), Info = sample.Info with { Layout = Images.Mark.Dual } };
        imageName = BootPins.FirmwareName;
        var automatic = Published(valid, saved, false);
        LayoutPage();
        if (InstallOptions.Visibility != Visibility.Visible || ShowBackup.Visibility != Visibility.Visible ||
            Stop.Visibility != Visibility.Collapsed || Standard.IsChecked != true ||
            !CheckedFile.Text.Contains(imageName) || !CheckedFile.Text.Contains("SHA-256") || !PartitionInfo.Text.Contains("40"))
            throw new InvalidOperationException("Missing verified installation options");
        Expanded.IsChecked = true;
        if (!InstallHint.Text.Contains("用户数据将丢失")) throw new InvalidOperationException("Missing destructive warning");
        if (PartitionDetails.IsExpanded || PartitionDetails.Visibility != Visibility.Visible || Impact.Text.Contains("MiB"))
            throw new InvalidOperationException("Partition details should start collapsed");
        CheckViewport(Write, "partition");
        PartitionDetails.IsExpanded = true;
        LayoutPage();
        if (PartitionInfo.ActualWidth <= 0 || PartitionInfo.ActualWidth > Session.ActualWidth)
            throw new InvalidOperationException("Partition details clipped");
        CheckSteps(4);
        var selected = firmware;
        string folder = Output.Text;
        Log(new UiText("保留记录", "Keep this entry"));
        SetLanguage(true);
        LayoutPage();
        string summary = FlashSummary(backup!.Device, Selection, selected!, "expanded");
        if (!summary.Contains("user data will be lost") || summary.Contains("unverified") || summary.Contains("MiB"))
            throw new InvalidOperationException("Wrong English flash confirmation");
        if (!ReferenceEquals(firmware, selected) || Output.Text != folder || !CheckedFile.Text.Contains(imageName) ||
            !LogBox.Text.Contains("Keep this entry") || !InstallHint.Text.Contains("user data will be lost") ||
            !PartitionInfo.Text.Contains("stock_hlos") || !PartitionInfo.Text.Contains("545 MiB") || !FirmwareHint.Text.Contains("Expanded upgrades") || !PartitionInfo.Text.Contains("p28 0:HLOS") ||
            Selection != Recovery.Plan.Expanded || !PartitionInfo.Text.Contains("manual") || !Write.IsEnabled || !Equals(Write.Content, "Full Install") ||
            Write.ActualWidth <= 0 || Write.ActualWidth > Viewport.ActualWidth || automatic.IsCompleted)
            throw new InvalidOperationException("Language switch changed installation options");
        SetLanguage(false);
        if (!LogBox.Text.Contains("保留记录") || !Impact.Text.Contains("重建"))
            throw new InvalidOperationException("Could not restore original activity log and warning");
        // Drive the same async UI boundary as InstallNow. No device calls or modal prompts.
        Recovery.Phase[] full = [Recovery.Phase.Check, Recovery.Phase.Prepare, Recovery.Phase.Upload,
            Recovery.Phase.Repartition, Recovery.Phase.Confirm, Recovery.Phase.Commit, Recovery.Phase.AwaitWrite];
        Recovery.Phase[] system = [Recovery.Phase.Check, Recovery.Phase.Prepare,
            Recovery.Phase.UploadAndWrite, Recovery.Phase.AwaitWrite];
        foreach (var route in new[] { full, system })
        foreach (var last in route.Append(Recovery.Phase.Reconcile))
        foreach (bool refused in new[] { false, true })
        {
            if (refused && last is not (Recovery.Phase.Prepare or Recovery.Phase.Upload or Recovery.Phase.Repartition) &&
                !(route == system && last is Recovery.Phase.AwaitWrite or Recovery.Phase.Reconcile)) continue;
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingWrite = RunInstall(() => result.Task);
            foreach (var step in route)
            {
                var phase = step == Recovery.Phase.AwaitWrite ? last : step;
                ReportInstall(phase);
                CheckSteps(4);
                if (RequestStop() || automatic.IsCompleted || InstallOptions.Visibility != Visibility.Collapsed ||
                    ShowBackup.Visibility != Visibility.Collapsed ||
                    attempted != (phase is Recovery.Phase.UploadAndWrite or Recovery.Phase.Repartition or
                        Recovery.Phase.Confirm or Recovery.Phase.Commit or Recovery.Phase.Reconcile or Recovery.Phase.AwaitWrite) ||
                    writeRequestConfirmed != (phase == Recovery.Phase.AwaitWrite))
                    throw new InvalidOperationException("Unsafe install progress");
                if (phase is Recovery.Phase.Upload or Recovery.Phase.UploadAndWrite)
                {
                    ReportInstall(phase, 1048576, 4194304);
                    await System.Windows.Threading.Dispatcher.Yield();
                    if (Activity.IsIndeterminate || Activity.Value != 1048576 || Activity.Maximum != 4194304 ||
                        Status.Text != "正在上传固件" || writeRequestConfirmed || attempted != (route == system))
                        throw new InvalidOperationException("Premature write acknowledgement");
                    ReportInstall(phase, 4194304, 4194304);
                    await System.Windows.Threading.Dispatcher.Yield();
                    Write.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    if (!Activity.IsIndeterminate || !ProgressLabel.Text.Contains("等待设备") || writeRequestConfirmed ||
                        RequestStop() || !installing || attempted != (route == system))
                        throw new InvalidOperationException("Upload completion unlocked installation");
                    ReportInstall(phase, 4194304, 4194304); // delayed UI work must not replace the next phase
                }
                else
                {
                    await System.Windows.Threading.Dispatcher.Yield();
                    if (ProgressLabel.Text != "" || !Activity.IsIndeterminate)
                        throw new InvalidOperationException("Stale upload progress");
                }
                if (phase is Recovery.Phase.AwaitWrite or Recovery.Phase.Reconcile && Status.Text != "正在确认写入结果")
                    throw new InvalidOperationException("Missing write verification");
                if (phase == Recovery.Phase.Commit && !Status.Text.Contains("提交固件"))
                    throw new InvalidOperationException("Missing commit cue");
                if (!refused && phase is Recovery.Phase.Repartition or Recovery.Phase.Reconcile or Recovery.Phase.AwaitWrite)
                {
                    bool boot = phase == Recovery.Phase.Repartition;
                    ReportInstall(boot ? Recovery.Phase.EraseBoot : Recovery.Phase.EraseFirmware, 100, boot ? 1000 : 3000);
                    if (!Status.Text.Contains("擦除") || Activity.IsIndeterminate || Activity.Value != 100)
                        throw new InvalidOperationException("Missing erase progress");
                    ReportInstall(boot ? Recovery.Phase.WriteBoot : Recovery.Phase.WriteFirmware, 512, 2048);
                    if (!Status.Text.Contains("写入") || Activity.Value != 512 || Activity.Maximum != 2048 ||
                        !ProgressLabel.Text.Contains("25%") || !attempted || RequestStop() || completed ||
                        writeRequestConfirmed != (phase == Recovery.Phase.AwaitWrite))
                        throw new InvalidOperationException("Storage progress changed acknowledgement or lock");
                }
                if (phase == last) break;
            }
            bool unknown = !refused && attempted;
            bool bootOnly = last == Recovery.Phase.Confirm;
            result.SetException(refused ? new Recovery.Refused() : new TimeoutException("offline"));
            await pendingWrite;
            CheckSteps(4);
            if (ProgressLabel.Text != "" || Activity.Visibility != Visibility.Collapsed ||
                Summary().Contains("result=BootOnly") != bootOnly ||
                Summary().Contains("result=Unconfirmed") != (unknown && !bootOnly) || attempted != unknown || writeRequestConfirmed != (!refused && last == Recovery.Phase.AwaitWrite) ||
                Cue.Text.Contains("手动恢复网卡原设置") != !unknown ||
                Cue.Text.Contains("退出核对版本") != writeRequestConfirmed ||
                Cue.Text.Contains("未确认最终写入请求") != (unknown && !bootOnly && !writeRequestConfirmed) ||
                !Equals(Stop.Content, unknown ? "退出说明" : "退出助手"))
                throw new InvalidOperationException("Unexpected exit or reboot guidance after failure");
            if (completed || installing || firmware != null || !Stop.IsEnabled || InstallOptions.Visibility != Visibility.Collapsed ||
                Status.Text != (bootOnly ? "引导已写入，固件尚未提交" : unknown ? "写入结果未确认" : refused ? "设备已拒绝，未写入" : "尚未发起写入"))
                throw new InvalidOperationException("Failure presented as success or retry");
            if (!unknown && (!RequestStop() || !automatic.IsCompletedSuccessfully))
                throw new InvalidOperationException("Safe exit did not complete");
            done = null;
            StartSession(false);
            firmware = sample;
            automatic = Published(valid, saved, false);
        }
        await RunInstall(() =>
        {
            ReportInstall(Recovery.Phase.UploadAndWrite);
            ReportInstall(Recovery.Phase.Reconcile);
            ReportInstall(Recovery.Phase.EraseFirmware, 10, 3000);
            return Task.FromException(new Recovery.FirmwareInterrupted(new TimeoutException()));
        });
        if (outcome != Outcome.FirmwareInterrupted || !attempted || writeRequestConfirmed || completed || writeFailed ||
            AdapterLease.RestoreAllowed(attempted, writeRequestConfirmed, completed, writeFailed) ||
            !Cue.Text.Contains("已开始擦写") || !Cue.Text.Contains("自动重启") || !Cue.Text.Contains("手动恢复") ||
            Status.Text != "写入结果未确认" || InstallOptions.Visibility == Visibility.Visible || !Equals(Stop.Content, "退出说明"))
            throw new InvalidOperationException("Lost status after erase is neither success nor an unconfirmed request");
        CheckViewport(Stop, "interrupted-exit");
        done = null;
        StartSession(false);
        firmware = sample;
        automatic = Published(valid, saved, false);
        foreach (bool conflict in new[] { false, true })
        {
            await RunInstall(() =>
            {
                foreach (var phase in conflict ? system : full) ReportInstall(phase);
                if (conflict) ReportInstall(Recovery.Phase.EraseFirmware, 10, 3000);
                return Task.FromException(new Recovery.WriteFailed(conflict: conflict));
            });
            CheckViewport(Stop, "failed-exit");
            if (!attempted || !writeRequestConfirmed || !writeFailed || completed || installing || firmware != null ||
                AdapterLease.RestoreAllowed(attempted, writeRequestConfirmed, completed, writeFailed) ||
                Status.Text != (conflict ? "设备写入状态矛盾" : "设备报告写入失败") ||
                Cue.Text.Contains("自动重启") || !Cue.Text.Contains("保持供电") || Cue.Text.Contains("恢复网卡") ||
                !Equals(Stop.Content, "退出说明") || InstallOptions.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Device failure must not await reboot or allow retry or restore");
            done = null;
            StartSession(false);
            if (writeFailed) throw new InvalidOperationException("Stale write failure");
            firmware = sample;
            automatic = Published(valid, saved, false);
        }
        Notify("stale notice");
        await RunInstall(() =>
        {
            foreach (var phase in full) ReportInstall(phase);
            CheckSteps(4);
            return Task.CompletedTask;
        });
        LayoutPage();
        CheckSteps(5);
        if (!RebootHint.Text.Contains("等待设备自动重启后再点击") || !Summary().Contains("reboot=unobserved") ||
            !Summary().Contains("result=Written") || !completed || installing || firmware != null || !attempted || !writeRequestConfirmed || automatic.IsCompleted ||
            Session.Visibility != Visibility.Collapsed || Notice.Visibility != Visibility.Collapsed ||
            LoginDetails.IsExpanded || !FinishInstall.IsEnabled || FinishInstall.Visibility != Visibility.Visible ||
            !Equals(FinishInstall.Content, "完成"))
            throw new InvalidOperationException("Unsafe completion page");
        if (!FinishInstall.IsMeasureValid || !FinishInstall.IsArrangeValid ||
            FinishInstall.ActualWidth <= 0 || FinishInstall.ActualWidth > Success.ActualWidth ||
            Success.ActualWidth > Viewport.ActualWidth)
            throw new InvalidOperationException("Invalid completion layout");
        CheckViewport(FinishInstall, "completion");
        var finishCaption = captions[FinishInstall];
        Caption(FinishInstall, Restoring);
        FinishInstall.IsEnabled = false;
        CheckViewport(FinishInstall, "restoring");
        FinishInstall.IsEnabled = true;
        Caption(FinishInstall, finishCaption);
        LoginDetails.IsExpanded = true;
        LayoutPage();
        if (LoginDetails.ActualWidth <= 0 || LoginDetails.ActualWidth > Success.ActualWidth ||
            FinishInstall.ActualWidth <= 0 || Success.ActualWidth > Viewport.ActualWidth)
            throw new InvalidOperationException("Invalid expanded login layout");
        LoginDetails.IsExpanded = false;
        SetLanguage(true);
        LayoutPage();
        if (!RebootHint.Text.Contains("reboot automatically, then click Finish") || FinishInstall.ActualWidth <= 0 ||
            FinishInstall.ActualWidth > Success.ActualWidth || !completed || !attempted)
            throw new InvalidOperationException("Missing English reboot boundary");
        SetLanguage(false);
        FinishInstall.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (!automatic.IsCompletedSuccessfully || !closeAfterStop || FinishInstall.IsEnabled)
            throw new InvalidOperationException("Finish did not release the completed session");
        done = null;
        ChooseDestination();
        CheckSteps(2);
        BackupOnly.IsChecked = true;
        CheckSteps(2, true);
        foreach (bool resume in new[] { false, true })
        {
            StartSession(resume);
            CheckSteps(3, true);
            if (attempted || installing || writeRequestConfirmed || firmware != null || Standard.IsChecked != true ||
                InstallOptions.Visibility != Visibility.Collapsed || ShowBackup.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Stale install");
            using var stop = active = new CancellationTokenSource();
            if (resume)
            {
                // Cancellation raced with publication on the worker.
                closeAfterStop = RequestStop();
                if (!closeAfterStop || !stop.IsCancellationRequested || Stop.IsEnabled)
                    throw new InvalidOperationException("Cannot stop backup");
            }
            var hold = Published(valid, saved, true);
            CheckSteps(4, true);
            LayoutPage();
            if (closeAfterStop || hold.IsCompleted || backup != saved || Status.Text != "备份完成" ||
                InstallOptions.Visibility != Visibility.Collapsed || ShowBackup.Visibility != Visibility.Visible ||
                ShowBackup.ActualWidth <= 0 || Stop.Visibility != Visibility.Visible || !Stop.IsEnabled ||
                !Equals(Stop.Content, "完成") || !Cue.Text.Contains("未刷入固件"))
                throw new InvalidOperationException("Unexpected backup completion actions");
            CheckViewport(Stop, "backup-complete");
            if (!RequestStop() || !hold.IsCompletedSuccessfully) throw new InvalidOperationException("Cannot finish backup");
            done = null;
        }
        active = null;

        var lease = new SimulatedLease(valid);
        var exit = new Wizard(CheckSnapshot) { temporary = lease };
        exit.SetLanguage(false);
        exit.ListAdapters([invalid, valid]);
        if (exit.Adapters.IsEnabled || !ReferenceEquals(exit.Adapters.SelectedItem, valid) || !exit.NetworkHint.Text.Contains("退出"))
            throw new InvalidOperationException("Adapter not pinned to temporary lease");
        exit.ListAdapters([valid with { Label = "Multiple" }]);
        if (exit.Confirmed.IsEnabled || exit.ManualAddress.Visibility != Visibility.Visible ||
            !exit.NetworkHint.Text.Contains("IPv4") || !exit.NetworkHint.Text.Contains("退出"))
            throw new InvalidOperationException("Missing address guidance for a temporary adapter");
        exit.ListAdapters([valid with { Label = "Other network" }]);
        if (!exit.CanRecheckIsolation || exit.ManualAddress.Visibility != Visibility.Collapsed || !exit.NetworkHint.Text.Contains("VPN"))
            throw new InvalidOperationException("Isolation failure prompted manual IP changes");
        exit.ListAdapters([invalid, valid]);
        if (exit.CanRecheckIsolation || exit.Adapters.IsEnabled || exit.AutoIp.IsEnabled || exit.Next.IsEnabled ||
            !exit.Confirmed.IsEnabled || exit.temporary != lease || lease.Requests.Count != 0)
            throw new InvalidOperationException("Isolation recovery changed temporary lease or consent");
        exit.ListAdapters([invalid]);
        if (exit.Adapters.SelectedItem != null || exit.Next.IsEnabled || !exit.Notice.Text.Contains("退出"))
            throw new InvalidOperationException("Switched away from missing temporary adapter");
        exit.ListAdapters([valid]);
        exit.PrepareRun();
        exit.BeginSession(false);
        exit.Verified(saved with { Device = new("mainline", false, false) }, false);
        if (!exit.Cue.Text.Contains("恢复自动获取 IP") || exit.InstallOptions.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Blocked write lost DHCP instructions");
        exit.PrepareRun();
        exit.BeginSession(false);
        exit.firmware = sample;
        var finished = exit.Published(valid, saved, false);
        await exit.RunInstall(() => { foreach (var phase in full) exit.ReportInstall(phase); return Task.CompletedTask; });
        foreach (bool en in new[] { false, true })
        {
            exit.SetLanguage(en);
            if (exit.LoginDetails.IsExpanded || !exit.RestoreTip.Text.Contains("DHCP") ||
                !exit.RestoreTip.Text.Contains(en ? "Finish" : "完成"))
                throw new InvalidOperationException("Missing DHCP reminder before Finish");
        }
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        exit.Closed += (_, _) => closed.TrySetResult(true);
        exit.FinishInstall.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (!finished.IsCompletedSuccessfully || !exit.closeAfterStop) throw new InvalidOperationException("Exit not requested");
        exit.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (lease.Requests is not [true] || exit.temporary != null) throw new InvalidOperationException("Finish must restore once");
    }
}
