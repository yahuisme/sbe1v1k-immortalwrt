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

    // A send owns one deadline. Repeated ACKs must neither resend DATA nor extend the wait.
    internal static async Task<bool> Transfer(byte[] image, byte[] buffer,
        Func<byte[], CancellationToken, ValueTask<int>> send,
        Func<CancellationToken, ValueTask<int?>> receive, CancellationToken token)
    {
        for (int block = 1; ; block++)
        {
            var data = Data(image, block);
            bool last = data.Length < 516, onlyTimeouts = true, confirmed = false;
            for (int attempt = 0; !confirmed; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (attempt == 6)
                {
                    // A missing final ACK is not success. Require the next RRQ or the paired page.
                    if (last && onlyTimeouts) return false;
                    throw new UiText($"TFTP 第 {block} 块未收到确认。请检查直连和入站规则。",
                        $"No acknowledgment for TFTP block {block}. Check the direct connection and inbound firewall rules.").Io();
                }
                if (await send(data, token) != data.Length) throw new UiText("TFTP 数据块发送不完整。",
                    "Incomplete TFTP block sent.").Io();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(1200);
                try
                {
                    while (!timeout.IsCancellationRequested && await receive(timeout.Token) is int n)
                    {
                        token.ThrowIfCancellationRequested();
                        // An ACK queued behind the previous block's retransmission
                        // is not a reply to this DATA. Keep the original deadline.
                        if (attempt == 0 && block > 1 && Ack(buffer.AsSpan(0, n), block - 1)) continue;
                        onlyTimeouts = false;
                        confirmed = Ack(buffer.AsSpan(0, n), block);
                        if (confirmed) break;
                        if (n >= 2 && buffer[0] == 0 && buffer[1] == 5) throw new UiText("设备拒绝 TFTP 传输。",
                            "The device rejected the TFTP transfer.").Io();
                    }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    continue;
                }
                token.ThrowIfCancellationRequested();
            }
            if (last) return true;
        }
    }

    internal enum Cue { Ready, FirstImage, SecondImage }

    public static async Task BootAsync(Link link, byte[] first, byte[] second, Action<UiText> log,
        Action<Cue> prompt, CancellationToken cancel)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        using var tftp = link.Udp(69);
        using var dhcp = link.Udp(67);
        var session = new Dhcp();
        var readers = new List<Socket>(2);
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        long nextCheck = 0;
        token.ThrowIfCancellationRequested();
        log(new UiText("DHCP / TFTP 已就绪。引导传输限时 5 分钟。", "DHCP / TFTP ready. Boot transfer timeout: 5 minutes."));
        token.ThrowIfCancellationRequested();
        prompt(Cue.Ready);
        while (true)
        {
            // One reader on the worker thread: no outstanding DHCP receive after the first RRQ.
            token.ThrowIfCancellationRequested();
            // A missing DHCP request must not hide an invalid live address for five minutes.
            if (!session.Started && Environment.TickCount64 >= nextCheck)
            {
                try { link.Check(allowDown: true); }
                catch (IOException) { await link.WaitReady(token); }
                nextCheck = Environment.TickCount64 + 500;
            }
            readers.Clear();
            readers.Add(tftp);
            if (!session.Started) readers.Add(dhcp);
            Socket.Select(readers, null, null, 100_000);
            if (readers.Count == 0) continue;
            var socket = readers[0];
            var rx = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, any, token);
            var client = (IPEndPoint)rx.RemoteEndPoint;
            if (rx.PacketInformation.Interface != link.Index) continue;
            var destination = rx.PacketInformation.Address;
            if (socket == dhcp)
            {
                if (client.Port != 68 || !client.Address.Equals(IPAddress.Any) ||
                    (!destination.Equals(IPAddress.Broadcast) && !destination.Equals(Link.Boot))) continue;
                var reply = session.Reply(buffer.AsSpan(0, rx.ReceivedBytes));
                if (reply == null) continue;
                await link.WaitReady(token);
                await dhcp.SendToAsync(reply.AsMemory(), SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, 68), token);
                log(session.Ready ? new UiText("已发送临时租约确认：", "Temporary lease acknowledged: ") + Link.Peer.ToString() : new UiText("已向直连设备提供地址", "Address offered to the connected device."));
                continue;
            }
            if (!destination.Equals(Link.Boot) || !client.Address.Equals(Link.Peer) || client.Port == 0) continue;
            string? file = session.Request(buffer.AsSpan(0, rx.ReceivedBytes));
            if (file == null) continue;
            link.Check();
            if (file == Images.First)
            {
                dhcp.Dispose();
                log(new UiText($"收到原厂引导请求：{client.Address} → {Link.Boot}，{file}", $"Stock boot request: {client.Address} → {Link.Boot}, {file}"));
            }
            log(new UiText("正在发送 ", "Sending ") + file + new UiText("，保持按住 Reset。", ". Keep holding Reset."));
            prompt(file == Images.First ? Cue.FirstImage : Cue.SecondImage);
            using var transfer = link.Udp(0);
            transfer.Connect(client); // fixed client address and TID
            bool confirmed = await Transfer(file == Images.First ? first : second, buffer,
                (data, ct) => transfer.SendAsync(data.AsMemory(), SocketFlags.None, ct),
                async ct => await transfer.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct), token);
            token.ThrowIfCancellationRequested();
            log(file + (confirmed ? new UiText(" 已收到末块确认", ": last block acknowledged.") : file == Images.First
                ? new UiText(" 末块确认超时，等待设备请求第二份引导文件。", ": final acknowledgment timed out. Waiting for the second file request.") : new UiText(" 末块确认超时，仅尝试只读识别恢复页。", ": final acknowledgment timed out. Checking for recovery in read-only mode.")));
            if (file == Images.Second) return;
        }
    }
}