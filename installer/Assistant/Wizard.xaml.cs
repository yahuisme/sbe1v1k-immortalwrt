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
    bool browserOpened;

    readonly Func<Link, bool, string?> networkError;
    NetworkInterface[]? refreshing;

    public Wizard() : this(null) { }

    internal Wizard(Func<Link, bool, string?>? check)
    {
        networkError = check ?? Inspect;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Step(1);
        if (check == null) Refresh(this, new RoutedEventArgs());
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

    sealed record Stage(int Number, string Label, bool Current, bool Complete)
    {
        public string Description => $"第 {Number} 步，{Label}，{(Current ? "当前步骤" : Complete ? "已完成" : "待进行")}";
    }

    void Step(int number, bool backupOnly = false)
    {
        string[] labels = ["连接设备", "备份目录", backupOnly ? "备份分区" : "引导与备份",
            backupOnly ? "备份完成" : "网页安装"];
        Steps.ItemsSource = labels.Select((label, i) =>
            new Stage(i + 1, label, i + 1 == number, i + 1 < number)).ToArray();
        // Keep the browser dedicated to recovery during a session.
        Repository.IsEnabled = number < 3;
    }

    void OpenRepository(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!Repository.IsEnabled || active != null) return;
        try { Process.Start(new ProcessStartInfo(Repository.NavigateUri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception) { MessageBox.Show(this, "请右键复制仓库链接，恢复联网后再访问。", "未能打开 GitHub"); }
    }

    void CopyRepository(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Repository.NavigateUri.AbsoluteUri); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "剪贴板不可用，请稍后重试。", "未能复制仓库链接");
        }
    }

    void Navigate(FrameworkElement page, bool backupOnly = false)
    {
        foreach (var panel in new[] { Connection, Destination, Session })
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        Step(page == Connection ? 1 : page == Destination ? 2 : 3,
            backupOnly || Start.Visibility == Visibility.Collapsed);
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
            refreshing = NetworkInterface.GetAllNetworkInterfaces();
            ListAdapters(Link.List(refreshing).ToArray());
            if (Adapters.Items.Count == 0) Notify("未找到有线网卡。请接入网卡后刷新。");
        }
        catch (Exception ex) { Notify(ex.Message); }
        finally { refreshing = null; }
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

    string? Inspect(Link link, bool allowDown)
    {
        try { link.Check(allowDown, refreshing); return null; }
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
        backup = null;
        Open.IsEnabled = false;
        Records.IsExpanded = false;
        Navigate(Session, resume);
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

    const string Restore = "确认从未写入且不再继续时，退出助手后断开直连，恢复原网络设置。写入中或状态不明时，保持供电和连接，不要改网。";

    void Verified(Recovery.Backup saved, bool backupOnly)
    {
        backup = saved;
        Step(4, backupOnly);
        Present(Check, "备份已完成", "关键分区已保存并核验。" + (backupOnly ? "\n" + Restore :
            "不继续安装且尚未写入时，退出后断开直连，恢复原网络设置。"));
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
    Task Published(Link link, Recovery.Backup saved, bool resume)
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
        Notify(message + "\n" + Restore);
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
            var saved = await Task.Run(async () =>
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
            backup = null;
            done = null;
            Open.IsEnabled = Stop.IsEnabled = false;
            Activity.IsIndeterminate = false;
            if (!atPage && !checkingFolder && message.Length != 0) message = "请松开 Reset。" + message;
            if (closeAfterStop)
            {
                if (message.Length != 0) MessageBox.Show(this, message + "\n" + Restore, "结束助手");
                Close();
            }
            else ReturnToSetup(link, message, retry, atPage);
        }
    }

    void OpenBackup(object sender, RoutedEventArgs e)
    {
        if (done == null || done.Task.IsCompleted || backup == null) return;
        try
        {
            if (!Directory.Exists(backup.Folder)) throw new IOException("找不到备份文件夹。请先核对备份，不要刷写。");
            Process.Start(new ProcessStartInfo(backup.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    const string InstallUrl = Recovery.Home + "#layout";

    async void OpenPage(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PrepareHandoff()) Process.Start(new ProcessStartInfo(InstallUrl) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify("未打开安装页：" + ex.Message); }
    }

    async Task<bool> PrepareHandoff()
    {
        if (!Open.IsEnabled || current == null || backup == null || done == null || done.Task.IsCompleted) return false;
        var saved = backup;
        var link = current;
        var session = done;
        Open.IsEnabled = false;
        ProgressLabel.Text = "正在复核备份…";
        try
        {
            await Task.Run(() => saved.VerifyAsync());
            if (session != done || session.Task.IsCompleted) return false;
            if (networkError(link, false) is string error) throw new IOException(error);
            BrowserHandoff();
            return true;
        }
        catch (Exception ex)
        {
            if (session == done && !session.Task.IsCompleted)
            {
                Open.IsEnabled = true;
                Status.Text = "暂不能安装";
                Cue.Text = "请核对备份和网卡后重试。";
                Notify("未通过复核，请勿刷写。" + ex.Message + "\n" + Restore);
            }
            return false;
        }
        finally { ProgressLabel.Text = ""; }
    }

    void BrowserHandoff()
    {
        browserOpened = true;
        Open.IsEnabled = false;
        Open.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Notify("");
        InstallAddress.Text = InstallUrl;
        Manual.Visibility = Visibility.Visible;
        Present("M24,48 H72 M52,28 L72,48 52,68", "请在浏览器中继续",
            "网页显示「固件写入完成」且设备自动重启后，点「完成」。\n" +
            "若显示「写入结果未确认」，仅在固件上传后亲眼看到设备自动重启时退出。\n" +
            "仅在上述两种情况下，退出后临时改为自动获取 IP 和 DNS（DHCP）。首次登录 http://192.168.6.1/ 核对版本，结束直连后恢复原网络设置。");
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "完成";
    }

    bool RequestStop()
    {
        if (done != null && browserOpened && MessageBox.Show(this,
            "请确认符合以下任一情况：\n" +
            "• 网页显示「固件写入完成」且设备已自动重启。\n" +
            "• 网页显示「写入结果未确认」，但在固件上传后亲眼看到设备自动重启。\n" +
            "• 从未开始写入。不再继续时，退出后断开直连，恢复原网络设置。\n\n" +
            "写入中或不确定时选「否」，保持供电和连接，不要改网，不要刷新或重复提交。\n" +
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
