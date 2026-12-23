using System.Text;

namespace Assistant;

// One BOOTP transaction at a time. No relay, gateway, DNS or general-purpose pool.
internal sealed class Dhcp
{
    byte[]? mac, xid;
    public bool Ready { get; private set; }
    string? nextFile = Images.First;
    public bool Started => nextFile != Images.First;

    // Called only for datagrams from the leased address on the selected interface.
    public string? Request(ReadOnlySpan<byte> packet)
    {
        // BootAsync reads again only after a successful transfer. Ignore queued duplicate RRQs.
        if (!Ready || nextFile == null || Tftp.ReadRequest(packet) != nextFile) return null;
        string file = nextFile;
        nextFile = file == Images.First ? Images.Second : null;
        return file;
    }

    public byte[]? Reply(ReadOnlySpan<byte> p)
    {
        if (Started || p.Length is < 244 or > 1472 || p[0] != 1 || p[1] != 1 || p[2] != 6 || p[3] != 0 ||
            p[12..28].IndexOfAnyExcept((byte)0) >= 0 || (p[28] & 1) != 0 ||
            p[28..34].IndexOfAnyExcept((byte)0) < 0 || (mac != null && !p[28..34].SequenceEqual(mac)) ||
            !p[236..240].SequenceEqual(new byte[] { 99, 130, 83, 99 })) return null;

        byte[] peer = Link.Peer.GetAddressBytes(), server = Link.Boot.GetAddressBytes();
        int type = 0;
        bool end = false, requested = false, selected = false;
        for (int i = 240; i < p.Length;)
        {
            int tag = p[i++];
            if (tag == 255) { end = true; break; }
            if (tag == 0) continue;
            if (i == p.Length) return null;
            int length = p[i++];
            if (i + length > p.Length) return null;
            var value = p.Slice(i, length);
            i += length;
            switch (tag)
            {
                case 53:
                    if (type != 0 || length != 1 || value[0] is not (1 or 3)) return null;
                    type = value[0];
                    break;
                case 50:
                    if (requested || !value.SequenceEqual(peer)) return null;
                    requested = true;
                    break;
                case 54:
                    if (selected || !value.SequenceEqual(server)) return null;
                    selected = true;
                    break;
                case 52: case 82: return null;
            }
        }
        if (!end || type == 0) return null;
        if (type == 1)
        {
            mac ??= p[28..34].ToArray();
            if (xid == null || !p[4..8].SequenceEqual(xid))
            {
                Ready = false;
                xid = p[4..8].ToArray();
            }
        }
        else if (!requested || xid == null || !p[4..8].SequenceEqual(xid)) return null;
        else Ready = true;

        var result = new byte[332];
        p[..12].CopyTo(result);
        result[0] = 2;
        result[10] = 0x80;
        peer.CopyTo(result, 16);
        server.CopyTo(result, 20);
        p[28..34].CopyTo(result.AsSpan(28));
        Encoding.ASCII.GetBytes(Images.First).CopyTo(result, 108);
        p[236..240].CopyTo(result.AsSpan(236));
        byte[] host = Encoding.ASCII.GetBytes(Link.Boot.ToString());
        byte[] options = [53, 1, (byte)(type == 1 ? 2 : 5), 54, 4, ..server, 1, 4, 255, 255, 0, 0,
            51, 4, 0, 0, 2, 88, 43, 5, .."askey"u8, 66, (byte)host.Length, ..host, 255];
        options.CopyTo(result, 240);
        return result;
    }
}
