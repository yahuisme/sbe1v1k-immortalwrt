using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace Assistant;

public partial class Wizard : Window
{
    CancellationTokenSource? active;
    TaskCompletionSource<bool>? done;
    Link? current;
    Recovery.Backup? backup;
    bool closeAfterStop;
    IAdapterLease? temporary;
    bool changingAddress, addressPending;
    bool updatingIp, autoAvailable, waitingForIsolation;
    Link? manualChoice, unverifiedSetup;
    Link? retryAdapter;
    bool retryBackup => retryAdapter != null;
    bool criticalRetry;
    bool InstallBackupRetry => retryBackup && BackupOnly.IsChecked != true;
    static readonly UiText RetryOnly = new("本次仅备份，安装需退出后重新开始。",
        "Backup only. Exit and start over to install.");
    Link? PinnedAdapter => temporary?.Adapter ?? retryAdapter;
    bool resetPrompted;
    bool installing, attempted, writeRequestConfirmed, writeFailed, completed;
    Images.Package? firmware;
    string imageName = "";

    readonly Func<Link, bool, (UiText? Error, bool Pending, UiText? Block)> inspectNetwork;
    NetworkInterface[]? refreshing;

    public Wizard() : this(null) { }

    internal Wizard(Func<Link, bool, (UiText? Error, bool Pending, UiText? Block)>? check)
    {
        inspectNetwork = check ?? Inspect;
        InitializeComponent();
        InitializeLanguage();
        KeepBoot.Checked += (_, _) => UpdateImpact();
        Standard.Checked += (_, _) => UpdateImpact();
        Expanded.Checked += (_, _) => UpdateImpact();
        Qwrt.Checked += (_, _) => UpdateImpact();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        BackupOnly.Checked += ModeChanged;
        BackupOnly.Unchecked += ModeChanged;
        CriticalBackup.Checked += ScopeChanged;
        FullBackup.Checked += ScopeChanged;
        UpdateFolderHint();
        Step(1);
        if (check == null)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkChange;
                Closed += (_, _) => NetworkChange.NetworkAddressChanged -= OnNetworkChange;
            }
            catch (NetworkInformationException) { } // Refresh and window activation remain available.
            Activated += (_, _) => RecheckIsolation();
            Refresh(this, new RoutedEventArgs());
        }
    }

    void Log(UiText text) => Dispatcher.Invoke(() =>
    {
        var line = $"{DateTime.Now:HH:mm:ss}  " + text + "\n";
        history.Add(line);
        LogBox.AppendText(line.Get(english));
        LogBox.ScrollToEnd();
    });

    void Notify(UiText message)
    {
        Caption(Notice, message);
        Notice.Visibility = message.Zh.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Zh.Length == 0) return;
        Log(message);
        Viewport.ScrollToEnd();
    }

    sealed record Stage(int Number, string Label, bool Current, bool Complete, bool InEnglish = false)
    {
        public string Description => InEnglish
            ? $"Step {Number}, {Label}, {(Current ? "current" : Complete ? "complete" : "pending")}"
            : $"第 {Number} 步，{Label}，{(Current ? "当前步骤" : Complete ? "已完成" : "待进行")}";
    }

    void Step(int number, bool backupOnly = false)
    {
        stepNumber = number;
        backupRoute = backupOnly;
        Repository.IsEnabled = Author.IsEnabled = number < 3;
        RenderSteps();
    }

    void RenderSteps()
    {
        string[] labels = backupRoute ? ["连接设备", "备份准备", "备份分区", "备份完成"]
            : ["连接设备", "安装准备", "引导与备份", "刷入固件", "刷机完成"];
        if (english) labels = backupRoute ? ["Connect Device", "Preparation", "Back Up", "Backup Complete"]
            : ["Connect Device", "Preparation", "Boot & Back Up", "Flash Firmware", "Complete"];
        Steps.ItemsSource = labels.Select((label, i) =>
            new Stage(i + 1, label, i + 1 == stepNumber, i + 1 < stepNumber, english)).ToArray();
    }

    void OpenLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (active != null || sender is not System.Windows.Documents.Hyperlink { IsEnabled: true } link ||
            e.Uri != link.NavigateUri) return;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception) { MessageBox.Show(this, T("联网后再打开：", "Open when online: ") + e.Uri.AbsoluteUri, T("未能打开链接", "Cannot Open Link")); }
    }

    Action<string> copyText = Clipboard.SetText;
    int copySequence;

    // A closed vocabulary for sharing. Never parse the activity log or copy device strings.
    enum Outcome { Pending, Running, Stopped, Timeout, Incompatible, Failed, Verified, Blocked, Locked, Refused, BootOnly, Unconfirmed, FirmwareInterrupted, WriteFailed, Written }
    Outcome outcome;
    enum Operation { Network, Folder, Firmware, Boot, RecoveryPage, Backup, VerifyBackup }
    Operation operation;
    Recovery.Phase? installPhase;
    int summarySequence;

    string Summary()
    {
        string stage = installPhase?.ToString() ?? operation.ToString();
        string layout = backup?.Device.Profile switch
        {
            "mainline" => "mainline", "expanded" => "expanded", "large" => "large",
            "factory" => "factory", "qwrt" => "qwrt", _ => "unknown"
        };
        string block = backup?.Device.Block switch
        {
            "gpt" => "gpt", "env_crc" => "env_crc", "env" => "env", "profile" => "profile",
            "" => "none", _ => "unknown"
        };
        string version = System.Text.RegularExpressions.Regex.IsMatch(ToolVersion.Text, @"\A[0-9]{8}-r[1-9][0-9]*\z")
            ? ToolVersion.Text : "unknown";
        string network = Adapters.SelectedItem == null ? "none" : !Confirmed.IsEnabled ? "blocked" :
            addressPending ? "pending" : "checked";
        return $"SBE1V1K {version} | stage={stage} | result={outcome} | preflight={network} | source={layout} | block={block} | reboot=unobserved";
    }

    async void CopySummary(object sender, RoutedEventArgs e)
    {
        int sequence = ++summarySequence;
        await CopyWithFeedback(CopyDiagnostics, Summary());
        if (sequence == summarySequence) Caption(CopyDiagnostics, new UiText("复制诊断摘要", "Copy Diagnostic Summary"));
    }

    async void CopyNetworkValue(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Content: string value }) return;
        int sequence = ++copySequence;
        await CopyWithFeedback(CopyHint, value);
        if (sequence == copySequence) Caption(CopyHint, new UiText("点击数字复制", "Click to copy"));
    }

    async Task CopyWithFeedback(DependencyObject hint, string value)
    {
        try
        {
            copyText(value);
            Caption(hint, new UiText("已复制", "Copied"));
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Caption(hint, new UiText("复制失败，请重试", "Copy failed. Try again"));
        }
        await Task.Delay(2000);
    }

    void CopyRepository(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Repository.NavigateUri.AbsoluteUri); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, T("剪贴板不可用，请稍后重试。", "Clipboard unavailable. Try again later."), T("复制失败", "Copy Failed"));
        }
    }

    void Navigate(FrameworkElement page, bool verifying = false)
    {
        foreach (var panel in new[] { Connection, Destination, Session, Success })
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        Step(page == Connection ? 1 : page == Destination || verifying ? 2 : page == Success ? 5 : 3,
            BackupMode);
        // Never fade time-sensitive Reset instructions or errors.
        if (page != Session && page != Success && IsVisible && SystemParameters.ClientAreaAnimation)
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(140))
                { FillBehavior = FillBehavior.Stop });
        Notify("");
        Viewport.ScrollToTop();
    }

    void FitSetup(object sender, SizeChangedEventArgs e)
    {
        // Base breakpoints on the available pane, including the activity log.
        double height = e.NewSize.Height;
        bool shortPane = height < 440;
        FolderArt.Visibility = ConnectionArt.Visibility = height < 560 ? Visibility.Collapsed : Visibility.Visible;
        CompletionArt.Visibility = shortPane ? Visibility.Collapsed : Visibility.Visible;
        ConnectTitle.Margin = CompleteTitle.Margin = new Thickness(0, shortPane ? 0 : 16, 0, shortPane ? 4 : 6);
        AdapterRow.Margin = new Thickness(0, shortPane ? 8 : 16, 0, 0);
        AutoIp.Margin = Confirmed.Margin = new Thickness(2, shortPane ? 8 : 16, 0, 0);
        Next.Margin = FinishInstall.Margin = new Thickness(0, shortPane ? 8 : 24, 0, 0);
    }

    void OnNetworkChange(object? sender, EventArgs e) => Dispatcher.InvokeAsync(RecheckIsolation);

    bool CanRecheckIsolation => waitingForIsolation && Connection.Visibility == Visibility.Visible &&
        !changingAddress && active == null;

    void RecheckIsolation()
    {
        if (!CanRecheckIsolation || !IsLoaded || !Connection.IsVisible) return;
        Refresh(this, new RoutedEventArgs());
    }

    void Refresh(object sender, RoutedEventArgs e)
    {
        Notify("");
        try
        {
            refreshing = NetworkInterface.GetAllNetworkInterfaces();
            ListAdapters(Link.List(refreshing).ToArray());
            if (PinnedAdapter == null && Adapters.Items.Count == 0) Notify(new UiText("未找到有线网卡，请接入后刷新", "Connect an Ethernet adapter, then click Refresh."));
        }
        catch (Exception ex)
        {
            Adapters.ItemsSource = null;
            Confirmed.IsChecked = false;
            Notify(UiText.Error(ex));
        }
        finally { refreshing = null; }
    }

    void ListAdapters(Link[] links)
    {
        var previous = PinnedAdapter ?? Adapters.SelectedItem as Link;
        Adapters.IsEnabled = PinnedAdapter == null;
        Confirmed.IsChecked = false;
        Adapters.SelectedIndex = -1;
        Adapters.ItemsSource = links;
        if (previous != null)
        {
            Adapters.SelectedItem = links.SingleOrDefault(previous.SameAdapter);
            if (Adapters.SelectedItem == null && PinnedAdapter != null)
                Notify(new UiText("原网卡已断开。重新连接后刷新，或退出助手检查网卡设置。",
                    "Reconnect the original adapter and refresh, or exit and check adapter settings."));
            else if (Adapters.SelectedItem == null && links.Length != 0) Notify(new UiText("原网卡已变化，请重新选择。", "The adapter has changed. Select it again."));
            return;
        }
        if (links.Length == 1) { Adapters.SelectedIndex = 0; return; }
        var eligible = links.Where(link => inspectNetwork(link, !retryBackup) is (null, false, _)).Take(2).ToArray();
        if (eligible.Length == 1) Adapters.SelectedItem = eligible[0];
    }

    void AdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        Confirmed.IsChecked = false;
        Notify("");
        if (Adapters.SelectedItem is Link link) CheckNetwork(link, selectDefault: true);
        else
        {
            waitingForIsolation = false;
            SetAuto(false, false);
            Caption(ConfirmLabel, DirectConnection);
            ManualAddress.Visibility = NetworkHint.Visibility = Visibility.Collapsed;
            Confirmed.IsEnabled = false;
        }
    }

    (UiText? Error, bool Pending, UiText? Block) Inspect(Link link, bool allowDown)
    {
        try
        {
            var (pending, dhcp, addresses) = link.Check(allowDown, refreshing);
            var block = pending && temporary == null ? AdapterLease.AutoBlock(link, dhcp, addresses) : null;
            return (null, pending, block);
        }
        catch (Exception ex) { return (UiText.Error(ex), false, null); }
    }

    void SetAuto(bool enabled, bool selected)
    {
        updatingIp = true;
        try
        {
            autoAvailable = enabled;
            AutoIp.IsEnabled = enabled;
            AutoIp.IsChecked = selected;
        }
        finally { updatingIp = false; }
    }

    bool CheckNetwork(Link link, bool selectDefault = false)
    {
        var (error, pending, block) = inspectNetwork(link, !retryBackup);
        if (PinnedAdapter is { } pinned && !pinned.SameAdapter(link))
            error = new UiText("原网卡已变化，请退出助手检查网卡设置。", "Adapter changed. Exit and check adapter settings.");
        bool candidate = error == null && temporary == null && !retryBackup && pending;
        var reason = candidate ? block : null;
        bool enabled = candidate && reason == null;
        bool previous = Automatic;
        bool useAuto = enabled && (selectDefault ? manualChoice?.SameAdapter(link) != true : previous);
        // A live address only needed LAN1 consent. Offline manual setup also needs IP consent.
        bool changed = !selectDefault && (previous != useAuto ||
            temporary == null && !useAuto && pending && !addressPending);
        if (changed) Confirmed.IsChecked = false;
        SetAuto(enabled, useAuto || temporary != null);
        NetworkResult(error, pending, reason);
        // Never continue under different consent after an adapter state change.
        return error == null && !changed;
    }

    static readonly UiText DirectConnection = new("已确认所选网卡直连 LAN1", "Connected directly to LAN1");

    static readonly UiText PowerOnCheck = new("按提示通电后，助手会核对 IP。", "Power on when prompted for the IP check.");
    static readonly UiText IpVerified = new("IP 和子网掩码已核对。", "IP and subnet mask verified.");

    void NetworkResult(UiText? error, bool pending = false, UiText? reason = null)
    {
        addressPending = pending;
        if (error != null) Confirmed.IsChecked = false;
        Confirmed.IsEnabled = error == null;
        waitingForIsolation = error == Link.OtherNetwork;
        bool auto = Automatic || temporary != null;
        bool addressError = error?.ShowAddress == true;
        bool showAddress = addressError || (!auto && !waitingForIsolation && (error != null || pending));
        ManualAddress.Visibility = showAddress ? Visibility.Visible : Visibility.Collapsed;
        if (temporary != null && addressError)
            error = error! + new UiText("请先退出助手再手动调整。", " Exit the assistant before changing settings.");
        Caption(NetworkHint, error ?? reason ?? (pending ? PowerOnCheck : IpVerified));
        NetworkHint.Foreground = error != null ? Brushes.Firebrick : pending ? Brushes.DarkSlateGray : Brushes.DarkGreen;
        NetworkHint.Visibility = Visibility.Visible;
        bool recheck = Adapters.SelectedItem is Link selected && unverifiedSetup?.SameAdapter(selected) == true;
        Caption(ConfirmLabel, auto || error != null || !pending ? DirectConnection
            : recheck
                ? new UiText("已核对 IP 并直连 LAN1", "IP checked · Direct LAN1 connection")
                : new UiText("已手动设置 IP 并直连 LAN1", "Manual IP set · Direct LAN1 connection"));
        if (recheck && pending && error == null && !auto)
            Caption(NetworkHint, new UiText("请核对 IP 和掩码，退出后手动恢复原设置",
                "Check the IP and mask below. Restore your original settings after exit."));
        if (temporary != null && error == null)
            Caption(NetworkHint, (pending ? PowerOnCheck : IpVerified) + new UiText("更换网卡前请先退出助手。", " Exit before switching adapters."));
        UpdateAutomaticHint();
    }

    void UpdateAutomaticHint()
    {
        if (!Automatic || !Confirmed.IsEnabled || changingAddress) return;
        Caption(NetworkHint, Connected
            ? new UiText("点击「继续」，授权助手临时设置 IP", "Click Continue to allow temporary IP setup.")
            : new UiText("网线已直连 LAN1？请勾选下方确认框", "Connected directly to LAN1? Tick the box below."));
    }

    bool Automatic => autoAvailable && AutoIp.IsChecked == true;

    void IpChoice(object sender, RoutedEventArgs e)
    {
        if (updatingIp) return;
        Confirmed.IsChecked = false;
        if (Adapters.SelectedItem is not Link link) return;
        if (AutoIp.IsChecked != true && unverifiedSetup?.SameAdapter(link) == true) unverifiedSetup = null;
        manualChoice = AutoIp.IsChecked == true ? null : link;
        CheckNetwork(link);
    }

    bool Connected => Adapters.SelectedItem is Link && Confirmed.IsEnabled && Confirmed.IsChecked == true;

    void UpdateNext(object sender, RoutedEventArgs e)
    {
        Next.IsEnabled = Connected;
        UpdateAutomaticHint();
        if (Next.IsEnabled && Connection.Visibility == Visibility.Visible && Viewport.ScrollableHeight > 0)
        {
            double bottom = Next.TranslatePoint(new Point(0, Next.ActualHeight), Viewport).Y;
            if (bottom > Viewport.ViewportHeight)
                Viewport.ScrollToVerticalOffset(Viewport.VerticalOffset + bottom - Viewport.ViewportHeight + 8);
        }
    }

    void SetupUnverified(Link link)
    {
        // Recheck the same adapter without repeating the elevated command or claiming ownership.
        unverifiedSetup = manualChoice = link;
        Confirmed.IsChecked = false;
        Notify("");
        CheckNetwork(link, selectDefault: true);
    }

    async void ContinueSetup(object sender, RoutedEventArgs e)
    {
        if (Connection.Visibility != Visibility.Visible || changingAddress || active != null ||
            !Connected || Adapters.SelectedItem is not Link link || !CheckNetwork(link)) return;
        if (Automatic && temporary == null)
        {
            changingAddress = true;
            Connection.IsEnabled = false;
            try
            {
                Caption(NetworkHint, new UiText("正在设置 IP…", "Setting IP…"));
                temporary = await AdapterLease.Open(link);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                SetAuto(true, false);
                manualChoice = link;
                Confirmed.IsChecked = false;
                if (CheckNetwork(link) && autoAvailable)
                    Caption(NetworkHint, new UiText("授权已取消，可重新勾选「自动设置 IP」", "Authorization canceled. Select “Set IP automatically” to retry."));
                return;
            }
            catch (Exception)
            {
                SetupUnverified(link);
                return;
            }
            finally { changingAddress = false; Connection.IsEnabled = true; }
            unverifiedSetup = null;
            Adapters.IsEnabled = false;
            SetAuto(false, true);
        }
        Log(addressPending ? PowerOnCheck : IpVerified);
        ChooseDestination();
    }

    void ChooseDestination()
    {
        UpdatePreparation();
        Navigate(Destination);
        Pick.Focus();
    }

    void GoBack(object sender, RoutedEventArgs e)
    {
        if (active != null || Destination.Visibility != Visibility.Visible) return;
        Confirmed.IsChecked = false;
        Navigate(Connection);
        if (Adapters.SelectedItem is Link selected) CheckNetwork(selected);
        if (PinnedAdapter == null) Adapters.Focus();
        else RefreshButton.Focus();
    }

    bool BackupMode => retryBackup || BackupOnly.IsChecked == true;

    void SetRetry(Link? adapter)
    {
        retryAdapter = adapter;
        Adapters.IsEnabled = PinnedAdapter == null;
        bool retry = retryBackup;
        if (!retry) criticalRetry = false;
        FullBackup.IsEnabled = !criticalRetry;
        BackupOnly.Visibility = Start.Visibility = retry ? Visibility.Collapsed : Visibility.Visible;
        Resume.Style = (Style)FindResource(retry ? "Primary" : "Plain");
        Caption(Resume, retry ? new UiText("重新备份", "Retry Backup") : new UiText("仅备份（已在恢复页）", "Back Up Only (Already in Recovery)"));
    }

    void ModeChanged(object sender, RoutedEventArgs e) => UpdatePreparation();

    void UpdatePreparation()
    {
        ChooseImage.Visibility = !BackupMode && Images.AdjacentFirmware(AppContext.BaseDirectory) != null
            ? Visibility.Visible : Visibility.Collapsed;
        Caption(PrepTitle, BackupMode ? new UiText("备份准备", "Backup Preparation") : new UiText("安装准备", "Preparation"));
        Resume.Visibility = BackupMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateResume();
        Caption(BootHint, criticalRetry ? new UiText("保持供电和连接。仅可备份关键分区，勿刷写。", "Stay connected. Back up critical partitions only. Do not flash.")
            : retryBackup ? new UiText("保持供电和连接。", "Keep power and Ethernet connected.") + (InstallBackupRetry ? "\n" + RetryOnly : "")
            : BackupMode && addressPending ? new UiText("LAN1 未连接，已在恢复页请返回检查连接\n否则选「引导并备份」",
                "LAN1 offline. In recovery, go back and check the cable.\nOtherwise, select Boot & Back Up.")
            : BackupMode ? new UiText("已在恢复页：保持供电，选「仅备份（已在恢复页）」\n否则选「引导并备份」", "In recovery, keep power on and select Back Up Only (Already in Recovery).\nOtherwise, select Boot & Back Up.")
            : new UiText("请等助手提示后再给路由器通电", "Leave the router off until prompted."));
        if (Destination.Visibility == Visibility.Visible) Step(2, BackupMode);
    }

    void UpdateFolderHint() => Caption(FolderHint, FullBackup.IsChecked == true
        ? new UiText("含系统和用户数据 · NTFS 或 exFAT · 至少 9 GiB", "Includes system and user data · NTFS or exFAT · 9 GiB minimum")
        : new UiText("不含完整系统和用户数据 · 至少 256 MiB", "Excludes the full system and user data · 256 MiB minimum"));

    void ScopeChanged(object sender, RoutedEventArgs e)
    {
        UpdateFolderHint();
        if (Output.Text.Length != 0) SelectFolder(Output.Text);
    }

    void PickBackup(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = T("选择本机备份目录", "Choose a local backup folder") };
        if (picker.ShowDialog(this) == true) SelectFolder(picker.FolderName);
    }

    void SelectFolder(string folder)
    {
        try
        {
            Recovery.CheckFolder(folder, FullBackup.IsChecked == true);
            SetFolder(folder);
            Notify("");
        }
        catch (Exception ex)
        {
            Notify(RejectFolder(ex));
        }
    }

    UiText RejectFolder(Exception ex)
    {
        SetFolder("");
        return FolderError(ex);
    }

    static UiText FolderError(Exception ex) =>
        new UiText("目录不可用，请重新选择：", "Folder unavailable. Choose another: ") + UiText.Error(ex);

    void SetFolder(string folder)
    {
        Output.Text = folder;
        bool selected = folder.Length != 0;
        EmptyPath.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        Start.IsEnabled = ChooseImage.IsEnabled = selected;
        UpdateResume();
    }

    bool CanResume => !addressPending && (!criticalRetry || CriticalBackup.IsChecked == true);
    void UpdateResume() => Resume.IsEnabled = BackupMode && CanResume && Output.Text.Length != 0;

    const string Power = "M48,24 V48 M35,31 A22,22 0 1 0 61,31";
    const string Release = "M48,56 V23 M34,37 L48,23 62,37 M32,65 H64";
    const string BackupIcon = "M48,24 V55 M35,42 L48,55 61,42 M26,57 V69 H70 V57";
    const string Press = "M48,26 V70 M31,53 L48,70 65,53";
    const string Check = "M26,48 L42,64 71,33";

    void Present(string icon, UiText title, UiText hint)
    {
        progressGeneration++;
        Viewport.ScrollToTop();
        Symbol.RenderTransform = Transform.Identity;
        Symbol.Stroke = (Brush)FindResource("Accent");
        Halo.Fill = Brushes.AliceBlue;
        Symbol.Data = Geometry.Parse(icon);
        Caption(Status, title);
        Caption(Cue, hint);
    }

    void Gesture(bool hold)
    {
        Symbol.Stroke = hold ? Brushes.DarkOrange : Brushes.SeaGreen;
        Halo.Fill = hold ? Brushes.OldLace : Brushes.Honeydew;
        // One continuous press: stay down through both transfers, lift only on page detection.
        var motion = new TranslateTransform(0, hold ? 6 : -6);
        Symbol.RenderTransform = motion;
        if (!SystemParameters.ClientAreaAnimation || !IsVisible) return;
        motion.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(hold ? -6 : 6, motion.Y, TimeSpan.FromMilliseconds(hold ? 240 : 320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    void Prompt(Tftp.Cue step) => Dispatcher.Invoke(() =>
    {
        if (active?.IsCancellationRequested == true) return;
        if (!resetPrompted)
        {
            resetPrompted = true;
            Present("M48,23 V56 M34,42 L48,56 62,42 M32,65 H64", new UiText("按住 Reset，接通电源", "Hold Reset and power on"), new UiText("助手显示绿色松手提示后再松开按键", "Keep holding until the Assistant shows the green release prompt."));
            Gesture(true);
        }
        if (step != Tftp.Cue.Ready) Caption(Status, new UiText("保持按住 Reset", "Keep holding Reset"));
        // BootAsync rechecks the live adapter before the first transfer.
        if (step == Tftp.Cue.FirstImage) addressPending = false;
        Caption(ProgressLabel, step switch
        {
            Tftp.Cue.Ready => new UiText("等待设备…", "Waiting for device…"),
            Tftp.Cue.FirstImage => new UiText("IP 已核对 · 传送引导文件 1 / 2", "IP verified · Sending boot file 1 / 2"),
            _ => new UiText("传送引导文件 · 2 / 2", "Sending boot file · 2 / 2")
        });
    });

    void WaitingForPage(bool linked) => Dispatcher.Invoke(() =>
    {
        operation = Operation.RecoveryPage;
        Caption(ProgressLabel, linked ? new UiText("正在识别恢复页…", "Checking recovery page…") : new UiText("等待 LAN1 链路接通…", "Waiting for LAN1…"));
    });

    void PageReady(bool resume) => Dispatcher.Invoke(() =>
    {
        Caption(ProgressLabel, "");
        addressPending = false;
        operation = Operation.Backup;
        Present(resume ? BackupIcon : Release, resume ? new UiText("正在备份", "Backing up") : new UiText("松开 Reset", "Release Reset"), new UiText("保持供电和连接。", "Keep power and Ethernet connected."));
        if (!resume)
        {
            Gesture(false);
            // Visual cue is unconditional. Use only the user's Windows notification setting.
            if (IsVisible) try { System.Media.SystemSounds.Asterisk.Play(); } catch (Exception) { }
        }
    });

    // Only transfer samples are asynchronous. Discard queued work when the
    // operation advances, fails or is cancelled, even across a quick retry.
    volatile int progressGeneration;

    void BackupProgress(long bytes, long total) => TransferProgress(bytes, total, upload: false);

    void TransferProgress(long bytes, long total, bool upload)
    {
        int generation = progressGeneration;
        Dispatcher.InvokeAsync(() =>
        {
            if (generation != progressGeneration) return;
            if (!upload && bytes == total) operation = Operation.VerifyBackup;
            Activity.IsIndeterminate = bytes == total;
            Activity.Maximum = total;
            Activity.Value = bytes;
            if (bytes == total)
                Caption(ProgressLabel, upload ? new UiText("上传完成，等待设备确认…", "Upload complete. Waiting for device confirmation…")
                    : new UiText("正在核验备份 · SHA-256…", "Verifying backup · SHA-256…"));
            else
            {
                string amount = $"{bytes / 1048576d:0.#} / {total / 1048576d:0.#} MiB";
                Caption(ProgressLabel, (upload ? new UiText("已发送 ", "Sent ") : new UiText("已接收 ", "Received ")) + amount);
            }
        });
    }

    void PrepareRun()
    {
        resetPrompted = false;
        operation = Operation.Folder;
        outcome = Outcome.Running;
        installPhase = null;
        attempted = installing = writeRequestConfirmed = writeFailed = completed = false;
        firmware = null;
        Standard.IsChecked = true;
        InstallOptions.Visibility = ShowBackup.Visibility = Visibility.Collapsed;
        backup = null;
        Records.IsExpanded = false;
        Notify("");
        Destination.IsEnabled = false;
    }

    void WaitForFirmware()
    {
        Activity.IsIndeterminate = false;
        if (Destination.Visibility != Visibility.Visible) Navigate(Destination);
    }

    void ShowActivity()
    {
        Stop.Visibility = Visibility.Visible;
        Caption(Stop, new UiText("停止", "Stop"));
        Stop.IsEnabled = true;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        Caption(ProgressLabel, "");
    }

    void VerifyFirmware()
    {
        Navigate(Session, verifying: true);
        ShowActivity();
        Present(Power, new UiText("正在校验固件", "Verifying firmware"), new UiText("路由器暂勿通电", "Keep the router off for now."));
    }

    void BeginSession(bool resume)
    {
        Navigate(Session);
        ShowActivity();
        if (resume) Present(BackupIcon, new UiText("正在准备备份", "Preparing backup"), new UiText("保持网线连接", "Keep Ethernet connected."));
        else Present(Power, new UiText("正在准备引导", "Preparing to boot"), new UiText("路由器暂勿通电", "Keep the router off for now."));
    }

    void Verified(Recovery.Backup saved, bool backupOnly)
    {
        resetPrompted = false;
        backup = saved;
        operation = Operation.Backup;
        bool blocked = saved.Device.Block != "" || !backupOnly && (!saved.Device.Paired || firmware == null);
        bool incompatible = !backupOnly && !blocked && !ChoosePlan(saved, firmware!.Info);
        outcome = blocked ? Outcome.Blocked : incompatible ? Outcome.Incompatible : Outcome.Verified;
        backupOnly |= blocked || incompatible;
        Step(4, backupOnly);
        UiText layout = ProfileName(saved.Device.Profile);
        UiText hint = blocked ? (saved.Device.Block switch
            {
                "gpt" => new UiText("分区表未通过写入校验。", "Partition table failed preflight checks. "),
                "env_crc" => new UiText("启动环境 CRC 校验失败。", "Boot environment CRC check failed. "),
                "env" => new UiText("无法读取或更新启动环境。", "Cannot read or update the boot environment. "),
                "profile" => new UiText("启动设置与分区布局不符。", "Boot settings do not match the partition layout. "),
                _ => saved.Device.Paired ? new UiText("缺少已校验的固件。", "No verified firmware. ") : new UiText("恢复环境与助手不匹配。", "Recovery environment does not match the assistant. ")
            }) + new UiText("仅可备份，请勿刷写。", "Backup only. Do not flash.")
            : incompatible ? new UiText("固件与可用布局不符。请保留备份，退出后另选固件。", "No compatible layout. Keep the backup. Exit before choosing other firmware.")
            : backupOnly ? new UiText("未刷入固件。", "No firmware written.")
            : new UiText("当前布局：", "Current layout: ") + layout + " · " + (saved.Device.Ready ? new UiText("已识别 Web U-Boot", "Web U-Boot detected") : new UiText("需安装 Web U-Boot", "Web U-Boot required"));
        if (!blocked && criticalRetry) hint = new UiText("仅备份了关键分区，请勿刷写。", "Critical partitions backed up. Do not flash.");
        else if (!blocked && InstallBackupRetry) hint = RetryOnly;
        if (backupOnly || temporary == null) hint += ExitNetworkHint();
        if (blocked) Log(layout + new UiText("：", ": ") + hint);
        Present(Check, backupOnly ? new UiText("备份完成", "Backup Complete") : new UiText("备份已完成", "Backup Complete"), hint);
        Activity.IsIndeterminate = false;
        Activity.Visibility = Visibility.Collapsed;
        Caption(ProgressLabel, "");
        ShowBackup.Visibility = Visibility.Visible;
        InstallOptions.Visibility = backupOnly ? Visibility.Collapsed : Visibility.Visible;
        if (!backupOnly) Caption(CheckedFile, Verification(firmware!) + "\n" + imageName);
        Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;
        if (backupOnly) Caption(Stop, new UiText("完成", "Finish"));
    }

    // Directory.Move has committed. A stop/close racing the worker cannot undo that result.
    Task Published(Link link, Recovery.Backup saved, bool backupOnly)
    {
        // Stop still cancels the installation even if the backup is already safe.
        if (active?.IsCancellationRequested == true)
        {
            firmware = null;
            backupOnly = true;
        }
        closeAfterStop = false;
        Stop.IsEnabled = true;
        current = link;
        done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Verified(saved, backupOnly);
        int count = saved.Manifest.Count(row => row.FileName.EndsWith(".img"));
        Log(new UiText($"已核对 {count} 个分区的长度和 SHA-256。", $"Verified size and SHA-256 for {count} partitions."));
        return done.Task;
    }

    // A backup error can replace the green cue before Windows paints it.
    UiText StopMessage(UiText message) => resetPrompted && message.Zh.Length != 0
        ? new UiText("若仍按住 Reset，请松手。", "Release Reset if still holding it. ") + message : message;

    UiText ExitNetworkHint() => temporary != null
        ? new UiText("\n退出时将恢复自动获取 IP。", "\nExiting restores DHCP.")
        : new UiText("\n退出后请手动恢复网卡原设置。", "\nRestore adapter settings after exit.");

    void ReturnToSetup(Link link, UiText message, bool retry, bool identified)
    {
        if (outcome == Outcome.Incompatible)
        {
            Confirmed.IsChecked = false;
            Confirmed.IsEnabled = false;
            Log(message);
            Present("M48,25 V54 M48,68 V70", new UiText("已停止", "Stopped"), message + ExitNetworkHint());
            Symbol.Stroke = Brushes.Firebrick;
            Halo.Fill = Brushes.MistyRose;
            Activity.Visibility = Visibility.Collapsed;
            Caption(ProgressLabel, "");
            Caption(Stop, new UiText("退出助手", "Exit Assistant"));
            Stop.IsEnabled = true;
            return;
        }
        Destination.IsEnabled = true;
        var atPage = identified ? link : null;
        SetRetry(atPage);
        bool valid = Adapters.SelectedItem is Link selected && CheckNetwork(selected) && selected.SameAdapter(link);
        if (retry && valid && Connected)
        {
            ChooseDestination();
            if (retryBackup && Resume.IsEnabled) message += new UiText(" 仅在恢复页且未写入时重新备份。", " Retry only in recovery, before any write.");
        }
        else
        {
            Confirmed.IsChecked = false;
            Navigate(Connection);
        }
        if (message.Zh.Length != 0) Notify(message);
    }

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        bool backupOnly = BackupMode;
        if (active != null || Destination.Visibility != Visibility.Visible ||
            (resume ? !backupOnly : retryBackup)) return;
        if (resume && !CanResume) return;
        if (Adapters.SelectedItem is not Link link || !Connected || Output.Text.Length == 0)
        {
            Notify(new UiText("请检查接线、网卡和备份目录", "Check the cable, adapter and backup folder."));
            return;
        }
        string target = Output.Text;
        bool full = FullBackup.IsChecked == true;
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        PrepareRun();
        UiText message = "";
        // Only a recognized recovery page (including a previous attempt) locks out boot.
        bool checkingFolder = true, atPage = retryBackup, retry = false;
        try
        {
            await Task.Run(() => Recovery.CheckFolder(target, full), token);
            checkingFolder = false;
            token.ThrowIfCancellationRequested();
            if (!backupOnly)
            {
                operation = Operation.Firmware;
                string? path = sender == ChooseImage ? null : Images.AdjacentFirmware(AppContext.BaseDirectory);
                while (true)
                {
                    bool automatic = path != null;
                    if (!automatic)
                    {
                        WaitForFirmware();
                        var picker = new OpenFileDialog { Filter = T("所有文件|*.*", "All files|*.*"), AddExtension = false,
                            Title = T("选择 SBE1V1K *-squashfs-sysupgrade.bin（校验后自动引导并备份）",
                                "Choose SBE1V1K *-squashfs-sysupgrade.bin (boot and backup start after verification)") };
                        if (picker.ShowDialog(this) != true) { retry = true; return; }
                        path = picker.FileName;
                    }
                    imageName = Path.GetFileName(path!);
                    VerifyFirmware();
                    try
                    {
                        firmware = await Task.Run(() =>
                            Images.Firmware(path!, automatic ? AppContext.BaseDirectory : null, token), token);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        token.ThrowIfCancellationRequested();
                        if (automatic)
                        {
                            outcome = Outcome.Failed;
                            message = UiText.Error(ex) + new UiText(" 请重新下载同一版本的助手和固件。",
                                " Download the assistant and firmware again from the same release.");
                            retry = true;
                            return;
                        }
                        Log(UiText.Error(ex));
                        WaitForFirmware();
                        if (MessageBox.Show(this, UiText.Error(ex).Get(english) + T("\n请选择可信的 sysupgrade 固件。要重新选择吗？", "\nUse a trusted sysupgrade image. Choose another file?"), T("固件校验失败", "Firmware Verification Failed"),
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                        { outcome = Outcome.Failed; retry = true; return; }
                        path = null;
                    }
                }
                token.ThrowIfCancellationRequested();
                Log(Verification(firmware) + " · " + imageName);
            }
            BeginSession(resume);
            operation = resume ? Operation.RecoveryPage : Operation.Boot;
            var saved = await Task.Run(async () =>
            {
                if (!resume)
                {
                    var (first, second) = Images.Load(AppContext.BaseDirectory);
                    token.ThrowIfCancellationRequested();
                    Log(new UiText("引导文件已核验。正在检查网卡…", "Boot files verified. Checking adapter…"));
                    link.Check(allowDown: true);
                    await Tftp.BootAsync(link, first, second, Log, Prompt, token);
                    Log(new UiText("引导服务已停止，等待 LAN1 重新连接…", "DHCP / TFTP stopped. Waiting for the LAN1 recovery link…"));
                    WaitingForPage(false);
                    await link.WaitReady(token);
                }
                else link.Check();
                WaitingForPage(true);
                return await Recovery.Save(link, target, Log, () =>
                {
                    atPage = true;
                    PageReady(resume);
                }, BackupProgress, token, full);
            }, token);
            await Published(link, saved, backupOnly);
        }
        catch (Recovery.CriticalOnly ex) when (atPage && full)
        {
            outcome = Outcome.Blocked;
            criticalRetry = true;
            retry = true;
            message = ex.Text;
        }
        catch (Recovery.Incompatible ex)
        {
            outcome = Outcome.Incompatible;
            atPage = false;
            if (ex.InnerException != null) Log(UiText.Error(ex.InnerException));
            message = UiText.Error(ex) + new UiText(" 请勿刷写或重试。", " Do not flash or retry.");
        }
        catch (OperationCanceledException)
        {
            outcome = cts.IsCancellationRequested ? Outcome.Stopped : Outcome.Timeout;
            retry = atPage || operation == Operation.Firmware;
            message = cts.IsCancellationRequested
                ? atPage ? new UiText("备份已停止。保持供电和连接。", "Backup stopped. Keep power and Ethernet connected.") : new UiText("已停止。", "Stopped.")
                : atPage ? new UiText("恢复或备份超时。保持供电，检查 LAN1 和备份盘。", "Recovery or backup timed out. Keep power connected. Check LAN1 and the backup drive.")
                : new UiText("超时，请检查 LAN1、设备和防火墙入站规则。", "Timed out. Check LAN1, the device and inbound firewall rules.");
        }
        catch (Recovery.FolderUnavailable ex)
        {
            outcome = Outcome.Failed;
            operation = Operation.Folder;
            message = RejectFolder(ex);
            retry = true;
        }
        catch (Exception ex)
        {
            outcome = Outcome.Failed;
            if (checkingFolder) SetFolder("");
            retry = checkingFolder || (atPage && ex is IOException or InvalidDataException
                or UnauthorizedAccessException or System.Net.Http.HttpRequestException);
            if (ex is System.Net.Http.HttpRequestException or System.Net.Http.HttpIOException)
            {
                Log(UiText.Error(ex));
                message = new UiText("恢复页通信中断。保持供电，检查 LAN1 和网卡设置。",
                    "Lost contact with recovery. Keep power connected. Check LAN1 and the adapter settings.");
            }
            else message = checkingFolder ? FolderError(ex) : new UiText("未完成：", "Incomplete: ") + UiText.Error(ex);
        }
        finally
        {
            progressGeneration++;
            if (outcome == Outcome.Running) outcome = Outcome.Stopped;
            firmware = null;
            active = null;
            current = null;
            backup = null;
            done = null;
            Stop.IsEnabled = false;
            Activity.IsIndeterminate = false;
            message = StopMessage(message);
            if (closeAfterStop)
            {
                if (message.Zh.Length != 0) MessageBox.Show(this, message.Get(english) + (temporary != null ? "" : T("\n确认未写入再恢复原网络设置。状态不明请保持连接，勿改网。", "\nRestore network settings only if nothing was written. If unsure, stay connected and leave settings unchanged.")), T("结束助手", "Exit Assistant"));
                Close();
            }
            else ReturnToSetup(link, message, retry, atPage);
        }
    }

    void OpenBackup(object sender, RoutedEventArgs e)
    {
        if (installing || attempted || done == null || done.Task.IsCompleted || backup == null) return;
        try
        {
            if (!Directory.Exists(backup.Folder))
            {
                // Revoke this installation, even if the path reappears or the layout changes.
                firmware = null;
                outcome = Outcome.Blocked;
                Write.IsEnabled = false;
                InstallOptions.Visibility = Visibility.Collapsed;
                Stop.Visibility = Visibility.Visible;
                Stop.IsEnabled = true;
                Caption(Stop, new UiText("退出助手", "Exit Assistant"));
                Caption(Status, new UiText("找不到备份文件夹", "Backup folder missing"));
                Caption(Cue, ExitNetworkHint());
                Notify(new UiText("请核对备份，勿刷写。", "Verify your backup. Do not flash."));
                return;
            }
            Process.Start(new ProcessStartInfo(backup.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify(UiText.Error(ex)); }
    }

    bool RequestStop()
    {
        if (installing) return false;
        if (attempted && !ConfirmReboot()) return false;
        Stop.IsEnabled = false;
        if (done != null) done.TrySetResult(true);
        else
        {
            Caption(Stop, new UiText("正在停止…", "Stopping…"));
            active?.Cancel();
        }
        return true;
    }
    void Finish(object sender, RoutedEventArgs e)
    {
        // Finish on the success page acknowledges the reboot. Closing via X still asks.
        if (sender == FinishInstall && completed && writeRequestConfirmed && !writeFailed &&
            !installing && !changingAddress && done != null)
        {
            FinishInstall.IsEnabled = false;
            closeAfterStop = true;
            done.TrySetResult(true);
        }
        else if (done != null || (active == null && outcome == Outcome.Incompatible)) Close();
        else RequestStop();
    }
    static readonly UiText Restoring = new("正在恢复自动获取 IP…", "Restoring DHCP…");

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (installing || changingAddress) { e.Cancel = true; return; }
        if (active != null)
        {
            e.Cancel = true;
            if (!closeAfterStop) closeAfterStop = RequestStop();
            return;
        }
        if (temporary is not { } lease) return;
        e.Cancel = true;
        changingAddress = true;
        IsEnabled = false;
        bool restore = AdapterLease.RestoreAllowed(attempted, writeRequestConfirmed, completed, writeFailed);
        await Task.Yield(); // Leave the first Closing event before closing again.
        if (restore)
        {
            if (Success.Visibility == Visibility.Visible) Caption(FinishInstall, Restoring);
            else if (Session.Visibility == Visibility.Visible && Stop.Visibility == Visibility.Visible) Caption(Stop, Restoring);
            else
            {
                Caption(Notice, Restoring);
                Notice.Foreground = Brushes.DarkSlateGray;
                Notice.Visibility = Visibility.Visible;
                Notice.BringIntoView();
            }
        }
        try { await lease.Finish(restore); }
        catch (Exception ex)
        {
            if (restore) MessageBox.Show(this, lease.Adapter.Label + "\n" + AdapterLease.RestoreMessage(ex).Get(english) +
                T("\n若 IPv4 仍是本次临时地址，请手动恢复自动获取 IP。",
                  "\nIf the temporary IPv4 address is still set, switch IP assignment to automatic (DHCP)."),
                T("检查网卡", "Check Adapter"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        temporary = null;
        changingAddress = false;
        Close();
    }
}
