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
    bool resetPrompted, pickFirmware;
    bool installing, attempted, uploaded, completed;
    byte[]? firmware;
    string imageName = "";

    readonly Func<Link, bool, string?> networkError;
    NetworkInterface[]? refreshing;

    public Wizard() : this(null)
    {
        Loaded += (_, _) =>
        {
            if (Adapters.SelectedItem is Link link && !CheckNetwork(link) && AdapterLease.CanConfigure(link))
                Configure.Visibility = Visibility.Visible;
        };
    }

    internal Wizard(Func<Link, bool, string?>? check)
    {
        networkError = check ?? Inspect;
        InitializeComponent();
        KeepBoot.Checked += (_, _) => UpdateImpact();
        Standard.Checked += (_, _) => UpdateImpact();
        Expanded.Checked += (_, _) => UpdateImpact();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        UseWeb.Checked += ModeChanged;
        UseAssistant.Checked += ModeChanged;
        BackupOnly.Checked += ModeChanged;
        FullBackup.Checked += ScopeChanged;
        FullBackup.Unchecked += ScopeChanged;
        UpdateFolderHint();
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
        // Only automatic installation receives the device's final write status.
        string[] labels = backupOnly || BackupOnly.IsChecked == true ? ["连接设备", "安装准备", "备份分区", "备份完成"]
            : UseWeb.IsChecked == true ? ["连接设备", "安装准备", "引导与备份", "网页安装"]
            : ["连接设备", "安装准备", "引导与备份", "刷入固件", "刷机完成"];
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
        foreach (var panel in new[] { Connection, Destination, Session, Success })
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        Step(page == Connection ? 1 : page == Destination ? 2 : page == Success ? 5 : 3,
            backupOnly || Start.Visibility == Visibility.Collapsed);
        // Never fade time-sensitive Reset instructions or errors.
        if (page != Session && page != Success && IsVisible && SystemParameters.ClientAreaAnimation)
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
            if (Adapters.Items.Count == 0) Notify("未找到有线网卡，请接入后刷新。");
        }
        catch (Exception ex) { Notify(ex.Message); }
        finally { refreshing = null; }
    }

    void ListAdapters(Link[] links)
    {
        Adapters.ItemsSource = links;
        var eligible = links.Where(link => networkError(link, true) == null).Take(2).ToArray();
        if (eligible.Length == 1) Adapters.SelectedItem = eligible[0];
        else if (links.Length == 1) Adapters.SelectedItem = links[0];
    }

    void AdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        Confirmed.IsChecked = false;
        Notify("");
        Configure.Visibility = Visibility.Collapsed;
        if (Adapters.SelectedItem is Link link)
        {
            if (!CheckNetwork(link) && temporary == null && IsVisible && AdapterLease.CanConfigure(link))
                Configure.Visibility = Visibility.Visible;
        }
        else
        {
            ManualAddress.Visibility = NetworkHint.Visibility = Visibility.Collapsed;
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
        string? error = temporary != null && link != temporary.Adapter ? "请使用本次临时配置的网卡。" : networkError(link, allowDown);
        NetworkResult(error);
        return error == null;
    }

    void NetworkResult(string? error)
    {
        if (error != null) Confirmed.IsChecked = false;
        Confirmed.IsEnabled = error == null;
        ManualAddress.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        NetworkHint.Text = error == null ? "网卡配置正常" : error + " 修改后点「刷新」。";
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

    void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (Destination.Visibility == Visibility.Visible) Step(2, Start.Visibility == Visibility.Collapsed);
    }

    void UpdateFolderHint() => FolderHint.Text = FullBackup.IsChecked == true
        ? "所有分区 · NTFS 或 exFAT · 至少 9 GiB"
        : "关键分区 · 本地非同步目录 · 至少 256 MiB";

    void ScopeChanged(object sender, RoutedEventArgs e)
    {
        UpdateFolderHint();
        if (Output.Text.Length != 0) SelectFolder(Output.Text);
    }

    void PickBackup(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择本机备份目录" };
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
        Modes.Visibility = BootHint.Visibility = Start.Visibility = retry ? Visibility.Collapsed : Visibility.Visible;
        Resume.Style = (Style)FindResource(retry ? "Primary" : "Plain");
    }

    const string Power = "M48,24 V48 M35,31 A22,22 0 1 0 61,31";
    const string Release = "M48,70 V26 M31,43 L48,26 65,43";
    const string Press = "M48,26 V70 M31,53 L48,70 65,53";
    const string Check = "M26,48 L42,64 71,33";

    void Present(string icon, string title, string hint)
    {
        Viewport.ScrollToTop();
        Symbol.RenderTransform = Transform.Identity;
        Symbol.Stroke = (Brush)FindResource("Accent");
        Halo.Fill = Brushes.AliceBlue;
        Symbol.Data = Geometry.Parse(icon);
        Status.Text = title;
        Cue.Text = hint;
    }

    void Gesture(bool hold)
    {
        Symbol.Stroke = hold ? Brushes.DarkOrange : Brushes.SeaGreen;
        Halo.Fill = hold ? Brushes.OldLace : Brushes.Honeydew;
        if (!SystemParameters.ClientAreaAnimation || !IsVisible) return;
        var motion = new TranslateTransform();
        Symbol.RenderTransform = motion;
        motion.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, hold ? 7 : -7, TimeSpan.FromMilliseconds(560))
                { AutoReverse = true, RepeatBehavior = hold ? RepeatBehavior.Forever : new RepeatBehavior(3) });
    }

    void Prompt(Tftp.Cue step) => Dispatcher.Invoke(() =>
    {
        resetPrompted = true;
        Present(Press, step == Tftp.Cue.Ready ? "按住 Reset，接通电源" : "保持按住 Reset",
            "等绿色提示再松手。");
        Gesture(true);
        ProgressLabel.Text = step == Tftp.Cue.Ready ? "等待设备…" : "正在传送引导文件…";
    });

    void WaitingForPage(bool linked) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = linked ? "正在识别恢复页…" : "等待 LAN1 链路恢复…";
    });

    void PageReady(bool resume) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = "";
        Present(resume ? Press : Release, resume ? "正在备份" : "松开 Reset", "保持供电和连接。");
        if (!resume)
        {
            Gesture(false);
            // Visual cue is unconditional. Use only the user's Windows notification setting.
            if (IsVisible) try { System.Media.SystemSounds.Asterisk.Play(); } catch (Exception) { }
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
        browserOpened = resetPrompted = false;
        attempted = installing = uploaded = completed = false;
        firmware = null;
        Standard.IsChecked = true;
        Automatic.Visibility = Visibility.Collapsed;
        Fallback.IsExpanded = false;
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
        if (resume) Present(Press, "正在准备备份", "保持网线连接。");
        else Present(Power, "正在准备引导", "路由器暂勿通电。");
    }

    const string Restore = "未写入可退出并恢复原网络设置。状态不明时保持连接，勿改网。";

    void Verified(Recovery.Backup saved, bool backupOnly)
    {
        resetPrompted = false;
        backup = saved;
        bool blocked = !backupOnly && (!saved.Device.Paired || (firmware == null && UseWeb.IsChecked != true));
        backupOnly |= blocked;
        Step(4, backupOnly);
        string layout = saved.Device.Large ? "大分区" : "默认布局";
        Present(Check, "备份已完成", blocked ? "引导或启动设置不匹配，仅可备份。"
            : backupOnly ? Restore : $"{layout} · {(saved.Device.Ready ? "已识别 Web U-Boot" : "需安装 Web U-Boot")}");
        Activity.IsIndeterminate = false;
        Activity.Visibility = Visibility.Collapsed;
        ProgressLabel.Text = "";
        Handoff.Visibility = Visibility.Visible;
        Open.Visibility = InstallHint.Visibility = backupOnly ? Visibility.Collapsed : Visibility.Visible;
        Open.IsEnabled = !backupOnly && UseWeb.IsChecked == true;
        if (!backupOnly && firmware != null)
        {
            Open.IsEnabled = false;
            Open.Visibility = Visibility.Collapsed;
            Automatic.Visibility = Visibility.Visible;
            CheckedFile.Text = $"已校验 · {imageName}";
            KeepBoot.Visibility = saved.Device.Ready ? Visibility.Visible : Visibility.Collapsed;
            Standard.Visibility = saved.Device.Large ? Visibility.Collapsed : Visibility.Visible;
            Expanded.Visibility = saved.Device.Large && !saved.Device.Ready ? Visibility.Collapsed : Visibility.Visible;
            (saved.Device.Ready ? KeepBoot : saved.Device.Large ? Expanded : Standard).IsChecked = true;
            UpdateImpact();
        }
        Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;
        if (backupOnly) Stop.Content = "完成";
    }

    // Directory.Move has committed. A stop/close racing the worker cannot undo that result.
    Task Published(Link link, Recovery.Backup saved, bool backupOnly)
    {
        closeAfterStop = false;
        Stop.IsEnabled = true;
        current = link;
        done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Verified(saved, backupOnly);
        Log($"已核对 {saved.Manifest.Count(row => row.FileName.EndsWith(".img"))} 个分区的长度和 SHA-256。");
        return done.Task;
    }

    // A backup error can replace the green cue before Windows paints it.
    string StopMessage(string message) => resetPrompted && message.Length != 0
        ? "若仍按住 Reset，请松手。" + message : message;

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
        if (retry && atPage) message += " 请勿刷写。仍在恢复页且未写入时，请保持供电，点「仅备份（已在恢复页）」重试。";
        Notify(message + "\n" + Restore);
    }

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        if (active != null || Destination.Visibility != Visibility.Visible || (!resume && Start.Visibility != Visibility.Visible)) return;
        if (Adapters.SelectedItem is not Link link || !Connected || Output.Text.Length == 0)
        {
            Notify("请确认接线、网卡和备份目录。");
            return;
        }
        string target = Output.Text;
        bool full = FullBackup.IsChecked == true;
        string? path = null;
        bool backupOnly = resume || BackupOnly.IsChecked == true;
        if (!backupOnly && UseAssistant.IsChecked == true)
        {
            path = pickFirmware ? null : Images.AdjacentFirmware(AppContext.BaseDirectory);
            if (path == null)
            {
                var picker = new OpenFileDialog { Filter = "SBE1V1K 固件|*.bin", Title = "选择同一版本的 *-squashfs-sysupgrade.bin" };
                if (picker.ShowDialog(this) != true) return;
                path = picker.FileName;
            }
            imageName = Path.GetFileName(path);
        }
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        BeginSession(resume);
        string message = "";
        bool checkingFolder = true, atPage = resume, retry = false;
        try
        {
            var saved = await Task.Run(async () =>
            {
                Recovery.CheckFolder(target, full);
                checkingFolder = false;
                token.ThrowIfCancellationRequested();
                if (!resume)
                {
                    if (path != null)
                    {
                        firmware = Images.Firmware(path);
                        Log("同版固件校验通过：" + imageName);
                    }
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
                }, BackupProgress, token, full);
            }, token);
            await Published(link, saved, backupOnly);
        }
        catch (Recovery.Incompatible ex)
        {
            if (ex.InnerException != null) Log(ex.InnerException.Message);
            message = "已停止：" + ex.Message + " 请勿刷写或重试。";
        }
        catch (OperationCanceledException)
        {
            retry = !cts.IsCancellationRequested && atPage;
            message = cts.IsCancellationRequested ? "已停止。" : "操作超时。请检查 LAN1、设备和防火墙入站规则。";
        }
        catch (Exception ex)
        {
            if (!checkingFolder && path != null && firmware == null)
            {
                // No DHCP/TFTP has started. Keep the folder and bypass a stale adjacent image on retry.
                pickFirmware = retry = true;
                message = ex.Message + " 再点「引导并备份」可手动选择同版固件。";
                return;
            }
            if (checkingFolder) SetFolder("");
            retry = checkingFolder || (atPage && ex is IOException or InvalidDataException
                or UnauthorizedAccessException or System.Net.Http.HttpRequestException);
            message = (checkingFolder ? "目录不可用，请重新选择：" : "未完成：") + ex.Message;
        }
        finally
        {
            firmware = null;
            active = null;
            current = null;
            backup = null;
            done = null;
            Open.IsEnabled = Stop.IsEnabled = false;
            Activity.IsIndeterminate = false;
            message = StopMessage(message);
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
        catch (Exception ex)
        {
            Fallback.IsExpanded = true;
            Log(ex.Message);
            Notify("未能启动浏览器。若尚未写入，请复制上方地址，在浏览器中打开。");
        }
    }

    async Task<bool> PrepareHandoff()
    {
        if (!Open.IsEnabled || current == null || backup == null || !backup.Device.Paired || done == null || done.Task.IsCompleted) return false;
        var saved = backup;
        var link = current;
        var session = done;
        Open.IsEnabled = false;
        Notify("");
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
                Cue.Text = "请核对备份和网卡。";
                Notify("复核失败，请勿刷写。" + ex.Message + "\n" + Restore);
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
            "「固件写入完成」且设备自动重启后，点「完成」。\n" +
            "重启后登录：192.168.6.1（自动获取 IP 和 DNS）");
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "完成";
    }

    bool RequestStop()
    {
        if (installing || changingAddress) return false;
        if (attempted && !ConfirmReboot()) return false;
        if (done != null && browserOpened && MessageBox.Show(this,
            "仅以下情况可退出：\n" +
            "• 「固件写入完成」且设备已自动重启。\n" +
            "• 「写入结果未确认」但在固件上传后亲眼看到设备自动重启。\n" +
            "• 从未开始写入，决定放弃。退出后恢复原网络设置。\n\n" +
            "不确定请选「否」，保持供电和连接，勿改网、刷新或重复提交。\n" +
            "退出不代表写入成功。确认退出？", "结束助手",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        Stop.IsEnabled = Open.IsEnabled = false;
        if (done != null) done.TrySetResult(true);
        else
        {
            Stop.Content = "正在停止…";
            active?.Cancel();
        }
        return true;
    }
    void Finish(object sender, RoutedEventArgs e)
    {
        if (done != null) Close();
        else RequestStop();
    }
    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (changingAddress || installing) { e.Cancel = true; return; }
        if (active != null)
        {
            e.Cancel = true;
            closeAfterStop = RequestStop();
            return;
        }
        if (temporary == null) return;
        e.Cancel = true;
        var lease = temporary;
        temporary = null;
        await FinishAddress(lease);
        await System.Windows.Threading.Dispatcher.Yield();
        Close();
    }
}
