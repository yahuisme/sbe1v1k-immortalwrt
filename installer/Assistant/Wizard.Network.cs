using System.Windows;

namespace Assistant;

public partial class Wizard
{
    AdapterLease? temporary;
    bool changingAddress, leaveNetwork;

    async void ConfigureLink(object sender, RoutedEventArgs e)
    {
        if (changingAddress || active != null || temporary != null || Adapters.SelectedItem is not Link link ||
            !AdapterLease.CanConfigure(link)) return;
        if (MessageBox.Show(this, $"{link.Label}\n\n确认仅直连已断电的 SBE1V1K，原设置为自动获取 IP，无备用配置。\n" +
            "电脑 IPv4：172.16.252.252\n子网掩码：255.255.0.0\n\n仅需一次授权。正常退出时尝试恢复自动获取 IP，无需再次授权。",
            "临时配置专用网卡", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        changingAddress = true;
        Connection.IsEnabled = false;
        Confirmed.IsChecked = false;
        try
        {
            temporary = await AdapterLease.Open(link);
            Configure.Visibility = Visibility.Collapsed;
            CheckNetwork(link);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            NetworkResult("已取消授权。可重新授权或手动设置 IPv4。");
        }
        catch (Exception ex)
        {
            NetworkResult("临时配置未确认。请检查并按需手动恢复自动获取 IP。" + ex.Message);
        }
        finally { changingAddress = false; Connection.IsEnabled = true; }
    }

    async Task FinishAddress(AdapterLease lease)
    {
        changingAddress = true;
        IsEnabled = false;
        try { await lease.Finish(!leaveNetwork); }
        catch (Exception ex)
        {
            if (leaveNetwork) return;
            MessageBox.Show(this, "无法确认自动恢复。请手动将该网卡的 IPv4 改回自动获取。\n" + lease.Adapter.Label + "\n" + ex.Message,
                "核对网络设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { changingAddress = false; }
    }
}
