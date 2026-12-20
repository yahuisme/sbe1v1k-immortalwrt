using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Assistant;

internal sealed record Link(string Id, int Index, string Label)
{
    public static readonly IPAddress Boot = IPAddress.Parse("172.16.252.252");
    public static readonly IPAddress Peer = IPAddress.Parse("172.16.252.10");
    public static readonly IPAddress Web = IPAddress.Parse("192.168.255.2");

    static bool Ethernet(NetworkInterface n) => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet &&
        n.Supports(NetworkInterfaceComponent.IPv4) && n.GetPhysicalAddress().GetAddressBytes().Length == 6;

    public static IEnumerable<Link> List() => NetworkInterface.GetAllNetworkInterfaces().Where(Ethernet)
        .Select(n => new Link(n.Id, n.GetIPProperties().GetIPv4Properties().Index,
            $"{n.Name}  ·  {n.Description}  ·  {n.GetPhysicalAddress()}"));

    // Physical cabling cannot be inferred. Require explicit confirmation in addition to isolation.
    public bool Inspect(IPAddress required, bool allowDown = false)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();
        var nic = all.SingleOrDefault(n => n.Id == Id && Ethernet(n));
        if (nic == null || (!allowDown && nic.OperationalStatus != OperationalStatus.Up))
            throw new IOException("请确认所选专用网卡和 LAN1 链路。");
        if (all.Any(n => n.Id != Id && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                         n.OperationalStatus == OperationalStatus.Up))
            throw new IOException("请断开其他网络（含 Wi-Fi、VPN 和虚拟网卡）。");
        var props = nic.GetIPProperties();
        var ip = props.GetIPv4Properties();
        var addresses = props.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (ip.Index != Index || ip.IsDhcpEnabled || ip.IsForwardingEnabled || props.GatewayAddresses.Count != 0 ||
            addresses.Any(x => !(x.Address.Equals(Boot) && x.PrefixLength == 16 || x.Address.Equals(Web) && x.PrefixLength == 24)) ||
            !addresses.Any(x => x.Address.Equals(required) && (allowDown || x.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)))
            throw new IOException($"网卡不符合隔离要求：请手动设置 {required}/{(required.Equals(Boot) ? 16 : 24)}，不设网关，关闭共享和转发。仅允许向导列出的两个地址。");
        return addresses.Any(x => x.Address.Equals(Web));
    }

    public void Check(IPAddress address) => Inspect(address);

    public async Task WaitReady(IPAddress address, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            try { Check(address); return; }
            catch (IOException) when (i < 59) { await Task.Delay(500, token); }
        }
    }

    public Socket Udp(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.ExclusiveAddressUse = true;
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            // Windows IP_UNICAST_IF takes the interface index in network byte order.
            s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(Index));
            s.EnableBroadcast = port == 67;
            s.Bind(new IPEndPoint(port == 67 ? IPAddress.Any : Boot, port));
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    // A separate elevated process owns exactly one nonpersistent IP Helper address.
    // No saved commands, registry/network profile writes or deletion by address alone.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint AddIPAddress(uint address, uint mask, int index, out uint context, out uint instance);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint DeleteIPAddress(uint context);

    public static int HoldAlias(string[] args)
    {
        if (args.Length != 4 || args[0] != "--web-alias" || !int.TryParse(args[2], out int pid) ||
            !Guid.TryParseExact(args[3], "N", out _)) return 1;
        using var owner = Process.GetProcessById(pid);
        using var stop = EventWaitHandle.OpenExisting(@"Local\SBE1V1K-" + args[3]);
        var link = List().Single(n => n.Id == args[1]);
        if (link.Inspect(Boot) || owner.HasExited || stop.WaitOne(0)) return 1;
        uint result = AddIPAddress(BitConverter.ToUInt32(Web.GetAddressBytes()), 0x00ffffff, link.Index, out uint context, out _);
        if (result != 0) return (int)result;
        try
        {
            while (!owner.HasExited && !stop.WaitOne(500)) { }
        }
        finally
        {
            result = DeleteIPAddress(context);
        }
        return (int)result;
    }

    public async Task WithWebAsync(bool resume, Func<Task> work, Action<string> log, CancellationToken token)
    {
        if (resume || Inspect(Boot))
        {
            Check(Web);
            await work();
            return;
        }
        token.ThrowIfCancellationRequested();
        string key = Guid.NewGuid().ToString("N");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SBE1V1K-" + key);
        log("需要授权临时添加 192.168.255.2/24。也可取消，手动配置后选择「仅备份」。");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas",
            ArgumentList = { "--web-alias", Id, Environment.ProcessId.ToString(), key } };
        using var helper = Process.Start(start) ?? throw new IOException("无法启动临时地址助手");
        try
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(500, token);
                if (helper.HasExited) throw new Win32Exception(helper.ExitCode, "无法添加临时地址，请手动配置后仅备份。");
                try { Check(Web); break; }
                catch (IOException) when (i < 39) { }
            }
            log("已临时添加 192.168.255.2/24；结束时移除。");
            await work();
        }
        finally
        {
            stop.Set();
            bool removed = helper.WaitForExit(5000) && helper.ExitCode == 0;
            try { removed = removed && !Inspect(Boot, true); }
            catch (Exception) { removed = false; }
            if (!removed)
                log("未确认临时地址已清除。请检查专用网卡，必要时重启电脑清理临时地址。");
            else log("已移除临时地址。请自行还原手动设置的地址。");
        }
    }
}
