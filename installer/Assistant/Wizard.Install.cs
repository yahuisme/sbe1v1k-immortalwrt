using System.Windows;

namespace Assistant;

public partial class Wizard
{
    void UpdateImpact() => Impact.Text = Expanded.IsChecked == true
        ? "重建分区表，清空第 27 分区起的全部数据。"
        : "保留分区表，更新第 40 分区与启动设置，清空系统和配置。";

    void ReportInstall(Recovery.Phase phase) => Dispatcher.Invoke(() =>
    {
        attempted |= phase == Recovery.Phase.Boot;
        uploaded |= phase == Recovery.Phase.Upload;
        string text = phase switch
        {
            Recovery.Phase.Check => "正在复核备份与设备",
            Recovery.Phase.Boot => "正在安装 Web U-Boot",
            Recovery.Phase.Confirm => "正在核对分区和写入锁",
            Recovery.Phase.Erase => "正在擦除系统和配置",
            Recovery.Phase.Upload => "正在上传并核验固件",
            _ => throw new InvalidOperationException()
        };
        Present(Press, text, "请保持供电和连接，勿退出助手或打开恢复页。");
        Log(text);
    });

    async void InstallNow(object sender, RoutedEventArgs e)
    {
        if (installing || attempted || browserOpened || done == null || done.Task.IsCompleted ||
            backup is not { } saved || current is not { } link || firmware is not { } bytes ||
            Automatic.Visibility != Visibility.Visible || Handoff.Visibility != Visibility.Visible) return;
        bool large = Expanded.IsChecked == true;
        if (MessageBox.Show(this,
            $"仅限未改装的 SBE1V1K 原厂机。\n{imageName}\n布局：{(large ? "大分区（large）" : "默认（mainline）")}\n" +
            $"{Impact.Text}\n\n备份已核验，但不能整机还原。\n确认安装 Web U-Boot 并刷入固件？",
            "确认首次安装", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        installing = true;
        Automatic.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        Stop.IsEnabled = false;
        try
        {
            await Task.Run(() => Recovery.Install(link, saved, bytes, large, ReportInstall));
            completed = true;
            Present(Check, "固件写入完成", "等待设备自动重启，勿手动断电。\n看到设备自动重启后再点「完成」。\n自动获取 IP 和 DNS 后登录 192.168.6.1，核对型号与版本。");
            Log("写入已确认，仍需核对系统版本和独立启动。");
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            Present(Power, attempted ? "写入结果未确认" : "复核未通过",
                (attempted ? "请保持供电和连接，勿改网、刷新、重启或重复提交。" : "未发起写入。请核对设备、备份和网络。") +
                (uploaded ? "\n仅在亲眼看到设备自动重启后才能退出核对。" : ""));
        }
        finally
        {
            firmware = null;
            installing = false;
            Activity.Visibility = Visibility.Collapsed;
            Stop.Content = attempted && !completed ? "退出说明" : "完成";
            Stop.IsEnabled = true;
            Stop.Visibility = Visibility.Visible;
        }
    }

    bool ConfirmReboot()
    {
        if (!uploaded)
        {
            // Ambiguous migration/erase: never restore DHCP or offer a second submission.
            if (MessageBox.Show(this, "写入结果未确认，建议保留窗口和运行记录。退出后不会恢复网卡。\n请保持供电和连接，勿重启或重复提交。仍要退出？",
                "保留现场", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
            leaveNetwork = true;
            return true;
        }
        return MessageBox.Show(this,
            (completed ? "设备已报告写入完成。" : "写入结果未确认，退出不代表成功。") +
            "\n固件上传后，是否已亲眼看到设备自动重启？\n确认后退出并恢复助手临时设置的网卡。未看到重启请选「否」。",
            "确认自动重启", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
