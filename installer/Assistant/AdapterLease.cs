using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Assistant;

internal interface IAdapterLease
{
    Link Adapter { get; }
    Task Finish(bool restore);
}

// The ordinary wizard owns this connection for one session. The elevated mode
// has no UI, firmware access, script interpreter or generic command interface.
internal sealed class AdapterLease : IAdapterLease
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
        if (!Guid.TryParse(link.Id, out var id) || Environment.ProcessPath is not string exe)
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

    internal enum RestoreIssue { Session = 1, Offline, Changed, Command, Verify, Read }
    sealed class RestoreFailure(RestoreIssue issue) : IOException
    {
        public RestoreIssue Issue { get; } = issue;
    }

    internal static UiText RestoreMessage(Exception error) => (error as RestoreFailure)?.Issue switch
    {
        RestoreIssue.Offline => new UiText("网卡还未就绪，未更改设置。", "Adapter not ready. No settings changed."),
        RestoreIssue.Changed => new UiText("无法确认原网卡或临时 IP，未更改设置。", "Could not verify the adapter or temporary IP. No settings changed."),
        RestoreIssue.Read => new UiText("无法读取网卡配置，未更改设置。", "Could not read the adapter settings. No settings changed."),
        RestoreIssue.Command => new UiText("Windows 未能完成 DHCP 设置。", "Windows could not complete DHCP setup."),
        RestoreIssue.Verify => new UiText("已执行恢复，但未能确认 DHCP 已启用。", "Restore command completed, but DHCP could not be verified."),
        _ => new UiText("未收到网卡配置进程的确认。", "No confirmation from the network helper.")
    };

    public async Task Finish(bool restore)
    {
        using (pipe)
        using (worker)
        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await pipe.WriteAsync(new byte[] { restore ? Restore : Keep }, wait.Token);
            await worker.WaitForExitAsync(wait.Token);
            if (worker.ExitCode != 0) throw new RestoreFailure((RestoreIssue)worker.ExitCode);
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
        catch (RestoreFailure) { throw; }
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
        catch (RestoreFailure ex) { return (int)ex.Issue; }
        catch (Exception) { return 1; }
    }

    // Initial setup requires a disconnected adapter. APIPA can be inactive while
    // its automatic address is still listed; verify the origins, not activity.
    internal static bool SimpleDhcp(bool dhcp, Link.IPv4[] addresses) =>
        dhcp && AutomaticSnapshot(addresses, allowLinkLocal: true);

    static bool DhcpLease(Link.IPv4 address) =>
        address.Prefix == PrefixOrigin.Dhcp && address.Suffix == SuffixOrigin.OriginDhcp;

    static bool AutomaticSnapshot(Link.IPv4[] addresses, bool allowLinkLocal, bool restoreSucceeded = false)
    {
        if (addresses.Length == 0) return true;
        if (addresses.Length != 1) return false;
        var a = addresses[0];
        // Recovery DHCP can issue the same address. Only a successful restore
        // followed by both DHCP origins can accept it, never initial setup.
        if (!restoreSucceeded && a.Address.Equals(Link.Boot)) return false;
        if (DhcpLease(a)) return true;
        // Only restoration requires active APIPA. Never infer it from 169.254 alone.
        return allowLinkLocal && a.Prefix == PrefixOrigin.WellKnown &&
            a.Suffix is (SuffixOrigin.LinkLayerAddress or SuffixOrigin.Random) &&
            a.PrefixLength == 16 && a.Address.GetAddressBytes() is [169, 254, > 0 and < 255, _];
    }

    internal static bool Owned(Link.IPv4[] addresses) => addresses is [var a] &&
        a.Address.Equals(Link.Boot) && a.PrefixLength == 16 &&
        a.Prefix == PrefixOrigin.Manual && a.Suffix == SuffixOrigin.Manual;

    internal static bool RestoreAllowed(bool attempted, bool confirmed, bool completed, bool failed) =>
        !failed && (!attempted || confirmed && completed);

    internal enum State { Other, Dhcp, Temporary, Offline }

    static int? StoredDhcp(Link link)
    {
        if (link.Index <= 0 || !Guid.TryParse(link.Id, out var id)) return null;
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{id:B}");
        return key?.GetValue("EnableDHCP") as int?;
    }

    // Restoration may run after the LAN port comes back, with a new DHCP route.
    static State InspectRestore(Link link, bool restoreSucceeded = false)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();
        var nic = all.SingleOrDefault(n => n.Id == link.Id);
        if (nic == null || nic.OperationalStatus is OperationalStatus.Unknown or OperationalStatus.Dormant
            or OperationalStatus.LowerLayerDown) return State.Offline;
        if (!Link.Ethernet(nic) || nic.GetPhysicalAddress().ToString() != link.Mac) return State.Other;
        bool down = nic.OperationalStatus == OperationalStatus.Down;
        if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Down)) return State.Other;
        var props = nic.GetIPProperties();
        var ip = props.GetIPv4Properties();
        if (ip.IsForwardingEnabled || ip.Index != link.Index) return State.Other;
        var addresses = Link.Addresses(props);
        var result = AfterChange(down, ip.IsDhcpEnabled, addresses, ip.IsAutomaticPrivateAddressingActive, restoreSucceeded);
        // Never clear a new manual gateway. During link transitions no write is possible.
        if (result == State.Temporary && !restoreSucceeded && link.HasDefaultRoute()) return State.Other;
        if (result == State.Dhcp || result == State.Temporary && !restoreSucceeded)
            return RestoreState(result, StoredDhcp(link));
        return result;
    }

    // Setup verified DHCP before netsh applied our static address. That change
    // can disable DHCP. Only the exact temporary address permits restoring it.
    internal static State RestoreState(State result, int? stored)
    {
        if (stored == 1 || stored == 0 && result == State.Temporary) return result;
        return State.Other;
    }

    internal static State AfterChange(bool down, bool dhcp, Link.IPv4[] addresses, bool autoPrivate, bool restoreSucceeded)
    {
        if (Owned(addresses)) return State.Temporary;
        // A disconnected snapshot alone cannot authorize restoration. After a successful
        // restore, verify DHCP and removal of the static address without waiting for a lease.
        if (down && !restoreSucceeded)
            return AutomaticSnapshot(addresses, allowLinkLocal: true) ? State.Offline : State.Other;
        if (!AutomaticSnapshot(addresses, autoPrivate, restoreSucceeded)) return State.Other;
        // Carrier can return before Windows republishes the adapter's IPv4 state.
        if (!restoreSucceeded && !dhcp && addresses.Length == 0) return State.Offline;
        return dhcp ? State.Dhcp : State.Other;
    }

    internal static readonly UiText Unverified = new("未确认 DHCP，请刷新或手动设置。",
        "DHCP unverified. Refresh or set IP manually.");

    internal static UiText? AutoBlock(Link link, bool dhcp, Link.IPv4[] addresses)
    {
        try { return SetupReason(StoredDhcp(link), dhcp, addresses); }
        catch { return Unverified; }
    }

    internal static UiText? SetupReason(int? stored, bool dhcp, Link.IPv4[] addresses)
    {
        if (stored == 0 && !dhcp) return new UiText("当前为固定 IP，请先记下原设置。", "Static IP. Record the original settings first.");
        if (stored != 1) return Unverified;
        if (SimpleDhcp(dhcp, addresses)) return null;
        if (addresses.Length > 1) return new UiText("有多个 IPv4 地址，请记录原设置后手动配置。", "Multiple IPv4 addresses. Record the settings before manual setup.");
        if (dhcp && addresses is [var lease] && lease.Address.Equals(Link.Boot) && DhcpLease(lease))
            return new UiText("DHCP 租约与目标 IP 相同，请手动设置。", "DHCP lease matches the target IP. Set it manually.");
        return dhcp ? new UiText("无法确认地址来源，请刷新或手动设置。", "Address source unclear. Refresh or set IP manually.") : Unverified;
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
        if (dhcp)
        {
            // Never clear an unseen or replacement configuration during reboot.
            State state;
            try { state = await WaitForRestore(InspectRestore(link), () => InspectRestore(link), () => Task.Delay(250)); }
            catch (Exception) { throw new RestoreFailure(RestoreIssue.Read); }
            if (state == State.Dhcp) return;
            if (state == State.Offline) throw new RestoreFailure(RestoreIssue.Offline);
            if (state != State.Temporary) throw new RestoreFailure(RestoreIssue.Changed);
        }
        else
        {
            // Recheck after elevation, using the same rules as the wizard.
            var (pending, enabled, addresses) = link.Check(allowDown: true);
            if (!pending || AutoBlock(link, enabled, addresses) != null)
                throw new IOException("Adapter settings changed");
        }
        string mode = dhcp ? "source=dhcp" : $"source=static address={Link.Boot} mask=255.255.0.0 gateway=none";
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            $"interface ipv4 set address name={link.Index} {mode} store=active")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        var issue = RestoreIssue.Command;
        bool started = false;
        try
        {
            using var process = Process.Start(command) ?? throw new IOException("Cannot start netsh");
            started = true;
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
                // The live address is checked before the first transfer, not while LAN1 is down.
                if (!dhcp) return;
                issue = RestoreIssue.Verify;
                for (int i = 0; i < 12; i++)
                {
                    if (InspectRestore(link, restoreSucceeded: true) == State.Dhcp) return;
                    if (i < 11) await Task.Delay(250);
                }
            }
            throw new IOException("Unverified IPv4 change");
        }
        catch when (dhcp) { throw new RestoreFailure(issue); }
        catch when (!dhcp)
        {
            // netsh can exit before the temporary address appears. Use the same
            // bounded observation and ownership checks as a normal restore.
            if (started) await SetAddress(link, true);
            throw;
        }
    }
}
