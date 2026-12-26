using System.Windows;

namespace Assistant;

public partial class Wizard
{
    Recovery.Plan Selection => KeepBoot.IsChecked == true ? Recovery.Plan.SystemOnly
        : Expanded.IsChecked == true ? Recovery.Plan.Large : Recovery.Plan.Mainline;

    static string Compatibility(Images.Contents info, bool large)
    {
        if (!info.Accepts(large)) return "固件布局声明或容量与目标分区不符，请更换固件。";
        if (info.Layout != Images.Mark.Unspecified) return "";
        string target = large ? "大分区（升级写入 kernel）" : "默认布局（升级写入 0:HLOS）";
        return $"固件未声明布局。请向发布者确认支持{target}，未确认前请勿写入。";
    }

    void UpdateImpact()
    {
        bool keep = Selection == Recovery.Plan.SystemOnly;
        Write.Content = keep ? "重装系统" : "完整安装";
        if (backup is not { } saved || firmware is not { } package) return;
        bool large = Recovery.TargetLarge(Selection, saved.Device);
        Write.IsEnabled = package.Info.Accepts(large);
        string warning = Compatibility(package.Info, large);
        FirmwareHint.Text = warning;
        FirmwareHint.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Impact.Text = keep ? "保留 Web U-Boot、启动设置和分区表。" :
            (saved.Device.Factory is "gap" or "compact" ? "复制第 25 分区到空闲区，补建第 26 分区。" : "") +
            (saved.Device.Factory == "" && large == saved.Device.Large ? "保留分区表。" : "重建分区表，第 27 分区起的数据将丢失。") +
            $"更新 Web U-Boot（第 {(large ? 27 : 40)} 分区）和启动设置。" +
            ((saved.Device.Large || saved.Device.Factory != "") && !large ? "覆盖第 25 分区的旧内核，不恢复原厂系统和数据。" : "");
    }

    void ReportInstall(Recovery.Phase phase) => Dispatcher.Invoke(() =>
    {
        attempted |= phase is Recovery.Phase.UploadAndWrite or Recovery.Phase.Repartition;
        writeRequestConfirmed |= phase == Recovery.Phase.AwaitWrite;
        string text = phase switch
        {
            Recovery.Phase.Check => "正在复核安装条件",
            Recovery.Phase.Repartition => "正在安装 Web U-Boot",
            Recovery.Phase.Confirm => "正在核对分区与写入权限",
            Recovery.Phase.Prepare => "正在准备接收固件",
            Recovery.Phase.Upload or Recovery.Phase.UploadAndWrite => "正在上传固件",
            Recovery.Phase.AwaitWrite => "正在确认写入结果",
            _ => throw new InvalidOperationException()
        };
        Present(Press, text, "勿断电、拔线、重启或退出助手。");
        Log(text);
    });

    async void InstallNow(object sender, RoutedEventArgs e)
    {
        if (installing || attempted || done == null || done.Task.IsCompleted ||
            backup is not { } saved || current is not { } link || firmware is not { } package ||
            InstallOptions.Visibility != Visibility.Visible) return;
        var plan = Selection;
        bool large = Recovery.TargetLarge(plan, saved.Device);
        if (!package.Info.Accepts(large)) return;
        string warning = Compatibility(package.Info, large);
        string action = plan == Recovery.Plan.SystemOnly ? "仅重装系统" : "完整安装";
        if (MessageBox.Show(this,
            $"SBE1V1K · {(large ? "大分区" : "默认布局")}\n{imageName}\n\n" +
            $"{InstallHint.Text}备份不能保证整机还原。\n{Impact.Text}\n\n" +
            (package.Pin == null ? "来源未验证，请核对发布者提供的 SHA-256。\n" : "") +
            (warning.Length == 0 ? "" : warning + "\n") +
            $"底层引导已更换或不明时，请选「否」。\n\n确认{action}？", "确认写入", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunInstall(() => Task.Run(() => Recovery.Install(link, saved, package, plan, ReportInstall)));
    }

    async Task RunInstall(Func<Task> install)
    {
        installing = true;
        Notify("");
        Records.IsExpanded = false;
        InstallOptions.Visibility = ShowBackup.Visibility = Visibility.Collapsed;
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
            bool refused = ex is Recovery.Refused;
            writeFailed = ex is Recovery.WriteFailed;
            if (refused) attempted = writeRequestConfirmed = false;
            if (writeFailed)
                Present("M48,25 V54 M48,68 V70", "设备报告写入失败",
                    "保持供电和连接，勿改网、重启或重复提交。\n请保留窗口、备份和运行记录，联系维护者。");
            else Present("M48,25 V54 M48,68 V70", attempted ? "写入结果未确认" : refused ? "设备已拒绝，未写入" : "尚未发起写入",
                (attempted ? "保持供电和连接，勿改网、重启或重复提交。"
                           : "可退出助手。请核对网卡、设备、备份和固件。") +
                (writeRequestConfirmed ? "\n设备已确认最终写入请求，亲眼看到设备自动重启才可退出核对版本。"
                    : attempted ? "\n未确认最终写入请求，请保留窗口。" : "") +
                "\n详见「运行记录」。");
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
        if (writeFailed || !writeRequestConfirmed)
        {
            string reason = writeFailed ? "设备报告写入失败。" : "未确认最终写入请求。";
            return MessageBox.Show(this, reason + "请保留窗口、备份和运行记录。\n保持供电和连接，勿改网、重启或重复提交。\n\n仍要退出？",
                "保留现场", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        return MessageBox.Show(this,
            (completed ? "设备已报告写入完成。" : "写入结果未确认，退出不代表成功。") +
            "\n设备确认最终写入请求后，是否已亲眼看到设备自动重启？\n未看到请选「否」继续等待。\n选「是」退出后，请手动将有线网卡改为自动获取 IP 和 DNS。",
            "确认自动重启", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
