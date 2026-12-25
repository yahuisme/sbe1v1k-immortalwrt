using System.Windows;

namespace Assistant;

public partial class Wizard
{
    void UpdateImpact() => Impact.Text = Expanded.IsChecked == true
        ? "为配置和软件包分配更多空间。重建分区表，清空第 27 分区起的全部数据。"
        : "配置和软件包共用 512 MiB。保留分区表，更新第 40 分区和启动设置。";

    void ReportInstall(Recovery.Phase phase) => Dispatcher.Invoke(() =>
    {
        attempted |= phase == Recovery.Phase.Boot;
        uploaded |= phase == Recovery.Phase.AwaitWrite;
        string text = phase switch
        {
            Recovery.Phase.Check => "正在复核备份与设备",
            Recovery.Phase.Boot => "正在安装 Web U-Boot",
            Recovery.Phase.Confirm => "正在核对分区和写入权限",
            Recovery.Phase.Erase => "正在擦除系统和配置",
            Recovery.Phase.Upload => "正在上传固件",
            Recovery.Phase.AwaitWrite => "固件已上传，正在核对写入结果",
            _ => throw new InvalidOperationException()
        };
        Present(Press, text, "请保持供电和连接，勿重启、退出助手或打开恢复页。");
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
            $"{Impact.Text}\n\n将清空系统和配置。备份不能保证整机还原。\n" +
            "请保持供电和连接，勿手动重启。\n\n确认安装 Web U-Boot 并刷入固件？",
            "确认首次安装", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunInstall(() => Task.Run(() => Recovery.Install(link, saved, bytes, large, ReportInstall)));
    }

    async Task RunInstall(Func<Task> install)
    {
        installing = true;
        Notify("");
        Records.IsExpanded = false;
        Automatic.Visibility = Handoff.Visibility = Visibility.Collapsed;
        Activity.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        Stop.IsEnabled = false;
        try
        {
            await install();
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            Present("M48,25 V54 M48,68 V70", attempted ? "写入结果未确认" : "复核未通过",
                (attempted ? "请保持供电和连接，勿改网、刷新、重启或重复提交。"
                           : "尚未发起写入。请核对设备、备份和网络。") +
                (uploaded ? "\n仅在固件上传后亲眼看到设备自动重启，才可退出核对版本。" : "") +
                "\n详情请查看下方「运行记录」。");
            Symbol.Stroke = System.Windows.Media.Brushes.Firebrick;
            Halo.Fill = System.Windows.Media.Brushes.MistyRose;
            Stop.Content = attempted ? "退出说明" : "退出助手";
            Stop.IsEnabled = true;
            Stop.Visibility = Visibility.Visible;
            return;
        }
        finally
        {
            firmware = null;
            installing = false;
            Activity.Visibility = Visibility.Collapsed;
        }
        // Recovery.Install returns only after the final write length and reboot flag match.
        completed = true;
        Records.IsExpanded = false;
        Navigate(Success);
        Log("固件写入完成。等待设备自动重启，登录后核对系统版本。");
    }

    bool ConfirmReboot()
    {
        if (!uploaded)
        {
            // No upload acknowledgement: leave the adapter untouched even on exit.
            if (MessageBox.Show(this, "未确认固件上传完成。建议保留窗口和运行记录。退出后不会恢复网卡。\n请保持供电和连接，勿重启或重复提交。仍要退出？",
                "保留现场", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
            leaveNetwork = true;
            return true;
        }
        return MessageBox.Show(this,
            (completed ? "设备已报告写入完成。" : "写入结果未确认，退出不代表成功。") +
            "\n固件上传后，是否已亲眼看到设备自动重启？\n未看到自动重启请选「否」继续等待。确认后退出，助手会尝试恢复临时设置的网卡。",
            "确认自动重启", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
