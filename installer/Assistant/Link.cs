using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Assistant;

internal sealed record Link(string Id, int Index, string Label, string Mac)
{
    public bool SameAdapter(Link other) => Id == other.Id && Index == other.Index && Mac == other.Mac;

    public static readonly IPAddress Boot = IPAddress.Parse("172.16.252.252");
    public static readonly IPAddress Peer = IPAddress.Parse("172.16.252.10");

    internal static bool Ethernet(NetworkInterface n) => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet &&
        n.Supports(NetworkInterfaceComponent.IPv4) && n.GetPhysicalAddress().GetAddressBytes().Length == 6;

    public static IEnumerable<Link> List(NetworkInterface[] all) => all.Where(Ethernet)
        .Select(n =>
        {
            string mac = n.GetPhysicalAddress().ToString();
            return new Link(n.Id, n.GetIPProperties().GetIPv4Properties().Index, $"{n.Name}  ·  {n.Description}  ·  {mac}", mac);
        });

    internal static readonly UiText OtherNetwork = new("请断开其他网络，包括 Wi-Fi 和 VPN。",
        "Disconnect other networks, including Wi-Fi and VPNs.");

    // Physical cabling cannot be inferred. Require explicit confirmation in addition to isolation.
    public (bool Pending, bool Dhcp, IPv4[] Addresses) Check(bool allowDown = false, NetworkInterface[]? snapshot = null)
    {
        var all = snapshot ?? NetworkInterface.GetAllNetworkInterfaces();
        var nic = all.SingleOrDefault(n => n.Id == Id && Ethernet(n));
        if (nic == null || (nic.OperationalStatus != OperationalStatus.Up &&
                            !(allowDown && nic.OperationalStatus == OperationalStatus.Down)))
            throw new UiText("请确认所选专用网卡和 LAN1 链路。",
                "Check the selected Ethernet adapter and LAN1 connection.").Io();
        if (all.Any(n => n.Id != Id && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                         n.OperationalStatus == OperationalStatus.Up))
            throw OtherNetwork.Io();
        var props = nic.GetIPProperties();
        var ip = props.GetIPv4Properties();
        var addresses = Addresses(props);
        if (ip.Index != Index || nic.GetPhysicalAddress().ToString() != Mac) throw new UiText("网卡已变化。",
            "The adapter has changed.").Io();
        if (ip.IsForwardingEnabled) throw new UiText("请关闭网络共享和转发。",
            "Turn off Internet sharing and IP forwarding.").Io();
        if (HasDefaultRoute())
            throw new UiText($"「{nic.Name}」仍有 IPv4 默认路由，请检查默认网关。",
                $"{nic.Name} still has a default IPv4 route. Check the default gateway.").Io();
        return (CheckAddress(nic.OperationalStatus, allowDown, ip.IsDhcpEnabled, addresses), ip.IsDhcpEnabled, addresses);
    }

    internal static IPv4[] Addresses(IPInterfaceProperties props) =>
        props.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(x => new IPv4(x.Address, x.PrefixLength, x.DuplicateAddressDetectionState,
                x.PrefixOrigin, x.SuffixOrigin)).ToArray();

    internal readonly record struct IPv4(IPAddress Address, int PrefixLength,
        DuplicateAddressDetectionState State, PrefixOrigin Prefix, SuffixOrigin Suffix);

    // With no carrier Windows may expose a previous lease, multiple addresses or none.
    // Only the live snapshot may authorize sending.
    internal static bool CheckAddress(OperationalStatus status, bool allowDown, bool dhcpEnabled, IPv4[] addresses)
    {
        if (allowDown && status == OperationalStatus.Down) return true;
        if (status != OperationalStatus.Up) throw new UiText("请检查 LAN1 链路。",
            "Check the LAN1 connection.").Io();
        static IOException AddressError(UiText text) => (text with { ShowAddress = true }).Io();
        if (addresses.Length == 0)
        {
            throw AddressError(dhcpEnabled
                ? new UiText("未检测到 IPv4，网卡显示 DHCP 已开启。请核对手动设置。", "No IPv4 address. DHCP is enabled. Check your manual settings.") :
                new UiText("未检测到 IPv4，请核对网卡设置后刷新。", "No IPv4 address. Check the adapter and click Refresh."));
        }
        if (addresses.Length != 1)
            throw AddressError(new UiText($"检测到 {addresses.Length} 个 IPv4 地址（{addresses[0].Address}、{addresses[1].Address}），请只保留目标地址。",
                $"Found {addresses.Length} IPv4 addresses ({addresses[0].Address}, {addresses[1].Address}). Keep only the target address."));
        var ip = addresses[0];
        string current = $"{ip.Address}/{ip.PrefixLength}";
        // The interface flag does not identify how this particular address was assigned.
        if (ip.Prefix == PrefixOrigin.Dhcp || ip.Suffix == SuffixOrigin.OriginDhcp)
            throw AddressError(new UiText($"当前地址 {current} 由 DHCP 分配，需手动设置。",
                $"DHCP assigned {current}. A manual address is required."));
        if (!ip.Address.Equals(Boot) || ip.PrefixLength != 16)
            throw AddressError(new UiText($"当前地址为 {current}，请核对 IPv4 和子网掩码。",
                $"Current address: {current}. Check the IPv4 address and subnet mask."));
        if (ip.Prefix != PrefixOrigin.Manual || ip.Suffix != SuffixOrigin.Manual)
            throw AddressError(new UiText($"无法确认 {current} 为手动设置，请核对网卡后刷新。",
                $"Cannot verify that {current} was set manually. Check the adapter and click Refresh."));
        if (ip.State != DuplicateAddressDetectionState.Preferred)
            throw (ip.State == DuplicateAddressDetectionState.Duplicate
                ? new UiText($"地址 {current} 冲突，请检查直连设备。", $"Address conflict: {current}. Check the connected device.") : new UiText($"地址 {current} 尚未就绪，请稍后刷新。", $"Address {current} is not ready. Click Refresh in a moment.")).Io();
        return false;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetIpForwardTable([Out] uint[] table, ref uint bytes, bool order);

    // GetIpForwardTable returns only active IPv4 routes. Never infer a default
    // from the number of gateway records in GetAdaptersAddresses.
    internal bool HasDefaultRoute()
    {
        uint bytes = 4096;
        for (int i = 0; i < 3 && bytes is > 0 and <= 16777216; i++)
        {
            var table = new uint[(bytes + 3) / 4];
            uint code = GetIpForwardTable(table, ref bytes, false);
            if (code == 122) continue; // ERROR_INSUFFICIENT_BUFFER: retry with the returned size
            if (code == 232) return false; // ERROR_NO_DATA: empty table
            if (code != 0) throw new UiText($"无法读取 IPv4 路由表（Windows 错误 {code}）。",
                $"Cannot read IPv4 routes (Windows error {code}).").Io();
            return HasDefaultRoute(table);
        }
        throw new UiText("无法完整读取 IPv4 路由表。",
            "Could not read all IPv4 routes.").Io();
    }

    internal bool HasDefaultRoute(ReadOnlySpan<uint> table)
    {
        // MIB_IPFORWARDTABLE: DWORD count, then 14 DWORDs per MIB_IPFORWARDROW.
        const int stride = 14;
        if (Index <= 0 || table.IsEmpty || table[0] > (table.Length - 1) / stride)
            throw new UiText("无法核实网卡的 IPv4 路由。",
                "Cannot verify the adapter’s IPv4 routes.").Io();
        for (int row = 0, offset = 1; row < table[0]; row++, offset += stride)
            if (table[offset + 4] == Index && table[offset] == 0 && table[offset + 1] == 0) return true;
        return false;
    }

    public async Task WaitReady(CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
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
            // Listeners start before power-on; only the transfer socket needs a local source address.
            s.Bind(new IPEndPoint(port == 0 ? Boot : IPAddress.Any, port));
            return s;
        }
        catch (SocketException ex) when (port != 0 && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            s.Dispose();
            throw new UiText($"无法使用 UDP {port}，请检查端口占用或系统限制。",
                $"UDP port {port} unavailable. Check for conflicts or system restrictions.").Io(ex);
        }
        catch { s.Dispose(); throw; }
    }
}
