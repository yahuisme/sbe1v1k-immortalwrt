using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Assistant;

// The ordinary wizard owns this connection for one session. The elevated mode
// has no UI, firmware access, script interpreter or generic command interface.
internal sealed class AdapterLease
{
    internal const byte Start = 1, Restore = 2, Keep = 3;
    const byte Ready = 4;
    readonly NamedPipeServerStream pipe;
    readonly Process worker;
    public Link Adapter { get; }

    AdapterLease(Link link, NamedPipeServerStream server, Process process) =>
        (Adapter, pipe, worker) = (link, server, process);

    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static NamedPipeServerStream Listen(string name) => new(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    internal static NamedPipeClientStream Connect(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    internal static bool IsWorker(NamedPipeServerStream server, int pid) =>
        GetNamedPipeClientProcessId(server.SafePipeHandle, out uint peer) && peer == pid;

    static async Task<byte> Receive(Stream channel, CancellationToken token)
    {
        byte[] one = new byte[1];
        await channel.ReadExactlyAsync(one, token);
        return one[0];
    }

    internal static async Task ExpectReady(Stream channel, CancellationToken token)
    {
        if (await Receive(channel, token) != Ready) throw new IOException("临时配置未确认。");
    }

    public static async Task<AdapterLease> Open(Link link)
    {
        if (AutoBlock(link) != null || !Guid.TryParse(link.Id, out var id) || Environment.ProcessPath is not string exe)
            throw new IOException("请重新选择专用网卡。");
        string nonce = Guid.NewGuid().ToString("N");
        var server = Listen("SBE1V1K-" + nonce);
        Process? child = null;
        try
        {
            child = Process.Start(new ProcessStartInfo(exe,
                $"--adapter-lease {Environment.ProcessId} {nonce} {id:N} {link.Index} {link.Mac}")
                { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory })
                ?? throw new IOException("未能启动网卡配置进程。");
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var connected = server.WaitForConnectionAsync(wait.Token);
            if (await Task.WhenAny(connected, child.WaitForExitAsync(wait.Token)) != connected)
                throw new IOException("未连接到同一用户的配置进程，请手动设置 IPv4。");
            await connected;
            if (!IsWorker(server, child.Id) || child.HasExited) throw new IOException("配置进程不匹配。");
            await server.WriteAsync(new byte[] { Start }, wait.Token);
            await ExpectReady(server, wait.Token);
            return new AdapterLease(link, server, child);
        }
        catch
        {
            server.Dispose();
            if (child != null)
            {
                using (child)
                using (var drain = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    try { await child.WaitForExitAsync(drain.Token); } catch (OperationCanceledException) { }
            }
            throw;
        }
    }

    public async Task Finish(bool restore)
    {
        using (pipe)
        using (worker)
        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await pipe.WriteAsync(new byte[] { restore ? Restore : Keep }, wait.Token);
            await worker.WaitForExitAsync(wait.Token);
            if (worker.ExitCode != 0) throw new IOException("网卡状态变化或配置进程已退出。");
        }
    }

    // Only the same Windows user's original wizard may start this fixed pair of
    // operations. On disconnect or an unrecognized message never change IP again.
    internal static async Task<bool> Serve(NamedPipeClientStream channel, int owner,
        Func<bool, Task> apply, CancellationToken stop)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(channel.SafePipeHandle, out uint peer) || peer != owner) return false;
            using var parent = Process.GetProcessById(owner);
            using var self = Process.GetCurrentProcess();
            if (Environment.ProcessPath is not string exe ||
                !string.Equals(parent.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase) ||
                parent.SessionId != self.SessionId) return false;
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(stop);
            hello.CancelAfter(TimeSpan.FromSeconds(10));
            if (await Receive(channel, hello.Token) != Start || parent.HasExited) return false;
            await apply(false);
            try { await channel.WriteAsync(new byte[] { Ready }, stop); }
            catch { await apply(true); throw; }
            byte choice = await Receive(channel, stop);
            if (choice == Keep) return true;
            if (choice != Restore || parent.HasExited) return false;
            await apply(true);
            return true;
        }
        catch (Exception) { return false; }
    }

    public static async Task<int> Run(string[] args)
    {
        try
        {
            if (args is not ["--adapter-lease", var owner, var key, var adapter, var index, var mac] ||
                !int.TryParse(owner, out int pid) || pid <= 0 || !Guid.TryParseExact(key, "N", out var nonce) ||
                !Guid.TryParseExact(adapter, "N", out var guid) || !int.TryParse(index, out int number) || number <= 0)
                return 1;
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            using var channel = Connect("SBE1V1K-" + nonce.ToString("N"));
            await channel.ConnectAsync(10000);
            var link = Link.List(NetworkInterface.GetAllNetworkInterfaces()).Single(a =>
                a.Index == number && a.Mac == mac && Guid.TryParse(a.Id, out var current) && current == guid);
            return await Serve(channel, pid, dhcp => SetAddress(link, dhcp), CancellationToken.None) ? 0 : 1;
        }
        catch (Exception) { return 1; }
    }

    // Never infer DHCP just from an empty address list on a disconnected interface.
    internal static bool SimpleDhcp(bool dhcp, Link.IPv4[] addresses, bool autoPrivate = false)
    {
        return dhcp && AutomaticSnapshot(addresses, autoPrivate);
    }

    static bool AutomaticSnapshot(Link.IPv4[] addresses, bool allowLinkLocal)
    {
        if (addresses.Length == 0) return true;
        if (addresses.Length != 1) return false;
        var a = addresses[0];
        if (a.Address.Equals(Link.Boot)) return false;
        if (a.Prefix == PrefixOrigin.Dhcp && a.Suffix == SuffixOrigin.OriginDhcp) return true;
        // Eligibility and DHCP restoration require the active APIPA flag.
        return allowLinkLocal && a.Prefix == PrefixOrigin.WellKnown &&
            a.Suffix is (SuffixOrigin.LinkLayerAddress or SuffixOrigin.Random) &&
            a.PrefixLength == 16 && a.Address.GetAddressBytes() is [169, 254, > 0 and < 255, _];
    }

    internal static bool Owned(Link.IPv4[] addresses) => addresses is [var a] &&
        a.Address.Equals(Link.Boot) && a.PrefixLength == 16 &&
        a.Prefix == PrefixOrigin.Manual && a.Suffix == SuffixOrigin.Manual;

    internal static bool RestoreAllowed(bool attempted, bool confirmed, bool completed, bool failed) =>
        !failed && (!attempted || confirmed && completed);

    internal enum State { Other, Dhcp, Temporary, Offline, Static, Multiple, UnknownOrigin }

    static State Inspect(Link link, bool initial, NetworkInterface[]? snapshot = null, bool setupSucceeded = false)
    {
        var all = snapshot ?? NetworkInterface.GetAllNetworkInterfaces();
        if (!Guid.TryParse(link.Id, out var id) || link.Index <= 0 || !Link.List(all).Any(link.SameAdapter))
            return State.Other;
        var nic = all.Single(n => n.Id == link.Id);
        bool down = nic.OperationalStatus == OperationalStatus.Down;
        if (initial && (!down || all.Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            n.OperationalStatus == OperationalStatus.Up))) return State.Other;
        if (!down && nic.OperationalStatus != OperationalStatus.Up) return State.Other;
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{id:B}");
        var persisted = key?.GetValue("EnableDHCP");
        if (persisted is not (0 or 1)) return State.Other;
        var props = nic.GetIPProperties();
        var ip = props.GetIPv4Properties();
        var addresses = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => new Link.IPv4(a.Address, a.PrefixLength, a.DuplicateAddressDetectionState,
                a.PrefixOrigin, a.SuffixOrigin)).ToArray();
        if (ip.IsForwardingEnabled || ip.Index != link.Index) return State.Other;
        if (persisted is 0) return initial && !ip.IsDhcpEnabled ? State.Static : State.Other;
        if (initial)
        {
            if (SimpleDhcp(ip.IsDhcpEnabled, addresses, ip.IsAutomaticPrivateAddressingActive))
                return link.HasDefaultRoute() ? State.Other : State.Dhcp;
            return addresses.Length > 1 ? State.Multiple : ip.IsDhcpEnabled ? State.UnknownOrigin : State.Other;
        }
        var result = AfterChange(down, ip.IsDhcpEnabled, addresses, ip.IsAutomaticPrivateAddressingActive, setupSucceeded);
        if (!setupSucceeded && result == State.Dhcp) return State.Dhcp;
        return link.HasDefaultRoute() ? State.Other : result;
    }

    internal static State AfterChange(bool down, bool dhcp, Link.IPv4[] addresses, bool autoPrivate, bool setupSucceeded)
    {
        if (Owned(addresses)) return State.Temporary;
        // With no carrier, a cached DHCP flag is not evidence of restoration.
        // APIPA may stop before its address disappears after static setup.
        // Only successful setup accepts Offline; restore waits for evidence.
        if (down && AutomaticSnapshot(addresses, allowLinkLocal: setupSucceeded || autoPrivate)) return State.Offline;
        return SimpleDhcp(dhcp, addresses, autoPrivate) ? State.Dhcp : State.Other;
    }

    internal static readonly UiText Unverified = new("未确认 DHCP，请刷新或手动设置。",
        "DHCP unverified. Refresh or set IP manually.");

    internal static UiText? AutoBlock(Link link, NetworkInterface[]? snapshot = null)
    {
        try
        {
            return Inspect(link, true, snapshot) switch
            {
                State.Dhcp => null,
                State.Static => new UiText("当前为固定 IP，请手动设置。", "Static IP. Set IP manually."),
                State.Multiple => new UiText("有多个 IPv4 地址，请手动设置。", "Multiple IPv4 addresses. Set IP manually."),
                State.UnknownOrigin => new UiText("无法确认地址来源，请刷新或手动设置。", "Address source unclear. Refresh or set IP manually."),
                _ => Unverified
            };
        }
        catch { return Unverified; }
    }

    // Allow a rebooting LAN port to return. Only observe, never retry a write.
    internal static async Task<State> WaitForRestore(State state, Func<State> inspect, Func<Task> pause)
    {
        for (int i = 0; i < 32 && state == State.Offline; i++)
        {
            await pause();
            state = inspect();
        }
        return state;
    }

    static async Task SetAddress(Link link, bool dhcp)
    {
        var state = Inspect(link, !dhcp);
        // At reboot Windows may briefly hide the IP. Wait for positive evidence,
        // never clear an unseen address or a replacement configuration.
        if (dhcp)
        {
            state = await WaitForRestore(state, () => Inspect(link, false), () => Task.Delay(250));
            if (state == State.Dhcp) return;
        }
        if (dhcp ? state != State.Temporary : state != State.Dhcp)
            throw new IOException("Adapter settings changed");
        string mode = dhcp ? "source=dhcp" : $"source=static address={Link.Boot} mask=255.255.0.0 gateway=none";
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            $"interface ipv4 set address name={link.Index} {mode} store=active")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        using var process = Process.Start(command) ?? throw new IOException("Cannot start netsh");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode == 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(250);
                    state = Inspect(link, false, setupSucceeded: !dhcp);
                    if (dhcp ? state == State.Dhcp : state is State.Temporary or State.Offline) return;
                }
            }
            throw new IOException("Unverified IPv4 change");
        }
        catch when (!dhcp)
        {
            // Setup hasn't reported readiness, so no flash can have started.
            if (Inspect(link, false) == State.Temporary) await SetAddress(link, true);
            throw;
        }
    }
}
