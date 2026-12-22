using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
    string? backupPath;
    bool closeAfterStop;
    bool browserOpened;

    readonly Func<Link, bool, string?> networkError;

    public Wizard() : this(null) { }

    internal Wizard(Func<Link, bool, string?>? check)
    {
        networkError = check ?? Inspect;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Step(1, "连接");
        if (check == null) Refresh(this, new RoutedEventArgs());
    }

    // Exercise the published window without opening a socket or a folder picker.
    internal void CheckPresentation()
    {
        void LayoutPage()
        {
            Measure(new Size(MinWidth, MinHeight));
            Arrange(new Rect(0, 0, MinWidth, MinHeight));
        }

        LayoutPage();
        if (Next.IsEnabled || Records.IsExpanded || Destination.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Unexpected initial state");
        var valid = new Link("offline", 1, new string('W', 200));
        var invalid = new Link("invalid", 0, "Other");
        ListAdapters([valid, valid with { Index = 2 }]);
        if (Adapters.SelectedIndex != -1) throw new InvalidOperationException("Ambiguous adapter selected");
        ListAdapters([invalid, valid]);
        if (Adapters.SelectedIndex != 1 || !Confirmed.IsEnabled || Confirmed.IsChecked == true || Next.IsEnabled)
            throw new InvalidOperationException("Expected manual confirmation for only eligible adapter");
        Adapters.SelectedIndex = 0;
        if (Confirmed.IsEnabled || Next.IsEnabled || NetworkHint.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Unknown adapter accepted");
        Adapters.SelectedIndex = 1;
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled) throw new InvalidOperationException("Missing next action");
        Adapters.SelectedIndex = -1;
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Changed adapter");
        Adapters.SelectedIndex = 1;
        Confirmed.IsChecked = true;
        ChooseDestination();
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled)
            throw new InvalidOperationException("Expected a directory choice");
        GoBack(Back, new RoutedEventArgs());
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Stale confirmation");
        Confirmed.IsChecked = true;
        SetFolder(AppContext.BaseDirectory);
        SelectFolder("relative");
        if (Output.Text.Length != 0 || EmptyPath.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled ||
            !Notice.Text.Contains("目录不可用")) throw new InvalidOperationException("Stale backup destination");
        SetFolder(AppContext.BaseDirectory);
        BeginSession(false);
        ReturnToSetup(valid, "下载失败", true, true);
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Output.Text != AppContext.BaseDirectory || !Connected ||
            !Resume.IsEnabled || Resume.Style != FindResource("Primary") || Start.Visibility != Visibility.Collapsed ||
            !Notice.Text.Contains("仅备份（已在恢复页）")) throw new InvalidOperationException("Missing backup retry");
        ReturnToSetup(valid, "目录不可用", true, false);
        if (Destination.Visibility != Visibility.Visible || !Connected || Output.Text != AppContext.BaseDirectory ||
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
                     (Tftp.Cue.FirstImage, "松开 Reset"), (Tftp.Cue.SecondImage, "立即再次按住 Reset") })
        {
            Prompt(cue);
            LayoutPage();
            if (Status.Text != expected || Open.IsEnabled) throw new InvalidOperationException("Wrong Reset cue");
        }
        WaitingForPage(false);
        if (Status.Text != "立即再次按住 Reset" || !ProgressLabel.Text.Contains("链路"))
            throw new InvalidOperationException("Lost hold cue");
        WaitingForPage(true);
        if (Status.Text != "立即再次按住 Reset" || !ProgressLabel.Text.Contains("识别"))
            throw new InvalidOperationException("Early release");
        PageReady(false);
        if (Status.Text != "松开 Reset，正在备份" || ProgressLabel.Text != "")
            throw new InvalidOperationException("Missing release");
        BackupProgress(1, 28);
        LayoutPage();
        if (Activity.IsIndeterminate || Activity.Value != 1 || Activity.Maximum != 28)
            throw new InvalidOperationException("Missing partition progress");
        BackupProgress(28, 28);
        if (Open.IsEnabled || !Activity.IsIndeterminate) throw new InvalidOperationException("Unverified backup");
        if (Steps.Value != 3 || Handoff.Visibility != Visibility.Collapsed || backupPath != null)
            throw new InvalidOperationException("Early handoff");
        if (Manual.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Early install link");
        Verified(AppContext.BaseDirectory, false);
        LayoutPage();
        if (Steps.Value != 4 || Handoff.Visibility != Visibility.Visible || backupPath != AppContext.BaseDirectory)
            throw new InvalidOperationException("Missing backup folder");
        if (!Open.IsEnabled || Open.Visibility != Visibility.Visible || InstallHint.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Missing recovery action");
        if (Stop.Visibility != Visibility.Collapsed || Status.Text != "备份已完成")
            throw new InvalidOperationException("Unexpected backup exit");
        BrowserHandoff();
        LayoutPage();
        if (Open.IsEnabled || Open.Visibility != Visibility.Collapsed || Handoff.Visibility != Visibility.Collapsed ||
            Stop.Visibility != Visibility.Visible || !Stop.IsEnabled || !Equals(Stop.Content, "完成") ||
            !Cue.Text.Contains("192.168.6.1") || !Cue.Text.Contains("固件写入完成") ||
            Session.Visibility != Visibility.Visible || Manual.Visibility != Visibility.Visible ||
            InstallAddress.Visibility != Visibility.Visible || !InstallAddress.IsReadOnly ||
            InstallAddress.Text != "http://172.16.252.1/#layout")
            throw new InvalidOperationException("Missing browser instructions");
        BeginSession(true);
        using var stop = active = new CancellationTokenSource();
        closeAfterStop = RequestStop(); // Cancellation raced with publication on the worker.
        var hold = Published(valid, AppContext.BaseDirectory, true);
        LayoutPage();
        if (Open.IsEnabled || Open.Visibility != Visibility.Collapsed || InstallHint.Visibility != Visibility.Collapsed ||
            closeAfterStop || hold.IsCompleted || backupPath != AppContext.BaseDirectory || Manual.Visibility != Visibility.Collapsed ||
            Handoff.Visibility != Visibility.Visible || Stop.Visibility != Visibility.Visible ||
            !Stop.IsEnabled || !Equals(Stop.Content, "完成") || browserOpened)
            throw new InvalidOperationException("Unexpected install action");
        if (!RequestStop() || !hold.IsCompletedSuccessfully) throw new InvalidOperationException("Cannot finish backup");
        active = null;
    }

    void Log(string text) => Dispatcher.Invoke(() =>
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {text}\n");
        LogBox.ScrollToEnd();
    });

    void Notify(string message)
    {
        Notice.Text = message;
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Length == 0) return;
        Log(message);
        Viewport.ScrollToEnd();
    }

    void Step(int number, string label)
    {
        Steps.Value = number;
        StepLabel.Text = $"{number} / 4   ·   {label}";
    }

    void Navigate(FrameworkElement page)
    {
        foreach (var panel in new[] { Connection, Destination, Session })
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        if (page == Connection) Step(1, "连接");
        else if (page == Destination) Step(2, "保存位置");
        else Step(3, "备份");
        // Never fade time-sensitive Reset instructions or errors.
        if (page != Session && IsVisible && SystemParameters.ClientAreaAnimation)
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(140))
                { FillBehavior = FillBehavior.Stop });
        Notify("");
        Viewport.ScrollToTop();
    }

    void Refresh(object sender, RoutedEventArgs e)
    {
        Confirmed.IsChecked = false;
        Adapters.ItemsSource = null;
        Notify("");
        try
        {
            ListAdapters(Link.List().ToArray());
            if (Adapters.Items.Count == 0) Notify("未找到有线网卡。请接入网卡后刷新。");
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    void ListAdapters(Link[] links)
    {
        Adapters.ItemsSource = links;
        var eligible = links.Where(link => networkError(link, true) == null).Take(2).ToArray();
        if (eligible.Length == 1) Adapters.SelectedItem = eligible[0];
    }

    void AdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        Confirmed.IsChecked = false;
        Notify("");
        if (Adapters.SelectedItem is Link link) CheckNetwork(link);
        else
        {
            NetworkHint.Visibility = Visibility.Collapsed;
            Confirmed.IsEnabled = false;
        }
    }

    static string? Inspect(Link link, bool allowDown)
    {
        try { link.Check(allowDown); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    bool CheckNetwork(Link link, bool allowDown = true)
    {
        string? error = networkError(link, allowDown);
        NetworkResult(error);
        return error == null;
    }

    void NetworkResult(string? error)
    {
        if (error != null) Confirmed.IsChecked = false;
        Confirmed.IsEnabled = error == null;
        NetworkHint.Text = error == null ? "网卡配置已检查。请确认接线。" : error + " 修改后请刷新。";
        NetworkHint.Foreground = error == null ? Brushes.DarkGreen : Brushes.Firebrick;
        NetworkHint.Visibility = Visibility.Visible;
    }

    bool Connected => Adapters.SelectedItem is Link && Confirmed.IsEnabled && Confirmed.IsChecked == true;

    void UpdateNext(object sender, RoutedEventArgs e) => Next.IsEnabled = Connected;

    void ContinueSetup(object sender, RoutedEventArgs e)
    {
        if (active != null || !Connected || Adapters.SelectedItem is not Link link || !CheckNetwork(link)) return;
        ChooseDestination();
    }

    void ChooseDestination()
    {
        Navigate(Destination);
        Pick.Focus();
    }

    void GoBack(object sender, RoutedEventArgs e)
    {
        if (active != null) return;
        Confirmed.IsChecked = false;
        PreferBackup(false);
        Navigate(Connection);
        if (Adapters.SelectedItem is Link selected) CheckNetwork(selected);
        Adapters.Focus();
    }

    void PickBackup(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(this) == true) SelectFolder(picker.FolderName);
    }

    void SelectFolder(string folder)
    {
        try
        {
            Recovery.CheckFolder(folder);
            SetFolder(folder);
            Notify("");
        }
        catch (Exception ex)
        {
            SetFolder("");
            Notify("目录不可用，请重新选择：" + ex.Message);
        }
    }

    void SetFolder(string folder)
    {
        Output.Text = folder;
        bool selected = folder.Length != 0;
        EmptyPath.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        Start.IsEnabled = Resume.IsEnabled = selected;
    }

    void PreferBackup(bool retry)
    {
        BootHint.Visibility = Start.Visibility = retry ? Visibility.Collapsed : Visibility.Visible;
        Resume.Style = (Style)FindResource(retry ? "Primary" : "Plain");
    }

    const string Power = "M48,24 V48 M35,31 A22,22 0 1 0 61,31";
    const string Release = "M48,70 V26 M31,43 L48,26 65,43";
    const string Press = "M48,26 V70 M31,53 L48,70 65,53";
    const string Check = "M26,48 L42,64 71,33";

    void Present(string icon, string title, string hint)
    {
        Viewport.ScrollToTop();
        Symbol.Data = Geometry.Parse(icon);
        Status.Text = title;
        Cue.Text = hint;
    }

    void Prompt(Tftp.Cue step) => Dispatcher.Invoke(() =>
    {
        switch (step)
        {
            case Tftp.Cue.Ready:
                Present(Power, "按住 Reset，接通电源", "服务已就绪。等下一条提示再松开。");
                break;
            case Tftp.Cue.FirstImage:
                Present(Release, "松开 Reset", "正在发送首个文件，准备再次按下。");
                break;
            case Tftp.Cue.SecondImage:
                Present(Press, "立即再次按住 Reset", "正在启动临时恢复页。等提示再松开。");
                break;
        }
    });

    void WaitingForPage(bool linked) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = linked ? "正在识别恢复页…" : "正在等待 LAN1 链路恢复…";
    });

    void PageReady(bool resume) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = "";
        Present(resume ? Press : Release, resume ? "正在备份" : "松开 Reset，正在备份", "已识别中文恢复页。请保持连接。");
    });

    void BackupProgress(int count, int total) => Dispatcher.Invoke(() =>
    {
        bool verifying = count == total;
        Activity.IsIndeterminate = verifying;
        Activity.Maximum = total;
        Activity.Value = count;
        ProgressLabel.Text = verifying ? "正在核验备份…" : $"已备份 {count} / {total} 个分区";
    });

    void BeginSession(bool resume)
    {
        browserOpened = false;
        Manual.Visibility = Visibility.Collapsed;
        InstallAddress.Clear();
        backupPath = null;
        Open.IsEnabled = false;
        Records.IsExpanded = false;
        Navigate(Session);
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "停止";
        Stop.IsEnabled = true;
        Open.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        ProgressLabel.Text = "";
        if (resume) Present(Press, "正在准备备份", "请保持网线连接。");
        else Present(Power, "正在准备引导", "路由器先不要通电。");
    }

    void Verified(string folder, bool backupOnly)
    {
        backupPath = folder;
        Step(4, backupOnly ? "备份完成" : "首次安装");
        Present(Check, "备份已完成", "关键分区已保存到所选文件夹，核验通过。");
        Activity.IsIndeterminate = false;
        Activity.Visibility = Visibility.Collapsed;
        ProgressLabel.Text = "";
        Handoff.Visibility = Visibility.Visible;
        Open.Visibility = InstallHint.Visibility = backupOnly ? Visibility.Collapsed : Visibility.Visible;
        Open.IsEnabled = !backupOnly;
        Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;
        if (backupOnly) Stop.Content = "完成";
    }

    // Directory.Move has committed. A stop/close racing the worker cannot undo that result.
    Task Published(Link link, string saved, bool resume)
    {
        closeAfterStop = false;
        Stop.IsEnabled = true;
        current = link;
        done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Verified(saved, resume);
        Log("已核对 28 个关键分区的长度和 SHA-256。");
        return done.Task;
    }

    void ReturnToSetup(Link link, string message, bool retry, bool atPage)
    {
        PreferBackup(retry && atPage);
        bool valid = Adapters.SelectedItem is Link selected && CheckNetwork(selected, allowDown: !atPage) && selected == link;
        if (retry && valid && Connected) ChooseDestination();
        else
        {
            Confirmed.IsChecked = false;
            Navigate(Connection);
        }
        if (retry && atPage) message += " 请勿刷写。若仍在恢复页且尚未写入，排除问题后点「仅备份（已在恢复页）」从头备份，无需重新引导。";
        Notify(message);
    }

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        if (active != null || Destination.Visibility != Visibility.Visible || (!resume && Start.Visibility != Visibility.Visible)) return;
        if (Adapters.SelectedItem is not Link link || !Connected || Output.Text.Length == 0)
        {
            Notify("请先选择网卡、确认隔离并选择备份目录。");
            return;
        }
        string target = Output.Text;
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        BeginSession(resume);
        string message = "";
        bool checkingFolder = true, atPage = resume, retry = false;
        try
        {
            string saved = await Task.Run(async () =>
            {
                Recovery.CheckFolder(target);
                checkingFolder = false;
                token.ThrowIfCancellationRequested();
                if (!resume)
                {
                    var (first, second) = Images.Load(AppContext.BaseDirectory);
                    Log("引导文件已核验。正在检查网卡…");
                    link.Check(allowDown: true);
                    await Tftp.BootAsync(link, first, second, Log, Prompt, token);
                    Log("已停止 DHCP / TFTP。等待 LAN1 恢复链路…");
                    WaitingForPage(false);
                    await link.WaitReady(token);
                }
                link.Check();
                WaitingForPage(true);
                return await Recovery.Save(link, target, Log, () =>
                {
                    atPage = true;
                    PageReady(resume);
                }, BackupProgress, token);
            }, token);
            await Published(link, saved, resume);
        }
        catch (Recovery.Incompatible ex)
        {
            if (ex.InnerException != null) Log(ex.InnerException.Message);
            message = "已停止：" + ex.Message + " 请勿刷写或重复尝试，请核对设备与恢复环境。";
        }
        catch (OperationCanceledException)
        {
            retry = !cts.IsCancellationRequested && atPage;
            message = cts.IsCancellationRequested ? "已停止。" : "操作超时。请检查 LAN1、设备和防火墙入站规则。";
        }
        catch (Exception ex)
        {
            if (checkingFolder) SetFolder("");
            retry = checkingFolder || (atPage && ex is IOException or InvalidDataException
                or UnauthorizedAccessException or System.Net.Http.HttpRequestException);
            message = (checkingFolder ? "目录不可用，请重新选择：" : "未完成：") + ex.Message;
        }
        finally
        {
            active = null;
            current = null;
            backupPath = null;
            done = null;
            Open.IsEnabled = Stop.IsEnabled = false;
            Activity.IsIndeterminate = false;
            if (closeAfterStop) Close();
            else ReturnToSetup(link, (atPage || checkingFolder ? "" : "请松开 Reset。") + message, retry, atPage);
        }
    }

    void OpenBackup(object sender, RoutedEventArgs e)
    {
        if (done == null || done.Task.IsCompleted || backupPath == null) return;
        try
        {
            if (!Directory.Exists(backupPath)) throw new IOException("找不到备份文件夹。请先核对备份，不要刷写。");
            Process.Start(new ProcessStartInfo(backupPath) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    const string InstallUrl = Recovery.Home + "#layout";

    void OpenPage(object sender, RoutedEventArgs e)
    {
        if (!Open.IsEnabled || current == null || done == null || done.Task.IsCompleted) return;
        try
        {
            current.Check();
            if (!Directory.Exists(backupPath)) throw new IOException("找不到备份文件夹，请先核对备份。");
            BrowserHandoff();
            Process.Start(new ProcessStartInfo(InstallUrl) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify("未打开安装页：" + ex.Message); }
    }

    void BrowserHandoff()
    {
        browserOpened = true;
        Open.IsEnabled = false;
        Open.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Notify("");
        Step(4, "网页安装");
        InstallAddress.Text = InstallUrl;
        Manual.Visibility = Visibility.Visible;
        Present("M24,48 H72 M52,28 L72,48 52,68", "请在浏览器中继续",
            "网页显示「固件写入完成」且设备自动重启后，点「完成」。\n" +
            "若显示「写入结果未确认」，仅在固件上传后亲眼看到设备自动重启时退出。\n" +
            "退出后改为自动获取 IP 和 DNS，访问 http://192.168.6.1/ 核对系统版本。");
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "完成";
    }

    bool RequestStop()
    {
        if (done != null && browserOpened && MessageBox.Show(this,
            "请确认符合以下任一情况：\n" +
            "• 网页显示「固件写入完成」且设备已自动重启。\n" +
            "• 网页显示「写入结果未确认」，但在固件上传后亲眼看到设备自动重启。\n" +
            "• 从未开始写入。\n\n" +
            "写入中或不确定时选「否」，保持供电和连接，不要刷新或重复提交。\n" +
            "退出不代表写入成功。确认退出助手？", "结束助手",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        Stop.IsEnabled = Open.IsEnabled = false;
        if (done != null) done.TrySetResult(true);
        else active?.Cancel();
        return true;
    }
    void Finish(object sender, RoutedEventArgs e)
    {
        if (done != null) Close();
        else RequestStop();
    }
    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (active == null) return;
        e.Cancel = true;
        closeAfterStop = RequestStop();
    }
}