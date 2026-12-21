using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Assistant;

public partial class Wizard : Window
{
    CancellationTokenSource? active;
    TaskCompletionSource<bool>? done;
    Link? current;
    bool closeAfterStop;

    public Wizard()
    {
        InitializeComponent();
        Refresh(this, new RoutedEventArgs());
        Log("引导文件随助手提供，无需联网。请先备好同版固件，等提示服务就绪后再按教程启动设备。");
    }

    void Log(string text) => Dispatcher.Invoke(() =>
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {text}\n");
        LogBox.ScrollToEnd();
    });

    void Refresh(object sender, RoutedEventArgs e)
    {
        Confirmed.IsChecked = false;
        try { Adapters.ItemsSource = Link.List().ToArray(); }
        catch (Exception ex) { Log(ex.Message); }
    }

    void AdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => Confirmed.IsChecked = false;

    string Choose(string previous)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(this) != true) return previous;
        string folder = picker.FolderName;
        try
        {
            if (folder.Length >= 3 && folder[1] == ':' && new DriveInfo(folder).DriveType == DriveType.Fixed)
                return folder;
        }
        catch (IOException ex) { Log(ex.Message); }
        Log("请选择本地固定磁盘上的文件夹。");
        return previous;
    }
    void PickBackup(object sender, RoutedEventArgs e) => Output.Text = Choose(Output.Text);

    async void Run(object sender, RoutedEventArgs e)
    {
        bool resume = sender == Resume;
        if (active != null) return;
        if (Adapters.SelectedItem is not Link link || Confirmed.IsChecked != true ||
            Output.Text.Length == 0)
        {
            Log("请先选择网卡、确认隔离并选择备份目录。");
            return;
        }
        string target = Output.Text;
        using var cts = active = new CancellationTokenSource();
        var token = cts.Token;
        Setup.IsEnabled = Start.IsEnabled = Resume.IsEnabled = false;
        Stop.IsEnabled = true;
        try
        {
            await Task.Run(async () =>
            {
                if (!resume)
                {
                    var (first, second) = Images.Load(AppContext.BaseDirectory);
                    Log("两个引导文件 SHA-256 均匹配。正在检查网卡…");
                    link.Inspect(Link.Boot, true);
                    await Tftp.BootAsync(link, first, second, Log, token);
                    Log("已停止 DHCP / TFTP。等待 LAN1 恢复链路…");
                    await link.WaitReady(Link.Boot, token);
                }
                await link.WithWebAsync(resume, async () =>
                {
                    await Recovery.Save(link, target, Log, token);
                    token.ThrowIfCancellationRequested();
                    var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Dispatcher.Invoke(() =>
                    {
                        current = link;
                        done = hold;
                        Open.IsEnabled = true;
                        Stop.Content = "完成并还原";
                        Log("已核对 28 个关键分区的长度和 SHA-256。请保存副本，再打开恢复页手动安装。操作结束前保持向导开启。");
                    });
                    await hold.Task.WaitAsync(token);
                }, Log, token);
            }, token);
        }
        catch (OperationCanceledException) { Log(cts.IsCancellationRequested ? "已停止。" : "操作超时。请检查链路、入站规则与设备状态。"); }
        catch (Exception ex) { Log("未完成：" + ex.Message + " 若已进入恢复环境，手动设 192.168.255.2/24 后可仅备份。"); }
        finally
        {
            active = null;
            current = null;
            done = null;
            Open.IsEnabled = Stop.IsEnabled = false;
            Stop.Content = "停止并还原";
            Setup.IsEnabled = Start.IsEnabled = Resume.IsEnabled = true;
            Confirmed.IsChecked = false;
            if (closeAfterStop) Close();
        }
    }

    void OpenPage(object sender, RoutedEventArgs e)
    {
        if (current == null || done == null || done.Task.IsCompleted) return;
        try
        {
            current.Check(Link.Web);
            Process.Start(new ProcessStartInfo(Recovery.Home) { UseShellExecute = true });
        }
        catch (Exception ex) { Log(ex.Message); }
    }

    bool RequestStop()
    {
        if (done != null && MessageBox.Show(this, "请确认网页未在安装或写入。现在结束并清理向导添加的临时地址吗？", "结束向导",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        Stop.IsEnabled = Open.IsEnabled = false;
        if (done != null) done.TrySetResult(true);
        else active?.Cancel();
        return true;
    }
    void Finish(object sender, RoutedEventArgs e) => RequestStop();
    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (active == null) return;
        e.Cancel = true;
        closeAfterStop = RequestStop();
    }
}
