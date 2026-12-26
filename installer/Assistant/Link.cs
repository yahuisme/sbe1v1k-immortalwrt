using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Assistant;

internal sealed record Link(string Id, int Index, string Label, string Mac)
{
    public bool SameAdapter(Link other) => Id == other.Id && Index == other.Index && Mac == other.Mac;

    public static readonly IPAddress Boot = IPAddress.Parse("172.16.252.252");
    public static readonly IPAddress Peer = IPAddress.Parse("172.16.252.10");

    static bool Ethernet(NetworkInterface n) => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet &&
        n.Supports(NetworkInterfaceComponent.IPv4) && n.GetPhysicalAddress().GetAddressBytes().Length == 6;

    public static IEnumerable<Link> List(NetworkInterface[] all) => all.Where(Ethernet)
        .Select(n =>
        {
            string mac = n.GetPhysicalAddress().ToString();
            return new Link(n.Id, n.GetIPProperties().GetIPv4Properties().Index, $"{n.Name}  ·  {n.Description}  ·  {mac}", mac);
        });

    // Physical cabling cannot be inferred. Require explicit confirmation in addition to isolation.
    public void Check(bool allowDown = false, NetworkInterface[]? snapshot = null)
    {
        var all = snapshot ?? NetworkInterface.GetAllNetworkInterfaces();
        var nic = all.SingleOrDefault(n => n.Id == Id && Ethernet(n));
        if (nic == null || (!allowDown && nic.OperationalStatus != OperationalStatus.Up))
            throw new IOException("请确认所选专用网卡和 LAN1 链路。");
        if (all.Any(n => n.Id != Id && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                         n.OperationalStatus == OperationalStatus.Up))
            throw new IOException("请断开其他网络（含 Wi-Fi、VPN 和虚拟网卡）。");
        var props = nic.GetIPProperties();
        var ip = props.GetIPv4Properties();
        var addresses = props.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (ip.Index != Index || nic.GetPhysicalAddress().ToString() != Mac) throw new IOException("网卡已变化。");
        if (ip.IsForwardingEnabled) throw new IOException("请关闭网络共享和转发。");
        if (ip.IsDhcpEnabled) throw new IOException("请改用静态 IPv4。");
        if (props.GatewayAddresses.Count != 0) throw new IOException("请清空直连网卡的默认网关。");
        if (addresses.Length != 1 || !addresses[0].Address.Equals(Boot) || addresses[0].PrefixLength != 16)
            throw new IOException($"请仅保留 {Boot}，子网掩码设为 255.255.0.0。");
        if (!allowDown && addresses[0].DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred)
            throw new IOException("IPv4 地址尚不可用。请检查地址冲突和 LAN1 链路。");
    }

    public async Task WaitReady(CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            try { Check(); return; }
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
}
