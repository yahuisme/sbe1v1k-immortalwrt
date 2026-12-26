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
    bool retryBackup;
    bool resetPrompted;
    bool installing, attempted, writeRequestConfirmed, writeFailed, completed;
    Images.Package? firmware;
    string imageName = "";

    readonly Func<Link, bool, (string? Error, bool Pending)> inspectNetwork;
    NetworkInterface[]? refreshing;

    public Wizard() : this(null) { }

    internal Wizard(Func<Link, bool, (string? Error, bool Pending)>? check)
    {
        inspectNetwork = check ?? Inspect;
        InitializeComponent();
        KeepBoot.Checked += (_, _) => UpdateImpact();
        Standard.Checked += (_, _) => UpdateImpact();
        Expanded.Checked += (_, _) => UpdateImpact();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        BackupOnly.Checked += ModeChanged;
        BackupOnly.Unchecked += ModeChanged;
        CriticalBackup.Checked += ScopeChanged;
        FullBackup.Checked += ScopeChanged;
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
        string[] labels = backupOnly ? ["连接设备", "备份准备", "备份分区", "备份完成"]
            : ["连接设备", "安装准备", "引导与备份", "刷入固件", "刷机完成"];
        Steps.ItemsSource = labels.Select((label, i) =>
            new Stage(i + 1, label, i + 1 == number, i + 1 < number)).ToArray();
        Repository.IsEnabled = Author.IsEnabled = number < 3;
    }

    void OpenLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (active != null || sender is not System.Windows.Documents.Hyperlink { IsEnabled: true } link ||
            e.Uri != link.NavigateUri) return;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception) { MessageBox.Show(this, "请恢复联网后再访问：" + e.Uri.AbsoluteUri, "未能打开链接"); }
    }

    void CopyRepository(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Repository.NavigateUri.AbsoluteUri); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "剪贴板不可用，请稍后重试。", "未能复制仓库链接");
        }
    }

    void Navigate(FrameworkElement page)
    {
        foreach (var panel in new[] { Connection, Destination, Session, Success })
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        Step(page == Connection ? 1 : page == Destination ? 2 : page == Success ? 5 : 3,
            BackupMode);
        // Never fade time-sensitive Reset instructions or errors.
        if (page != Session && page != Success && IsVisible && SystemParameters.ClientAreaAnimation)
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(140))
                { FillBehavior = FillBehavior.Stop });
        Notify("");
        Viewport.ScrollToTop();
    }

    void Refresh(object sender, RoutedEventArgs e)
    {
        Notify("");
        try
        {
            refreshing = NetworkInterface.GetAllNetworkInterfaces();
            ListAdapters(Link.List(refreshing).ToArray());
            if (Adapters.Items.Count == 0) Notify("未找到有线网卡，请接入后刷新。");
        }
        catch (Exception ex)
        {
            Adapters.ItemsSource = null;
            Confirmed.IsChecked = false;
            Notify(ex.Message);
        }
        finally { refreshing = null; }
    }

    void ListAdapters(Link[] links)
    {
        var previous = Adapters.SelectedItem as Link;
        Confirmed.IsChecked = false;
        Adapters.SelectedIndex = -1;
        Adapters.ItemsSource = links;
        if (previous != null)
        {
            Adapters.SelectedItem = links.SingleOrDefault(previous.SameAdapter);
            if (Adapters.SelectedItem == null && links.Length != 0) Notify("原网卡已变化，请重新选择。");
            return;
        }
        if (links.Length == 1) { Adapters.SelectedIndex = 0; return; }
        var eligible = links.Where(link => inspectNetwork(link, !retryBackup) is (null, false)).Take(2).ToArray();
        if (eligible.Length == 1) Adapters.SelectedItem = eligible[0];
    }

    void AdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        Confirmed.IsChecked = false;
        Notify("");
        if (Adapters.SelectedItem is Link link) CheckNetwork(link);
        else
        {
            ManualAddress.Visibility = NetworkHint.Visibility = Visibility.Collapsed;
            Confirmed.IsEnabled = false;
        }
    }

    (string? Error, bool Pending) Inspect(Link link, bool allowDown)
    {
        try { return (null, link.Check(allowDown, refreshing)); }
        catch (Exception ex) { return (ex.Message, false); }
    }

    bool CheckNetwork(Link link)
    {
        var (error, pending) = inspectNetwork(link, !retryBackup);
        NetworkResult(error, pending);
        return error == null;
    }

    void NetworkResult(string? error, bool pending = false)
    {
        if (error != null) Confirmed.IsChecked = false;
        Confirmed.IsEnabled = error == null;
        ManualAddress.Visibility = error == null && !pending ? Visibility.Collapsed : Visibility.Visible;
        NetworkHint.Text = error != null ? error :
            pending ? "未连接，可继续。通电后自动核对 IPv4。" : "网卡配置正常";
        NetworkHint.Foreground = error != null ? Brushes.Firebrick : pending ? Brushes.DarkSlateGray : Brushes.DarkGreen;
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
        UpdatePreparation();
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

    bool BackupMode => retryBackup || BackupOnly.IsChecked == true;

    void SetRetry(bool retry)
    {
        retryBackup = retry;
        BackupOnly.Visibility = Start.Visibility = retry ? Visibility.Collapsed : Visibility.Visible;
        Resume.Style = (Style)FindResource(retry ? "Primary" : "Plain");
        Resume.Content = retry ? "重新备份" : "仅备份（已在恢复页）";
        UpdatePreparation();
    }

    void ModeChanged(object sender, RoutedEventArgs e) => UpdatePreparation();

    void UpdatePreparation()
    {
        ChooseImage.Visibility = !BackupMode && Images.AdjacentFirmware(AppContext.BaseDirectory) != null
            ? Visibility.Visible : Visibility.Collapsed;
        PrepTitle.Text = BackupMode ? "备份准备" : "安装准备";
        Resume.Visibility = BackupMode ? Visibility.Visible : Visibility.Collapsed;
        BootHint.Text = retryBackup ? "仅备份，保持供电和连接。"
            : BackupMode ? "按提示通电。已在恢复页请保持供电。" : "路由器保持断电，等候提示。";
        if (Destination.Visibility == Visibility.Visible) Step(2, BackupMode);
    }

    void UpdateFolderHint() => FolderHint.Text = FullBackup.IsChecked == true
        ? "含系统和用户数据 · NTFS 或 exFAT · 至少 9 GiB"
        : "不含完整系统和用户数据 · 至少 256 MiB";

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
        Start.IsEnabled = ChooseImage.IsEnabled = Resume.IsEnabled = selected;
    }

    const string Power = "M48,24 V48 M35,31 A22,22 0 1 0 61,31";
    const string Release = "M48,56 V23 M34,37 L48,23 62,37 M32,65 H64";
    const string BackupIcon = "M48,24 V55 M35,42 L48,55 61,42 M26,57 V69 H70 V57";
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
            Present("M48,23 V56 M34,42 L48,56 62,42 M32,65 H64", "按住 Reset，接通电源", "等绿色提示再松手。");
            Gesture(true);
        }
        if (step != Tftp.Cue.Ready) Status.Text = "保持按住 Reset";
        ProgressLabel.Text = step switch
        {
            Tftp.Cue.Ready => "等待设备…",
            Tftp.Cue.FirstImage => "传送引导文件 · 1 / 2",
            _ => "传送引导文件 · 2 / 2"
        };
    });

    void WaitingForPage(bool linked) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = linked ? "正在识别恢复页…" : "等待 LAN1 链路恢复…";
    });

    void PageReady(bool resume) => Dispatcher.Invoke(() =>
    {
        ProgressLabel.Text = "";
        Present(resume ? BackupIcon : Release, resume ? "正在备份" : "松开 Reset", "保持供电和连接。");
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
        resetPrompted = false;
        attempted = installing = writeRequestConfirmed = writeFailed = completed = false;
        firmware = null;
        Standard.IsChecked = true;
        InstallOptions.Visibility = ShowBackup.Visibility = Visibility.Collapsed;
        backup = null;
        Records.IsExpanded = false;
        Navigate(Session);
        Stop.Visibility = Visibility.Visible;
        Stop.Content = "停止";
        Stop.IsEnabled = true;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        ProgressLabel.Text = "";
        if (resume) Present(BackupIcon, "正在准备备份", "保持网线连接。");
        else Present(Power, "正在准备引导", "路由器暂勿通电。");
    }

    void Verified(Recovery.Backup saved, bool backupOnly)
    {
        resetPrompted = false;
        backup = saved;
        bool blocked = saved.Device.Block != "" || !backupOnly && (!saved.Device.Paired || firmware == null);
        backupOnly |= blocked;
        Step(4, backupOnly);
        string layout = saved.Device.Factory != "" ? "原厂布局" : saved.Device.Large ? "大分区" : "默认布局";
        string hint = blocked ? (saved.Device.Block switch
            {
                "gpt" => "分区表未通过写入校验。",
                "env_crc" => "启动环境 CRC 校验失败。",
                "env" => "无法读取或更新启动环境。",
                "profile" => "启动设置与分区布局不符。",
                _ => saved.Device.Paired ? "缺少已校验的固件。" : "恢复环境与助手不匹配。"
            }) + "仅可备份，请勿刷写。"
            : backupOnly ? "未刷入固件。退出后请手动恢复网卡原设置。"
            : $"{layout} · {(saved.Device.Ready ? "已识别 Web U-Boot" : "需安装 Web U-Boot")}";
        if (blocked) Log($"{layout}：{hint}");
        Present(Check, backupOnly ? "备份完成" : "备份已完成", hint);
        Activity.IsIndeterminate = false;
        Activity.Visibility = Visibility.Collapsed;
        ProgressLabel.Text = "";
        ShowBackup.Visibility = Visibility.Visible;
        InstallOptions.Visibility = backupOnly ? Visibility.Collapsed : Visibility.Visible;
        if (!backupOnly)
        {
            CheckedFile.Text = (firmware!.Pin == null ? "手选 · CRC32 通过\n" : "同版 · SHA-256 通过\n") + imageName;
            KeepBoot.Visibility = saved.Device.Ready ? Visibility.Visible : Visibility.Collapsed;
            Standard.Visibility = saved.CanMainline ? Visibility.Visible : Visibility.Collapsed;
            (saved.Device.Ready ? KeepBoot : saved.Device.Large ? Expanded : Standard).IsChecked = true;
            UpdateImpact();
        }
        Stop.Visibility = backupOnly ? Visibility.Visible : Visibility.Collapsed;
        if (backupOnly) Stop.Content = "完成";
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
        Log($"已核对 {saved.Manifest.Count(row => row.FileName.EndsWith(".img"))} 个分区的长度和 SHA-256。");
        return done.Task;
    }

    // A backup error can replace the green cue before Windows paints it.
    string StopMessage(string message) => resetPrompted && message.Length != 0
        ? "若仍按住 Reset，请松手。" + message : message;

    void ReturnToSetup(Link link, string message, bool retry, bool atPage)
    {
        SetRetry(atPage);
        bool valid = Adapters.SelectedItem is Link selected && CheckNetwork(selected) && selected.SameAdapter(link);
        if (retry && valid && Connected)
        {
            ChooseDestination();
            if (atPage && Resume.IsEnabled) message += " 确认仍在恢复页且未写入后，点「重新备份」。";
        }
        else
        {
            Confirmed.IsChecked = false;
            Navigate(Connection);
        }
        if (message.Length != 0) Notify(message);
    }

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        bool backupOnly = BackupMode;
        if (active != null || Destination.Visibility != Visibility.Visible ||
            (resume ? !backupOnly : retryBackup)) return;
        if (Adapters.SelectedItem is not Link link || !Connected || Output.Text.Length == 0)
        {
            Notify("请确认接线、网卡和备份目录。");
            return;
        }
        string target = Output.Text;
        bool full = FullBackup.IsChecked == true;
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        BeginSession(resume);
        string message = "";
        bool checkingFolder = true, atPage = resume, retry = false;
        try
        {
            await Task.Run(() => Recovery.CheckFolder(target, full), token);
            checkingFolder = false;
            token.ThrowIfCancellationRequested();
            if (!backupOnly)
            {
                string? path = sender == ChooseImage ? null : Images.AdjacentFirmware(AppContext.BaseDirectory);
                while (true)
                {
                    bool automatic = path != null;
                    if (!automatic)
                    {
                        var picker = new OpenFileDialog { Filter = "所有文件|*.*", AddExtension = false,
                            Title = "选择 SBE1V1K sysupgrade 固件（校验后自动引导并备份）" };
                        if (picker.ShowDialog(this) != true) { retry = true; return; }
                        path = picker.FileName;
                    }
                    imageName = Path.GetFileName(path!);
                    Present(Power, "正在校验固件", "路由器暂勿通电。");
                    try
                    {
                        firmware = await Task.Run(() => automatic
                            ? Images.Firmware(path!, AppContext.BaseDirectory) : Images.Firmware(path!), token);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        token.ThrowIfCancellationRequested();
                        Log(ex.Message);
                        if (MessageBox.Show(this, ex.Message + "\n请核对来源。手动选择其他固件？", "固件校验未通过",
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                        { retry = true; return; }
                        path = null;
                    }
                }
                token.ThrowIfCancellationRequested();
                Log((firmware.Pin == null ? "固件结构与 CRC32 通过：" : "同版固件校验通过：") + imageName);
                Present(Power, "正在准备引导", "路由器暂勿通电。");
            }
            var saved = await Task.Run(async () =>
            {
                if (!resume)
                {
                    var (first, second) = Images.Load(AppContext.BaseDirectory);
                    token.ThrowIfCancellationRequested();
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
            atPage = false;
            if (ex.InnerException != null) Log(ex.InnerException.Message);
            message = "已停止：" + ex.Message + " 请勿刷写或重试。";
        }
        catch (OperationCanceledException)
        {
            retry = !cts.IsCancellationRequested && atPage;
            message = cts.IsCancellationRequested
                ? atPage ? "备份已停止。保持供电和连接，可重新备份。" : "已停止。"
                : "操作超时。请检查 LAN1、设备和防火墙入站规则。";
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
                if (message.Length != 0) MessageBox.Show(this, message + "\n未写入可手动恢复原网络设置。状态不明请保持连接，勿改网。", "结束助手");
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

    bool RequestStop()
    {
        if (installing) return false;
        if (attempted && !ConfirmReboot()) return false;
        Stop.IsEnabled = false;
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
    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (installing) { e.Cancel = true; return; }
        if (active == null) return;
        e.Cancel = true;
        closeAfterStop = RequestStop();
    }
}
