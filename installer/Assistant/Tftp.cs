using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Assistant;

internal static class Tftp
{
    // RFC 2347 permits ignoring the option list and starting at DATA 1 (512 bytes).
    public static string? ReadRequest(ReadOnlySpan<byte> request)
    {
        if (request.Length is < 10 or > 512 || request[0] != 0 || request[1] != 1 || request[^1] != 0) return null;
        string[] fields = Encoding.ASCII.GetString(request[2..^1]).Split('\0');
        if (fields.Length < 2 || fields.Length % 2 != 0 || fields.Any(string.IsNullOrEmpty) ||
            !fields[1].Equals("octet", StringComparison.OrdinalIgnoreCase)) return null;
        return fields[0] is Images.First or Images.Second ? fields[0] : null;
    }

    public static byte[] Data(byte[] image, int block)
    {
        int offset = (block - 1) * 512;
        byte[] data = new byte[4 + Math.Min(512, image.Length - offset)];
        data[1] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), checked((ushort)block));
        image.AsSpan(offset, data.Length - 4).CopyTo(data.AsSpan(4));
        return data;
    }

    public static bool Ack(ReadOnlySpan<byte> data, int block) =>
        data.Length == 4 && data[0] == 0 && data[1] == 4 && BinaryPrimitives.ReadUInt16BigEndian(data[2..]) == block;

    static async Task Transfer(Link link, IPEndPoint peer, byte[] image, CancellationToken token)
    {
        using var transfer = link.Udp(0);
        transfer.Connect(peer); // fixed client address and TID
        byte[] buffer = new byte[2048];
        for (int block = 1; ; block++)
        {
            var data = Data(image, block);
            for (int attempt = 0; ; attempt++)
            {
                if (attempt >= 6) throw new IOException($"TFTP 第 {block} 块未收到确认。请检查直连和入站规则。");
                await transfer.SendAsync(data.AsMemory(), SocketFlags.None, token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(1200);
                try
                {
                    int n = await transfer.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, timeout.Token);
                    if (Ack(buffer.AsSpan(0, n), block)) break;
                    if (n >= 2 && buffer[0] == 0 && buffer[1] == 5) throw new IOException("设备拒绝 TFTP 传输。");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            if (data.Length < 516) return;
        }
    }

    internal enum Cue { Ready, FirstImage, SecondImage }

    public static async Task BootAsync(Link link, byte[] first, byte[] second, Action<string> log,
        Action<Cue> prompt, CancellationToken cancel)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
        var token = lifetime.Token;
        using var tftp = link.Udp(69);
        using var dhcp = link.Udp(67);
        var lease = new Dhcp();
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        log("DHCP / TFTP 已就绪。现在按住 Reset 接通电源，看到首个文件开始发送时松开（限时 5 分钟）。");
        prompt(Cue.Ready);
        while (!lease.Ready)
        {
            var rx = await dhcp.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, any, token);
            var source = (IPEndPoint)rx.RemoteEndPoint;
            if (rx.PacketInformation.Interface != link.Index || source.Port != 68 || !source.Address.Equals(IPAddress.Any)) continue;
            if (!rx.PacketInformation.Address.Equals(IPAddress.Broadcast) && !rx.PacketInformation.Address.Equals(Link.Boot)) continue;
            var reply = lease.Reply(buffer.AsSpan(0, rx.ReceivedBytes));
            if (reply == null) continue;
            await link.WaitReady(token);
            await dhcp.SendToAsync(reply.AsMemory(), SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, 68), token);
            log(lease.Ready ? "已确认临时租约 " + Link.Peer : "已向直连设备提供地址");
        }
        bool sentFirst = false;
        while (true)
        {
            var rx = await tftp.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, any, token);
            var client = (IPEndPoint)rx.RemoteEndPoint;
            if (rx.PacketInformation.Interface != link.Index || !rx.PacketInformation.Address.Equals(Link.Boot) ||
                !client.Address.Equals(Link.Peer) || client.Port == 0) continue;
            string? file = ReadRequest(buffer.AsSpan(0, rx.ReceivedBytes));
            if (file == null || (!sentFirst && file != Images.First)) continue;
            link.Check();
            if (!sentFirst) log($"收到原厂引导请求：{client.Address} → {Link.Boot}，{file}");
            log("正在发送 " + file + (file == Images.First ? "，请松开 Reset。" : "，请再次按住 Reset，等识别到恢复页后松开。"));
            prompt(file == Images.First ? Cue.FirstImage : Cue.SecondImage);
            await Transfer(link, client, file == Images.First ? first : second, token);
            log(file + " 已收到末块确认");
            if (file == Images.Second) return;
            sentFirst = true;
        }
    }
}
