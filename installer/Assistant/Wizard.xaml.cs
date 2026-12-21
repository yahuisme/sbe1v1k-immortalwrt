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

    public Wizard()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Step(1, "连接");
        Refresh(this, new RoutedEventArgs());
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
        Adapters.ItemsSource = new[] { new Link("offline", 0, new string('W', 200)) };
        Adapters.SelectedIndex = 0;
        if (Confirmed.IsEnabled || Next.IsEnabled || NetworkHint.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Unknown adapter accepted");
        NetworkResult(null);
        Confirmed.IsChecked = true;
        if (!Next.IsEnabled) throw new InvalidOperationException("Missing next action");
        Adapters.SelectedIndex = -1;
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Changed adapter");
        Adapters.SelectedIndex = 0;
        NetworkResult(null);
        Confirmed.IsChecked = true;
        ChooseDestination();
        LayoutPage();
        if (Destination.Visibility != Visibility.Visible || Start.IsEnabled || Resume.IsEnabled)
            throw new InvalidOperationException("Expected a directory choice");
        GoBack(Back, new RoutedEventArgs());
        if (Next.IsEnabled || Confirmed.IsChecked == true) throw new InvalidOperationException("Stale confirmation");
        BeginSession(false);
        foreach (var cue in Enum.GetValues<Tftp.Cue>())
        {
            Prompt(cue);
            LayoutPage();
            if (!Status.Text.Contains("Reset") || Open.IsEnabled) throw new InvalidOperationException("Missing Reset cue");
        }
        BackupProgress(1, 28);
        LayoutPage();
        if (Activity.IsIndeterminate || Activity.Value != 1 || Activity.Maximum != 28)
            throw new InvalidOperationException("Missing partition progress");
        BackupProgress(28, 28);
        if (Open.IsEnabled || !Activity.IsIndeterminate) throw new InvalidOperationException("Unverified backup");
        if (Steps.Value != 3 || Handoff.Visibility != Visibility.Collapsed || backupPath != null)
            throw new InvalidOperationException("Early handoff");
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
            !Cue.Text.Contains("192.168.6.1"))
            throw new InvalidOperationException("Missing browser instructions");
        BeginSession(true);
        Verified(AppContext.BaseDirectory, true);
        LayoutPage();
        if (Open.IsEnabled || Open.Visibility != Visibility.Collapsed || InstallHint.Visibility != Visibility.Collapsed ||
            Handoff.Visibility != Visibility.Visible || Stop.Visibility != Visibility.Visible ||
            !Stop.IsEnabled || !Equals(Stop.Content, "完成") || browserOpened)
            throw new InvalidOperationException("Unexpected install action");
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
            Adapters.ItemsSource = Link.List().ToArray();
            if (Adapters.Items.Count == 0) Notify("未找到有线网卡。请接入网卡后刷新。");
        }
        catch (Exception ex) { Notify(ex.Message); }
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

    bool CheckNetwork(Link link)
    {
        try { link.Check(allowDown: true); }
        catch (Exception ex) { NetworkResult(ex.Message); return false; }
        NetworkResult(null);
        return true;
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
        Navigate(Connection);
        if (Adapters.SelectedItem is Link selected) CheckNetwork(selected);
        Adapters.Focus();
    }

    void PickBackup(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(this) != true) return;
        string folder = picker.FolderName;
        Output.Clear();
        EmptyPath.Visibility = Visibility.Visible;
        Start.IsEnabled = Resume.IsEnabled = false;
        try
        {
            if (folder.Length >= 3 && folder[1] == ':')
            {
                var drive = new DriveInfo(folder);
                if (drive.DriveType == DriveType.Fixed)
                {
                    if (drive.AvailableFreeSpace < (256L << 20))
                    {
                        Notify("磁盘空间不足。请选择至少有 256 MiB 可用空间的本地磁盘。");
                        return;
                    }
                    Notify("");
                    Output.Text = folder;
                    EmptyPath.Visibility = Visibility.Collapsed;
                    Start.IsEnabled = Resume.IsEnabled = true;
                    return;
                }
            }
        }
        catch (IOException ex) { Log(ex.Message); }
        Notify("请选择本地固定磁盘上的文件夹。");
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
        Records.IsExpanded = false;
        Navigate(Session);
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "停止";
        Stop.IsEnabled = true;
        Open.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        ProgressLabel.Text = "";
        if (resume) Present(Press, "正在识别恢复页", "请保持网线连接。");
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

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        if (active != null || Destination.Visibility != Visibility.Visible) return;
        if (Adapters.SelectedItem is not Link link || Confirmed.IsChecked != true || Output.Text.Length == 0)
        {
            Notify("请先选择网卡、确认隔离并选择备份目录。");
            return;
        }
        string target = Output.Text;
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        BeginSession(resume);
        string message = "";
        bool backingUp = false;
        try
        {
            await Task.Run(async () =>
            {
                if (!resume)
                {
                    var (first, second) = Images.Load(AppContext.BaseDirectory);
                    Log("引导文件已核验。正在检查网卡…");
                    link.Check(allowDown: true);
                    await Tftp.BootAsync(link, first, second, Log, Prompt, token);
                    Log("已停止 DHCP / TFTP。等待 LAN1 恢复链路…");
                    await link.WaitReady(token);
                }
                link.Check();
                string saved = await Recovery.Save(link, target, Log, () => Dispatcher.Invoke(() =>
                {
                    backingUp = true;
                    Present(resume ? Press : Release, resume ? "正在备份" : "松开 Reset，正在备份", "已识别中文恢复页。请保持连接。");
                }), BackupProgress, token);
                token.ThrowIfCancellationRequested();
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.Invoke(() =>
                {
                    token.ThrowIfCancellationRequested();
                    current = link;
                    done = hold;
                    Verified(saved, resume);
                    Log("已核对 28 个关键分区的长度和 SHA-256。");
                });
                await hold.Task.WaitAsync(token);
            }, token);
        }
        catch (OperationCanceledException)
        {
            message = cts.IsCancellationRequested ? "已停止。" : "操作超时。请检查 LAN1、设备和防火墙入站规则。";
        }
        catch (Exception ex) { message = "未完成：" + ex.Message; }
        finally
        {
            active = null;
            current = null;
            backupPath = null;
            done = null;
            Open.IsEnabled = Stop.IsEnabled = false;
            Activity.IsIndeterminate = false;
            Confirmed.IsChecked = false;
            if (closeAfterStop) Close();
            else
            {
                Navigate(Connection);
                if (Adapters.SelectedItem is Link selected) CheckNetwork(selected);
            }
            if (!closeAfterStop && message.Length != 0)
            {
                if (backingUp) message += " 请勿刷写。若仍在恢复页，排除问题后可用「仅备份」从头备份。";
                Notify((resume || backingUp ? "" : "请松开 Reset。") + message);
            }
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

    void OpenPage(object sender, RoutedEventArgs e)
    {
        if (!Open.IsEnabled || current == null || done == null || done.Task.IsCompleted) return;
        try
        {
            current.Check();
            if (!Directory.Exists(backupPath)) throw new IOException("找不到备份文件夹，请先核对备份。");
            Process.Start(new ProcessStartInfo(Recovery.Home + "#layout") { UseShellExecute = true });
            BrowserHandoff();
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
        Present("M24,48 H72 M52,28 L72,48 52,68", "请在浏览器中继续", "等网页显示「写入完成」且设备自动重启后，再点「完成」。\n然后将电脑改为自动获取 IP 和 DNS，访问 http://192.168.6.1/。");
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "完成";
    }

    bool RequestStop()
    {
        if (done != null && browserOpened && MessageBox.Show(this, "确认设备已自动重启，或从未开始安装？写入中或状态不明时，请选「否」并保持供电和连接。", "结束助手",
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
