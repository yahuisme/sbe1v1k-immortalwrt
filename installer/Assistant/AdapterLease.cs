using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
        if (!CanConfigure(link) || !Guid.TryParse(link.Id, out var id) || Environment.ProcessPath is not string exe)
            throw new IOException("请重新选择专用网卡。");
        string nonce = Guid.NewGuid().ToString("N");
        var server = Listen("SBE1V1K-" + nonce);
        Process? child = null;
        try
        {
            child = Process.Start(new ProcessStartInfo(exe,
                $"--adapter-lease {Environment.ProcessId} {nonce} {id:N} {link.Index}")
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
            child?.Dispose();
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
            await channel.WriteAsync(new byte[] { Ready }, stop);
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
            if (args is not ["--adapter-lease", var owner, var key, var adapter, var index] ||
                !int.TryParse(owner, out int pid) || pid <= 0 || !Guid.TryParseExact(key, "N", out var nonce) ||
                !Guid.TryParseExact(adapter, "N", out var guid) || !int.TryParse(index, out int number) || number <= 0)
                return 1;
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            using var channel = Connect("SBE1V1K-" + nonce.ToString("N"));
            await channel.ConnectAsync(10000);
            var link = Link.List(NetworkInterface.GetAllNetworkInterfaces()).Single(a =>
                a.Index == number && Guid.TryParse(a.Id, out var current) && current == guid);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromHours(6));
            return await Serve(channel, pid, dhcp => SetAddress(link, dhcp), lifetime.Token) ? 0 : 1;
        }
        catch (Exception) { return 1; }
    }

    // No edits to persistent profiles, DNS, other interfaces, proxy or firewall.
    // Only offer the shortcut for a disconnected, isolated DHCP Ethernet adapter.
    internal static bool CanConfigure(Link link)
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces();
            if (all.Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                             n.OperationalStatus == OperationalStatus.Up)) return false;
            var nic = all.Single(n => n.Id == link.Id);
            if (link.Index <= 0 || !Link.List(all).Contains(link) || nic.OperationalStatus != OperationalStatus.Down) return false;
            var props = nic.GetIPProperties();
            var ip = props.GetIPv4Properties();
            return ip.IsDhcpEnabled && !ip.IsForwardingEnabled && props.GatewayAddresses.Count == 0 &&
                !props.UnicastAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                                                a.PrefixOrigin == PrefixOrigin.Manual);
        }
        catch (Exception) { return false; }
    }

    static async Task SetAddress(Link link, bool dhcp)
    {
        var snapshot = NetworkInterface.GetAllNetworkInterfaces();
        if (!Link.List(snapshot).Contains(link)) throw new IOException("网卡标识已变化。");
        if (dhcp) link.Check(true, snapshot);
        else if (!CanConfigure(link)) throw new IOException("网卡状态已变化，请重新检查。");
        string mode = dhcp ? "source=dhcp" : $"source=static address={Link.Boot} mask=255.255.0.0 gateway=none";
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            $"interface ipv4 set address name={link.Index} {mode} store=active")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        using var p = Process.Start(command) ?? throw new IOException("未能启动 Windows 网卡设置。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!p.HasExited) p.Kill(); // only the netsh process started for this adapter
            throw;
        }
        if (p.ExitCode != 0) throw new IOException("Windows 未应用网卡设置。");
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(250);
            var all = NetworkInterface.GetAllNetworkInterfaces();
            if (!Link.List(all).Contains(link)) break;
            if (dhcp)
            {
                var props = all.Single(n => n.Id == link.Id).GetIPProperties();
                if (props.GetIPv4Properties().IsDhcpEnabled && !props.UnicastAddresses.Any(x => x.Address.Equals(Link.Boot))) return;
            }
            else
            {
                try { link.Check(true, all); return; }
                catch (IOException) { }
            }
        }
        throw new IOException($"未核实网卡变更（Windows 返回 {p.ExitCode}）。请检查 IPv4 设置。");
    }
}
