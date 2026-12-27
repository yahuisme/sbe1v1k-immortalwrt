using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Assistant;

internal static class Images
{
    public const string First = "rtq7300t_boot_auto_upgrade_fw.img";
    public const string Second = "initramfs.itb";
    public const string Original = "sbe1v1k-chainloader.itb";

    public static void Verify(string name, byte[] data)
    {
        string expected = name switch
        {
            First => BootPins.FirstSha,
            Second => BootPins.SecondSha,
            _ => throw new UiText("未知文件",
                "Unknown file.").Invalid()
        };
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new UiText(name + " SHA-256 不符，请重新解压校验通过的助手 ZIP。",
                $"{name}: SHA-256 mismatch. Verify the assistant ZIP and extract it again.").Invalid();
    }

    internal static void VerifyFirmware(byte[] bytes, string pin)
    {
        if (pin.Length != 64 || !string.Equals(pin, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new UiText("相邻固件与同版 SHA-256 不符。",
                "The adjacent firmware does not match this release’s SHA-256.").Invalid();
    }

    // Only the published basename beside the executable, never the working directory or a wildcard.
    internal static string? AdjacentFirmware(string directory)
    {
        string path = Path.Combine(directory, BootPins.FirmwareName);
        return File.Exists(path) ? path : null;
    }

    internal enum Mark { Unspecified, Mainline, Large, Dual }
    internal sealed record Contents(Mark Layout, int Kernel, int Root, int Total)
    {
        public bool Accepts(bool large) => large
            ? Layout != Mark.Mainline && Kernel <= (32 << 20) && Root <= (1024 << 20) && Total <= (1024 << 20)
            : Layout != Mark.Large && Kernel <= (7 << 20) && Root <= (122 << 20) && Total <= (129 << 20);
    }

    internal sealed record Package(byte[] Bytes, Contents Info, string? Pin = null)
    {
        public void Recheck(bool large)
        {
            if (Pin != null) VerifyFirmware(Bytes, Pin);
            if (Inspect(Bytes) != Info || !Info.Accepts(large))
                throw new UiText("固件已变更或不适用于目标布局。",
                    "The firmware has changed or does not fit the target layout.").Invalid();
        }
    }

    // Only automatic selection supplies the release directory. Never reopen the picker path for upload.
    internal static Package Firmware(string path, string? directory = null)
    {
        string? pin = null;
        if (directory != null)
        {
            string file = Path.Combine(directory, "boot", "firmware.sha256");
            if (!File.Exists(file) || new FileInfo(file).Length is < 64 or > 66)
                throw new UiText("缺少有效的同版固件校验值。",
                    "Missing or invalid firmware checksum for this release.").Invalid();
            pin = File.ReadAllText(file).TrimEnd('\r', '\n');
        }
        using var input = File.OpenRead(path);
        CheckSize(input.Length);
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (pin != null) VerifyFirmware(bytes, pin);
        return new(bytes, Inspect(bytes), pin);
    }

    static void CheckSize(long size)
    {
        if (size is < 4096 or > (1024L << 20)) throw new UiText("固件不完整或超过 1024 MiB。",
            "The firmware is incomplete or exceeds 1024 MiB.").Invalid();
    }

    // Read the four physical headers: logical tar readers may hide extensions or accept a missing end marker.
    static int Octal(ReadOnlySpan<byte> field)
    {
        while (!field.IsEmpty && field[0] == ' ') field = field[1..];
        long value = 0;
        int i = 0;
        for (; i < field.Length && field[i] is >= 48 and <= 55; i++) value = value * 8 + field[i] - '0';
        if (i == 0 || value > int.MaxValue || field[i..].ContainsAnyExcept((byte)0, (byte)' '))
            throw new UiText("tar 数值异常。",
                "Invalid numeric field in tar header.").Invalid();
        return (int)value;
    }

    internal static Contents Inspect(byte[] bytes)
    {
        CheckSize(bytes.Length);
        int offset = 0;
        ReadOnlySpan<byte> Member(string name, int min, int max)
        {
            if (bytes.Length - offset < 512) throw new UiText("固件文件不完整。",
                "Incomplete firmware file.").Invalid();
            var header = bytes.AsSpan(offset, 512);
            offset += 512;
            int sum = 8 * 32;
            for (int i = 0; i < 512; i++) if (i < 148 || i >= 156) sum += header[i];
            int size = Octal(header.Slice(124, 12));
            byte[] path = Encoding.ASCII.GetBytes("sysupgrade-askey_sbe1v1k/" + name);
            // Recovery checks prefix[0] even where a GNU header stores atime.
            bool gnu = header.Slice(257, 8).SequenceEqual("ustar  \0"u8);
            if (!header.StartsWith(path) || header[path.Length..100].ContainsAnyExcept((byte)0) ||
                (!gnu && (!header.Slice(257, 6).SequenceEqual("ustar\0"u8) || !header.Slice(263, 2).SequenceEqual("00"u8))) ||
                header[345] != 0 || header[(gnu ? 369 : 345)..500].ContainsAnyExcept((byte)0) ||
                sum != Octal(header.Slice(148, 8)) ||
                (name == "" ? header[156] != '5' : header[156] is not (0 or 48)) ||
                size < min || size > max || size > bytes.Length - offset)
                throw new UiText("sysupgrade tar 结构或容量不符：" + name,
                    $"Invalid sysupgrade tar structure or size: {name}").Invalid();
            var data = bytes.AsSpan(offset, size);
            offset += (size + 511) & ~511;
            return data;
        }
        Member("", 0, 0);
        var control = Member("CONTROL", 1, 256);
        Mark layout = Encoding.ASCII.GetString(control) switch
        {
            "BOARD=askey_sbe1v1k\n" => Mark.Unspecified,
            "BOARD=askey_sbe1v1k\nSBE1V1K_LAYOUT=mainline\n" => Mark.Mainline,
            "BOARD=askey_sbe1v1k\nSBE1V1K_LAYOUT=large\n" => Mark.Large,
            "BOARD=askey_sbe1v1k\nSBE1V1K_LAYOUTS=mainline,large\n" => Mark.Dual,
            _ => throw new UiText("CONTROL 板型或布局声明不符。",
                "Wrong board or layout in CONTROL.").Invalid()
        };
        var kernel = Member("kernel", 512, 32 << 20);
        uint fit = ReadUInt32BigEndian(kernel[4..]);
        if (ReadUInt32BigEndian(kernel) != 0xd00dfeed || fit < 40 || fit > kernel.Length)
            throw new UiText("内核 FIT 格式或长度异常。",
                "Invalid kernel FIT format or size.").Invalid();
        var root = Member("root", 96, 1024 << 20);
        ulong used = ReadUInt64LittleEndian(root[40..]);
        if (!root.StartsWith("hsqs"u8) || ReadUInt16LittleEndian(root[28..]) != 4 || used < 96 || used > (ulong)root.Length)
            throw new UiText("根文件系统 SquashFS 格式或长度异常。",
                "Invalid SquashFS root filesystem format or size.").Invalid();
        var info = new Contents(layout, kernel.Length, root.Length, bytes.Length);
        if (!info.Accepts(false) && !info.Accepts(true)) throw new UiText("固件超过声明布局的容量。",
            "Firmware exceeds the declared layout’s capacity.").Invalid();
        CheckFwtool(bytes, offset);
        return info;
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint v = (uint)index;
        for (int i = 0; i < 8; i++) v = (v >> 1) ^ ((v & 1) == 0 ? 0u : 0xedb88320u);
        return v;
    }).ToArray();

    static void CheckFwtool(byte[] bytes, int tarEnd)
    {
        static InvalidDataException Bad() => new UiText("固件 fwtool 信息或 CRC32 校验不符。",
        "Invalid fwtool metadata or CRC32 checksum.").Invalid();
        int end = bytes.Length;
        int Trailer(uint type)
        {
            int pos = end - 16;
            if (pos < tarEnd + 1024) throw Bad();
            var trailer = bytes.AsSpan(pos, 16);
            uint size = ReadUInt32BigEndian(trailer[12..]);
            if (!trailer.StartsWith("FWx0"u8) || ReadUInt32BigEndian(trailer[8..]) != type << 24 ||
                size <= (type == 1 ? 24 : 16) || size > end - tarEnd - 1024 || size > 65536) throw Bad();
            end -= (int)size;
            return pos;
        }
        // Check the optional signature block CRC, not publisher identity.
        int signature = bytes[^8] == 0 ? Trailer(0) : -1;
        int metadata = Trailer(1);
        // Two or more zero blocks, followed by the eight-byte fwtool v0 header.
        if (end % 512 != 0 || bytes.AsSpan(tarEnd, end - tarEnd + 8).ContainsAnyExcept((byte)0)) throw Bad();
        uint crc = uint.MaxValue;
        int offset = 0;
        void CheckCrc(int stop)
        {
            // fwtool stores the running CRC without the final inversion.
            while (offset < stop) crc = (crc >> 8) ^ CrcTable[(crc ^ bytes[offset++]) & 255];
            if (crc != ReadUInt32BigEndian(bytes.AsSpan(stop + 4))) throw Bad();
        }
        CheckCrc(metadata);
        if (signature >= 0) CheckCrc(signature);
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(end + 8, metadata - end - 8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Bad();
            var names = new HashSet<string>();
            bool supported = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Bad();
                if (property.Name is not ("supported_devices" or "new_supported_devices")) continue;
                if (property.Value.ValueKind != JsonValueKind.Array) throw Bad();
                foreach (var device in property.Value.EnumerateArray())
                {
                    if (device.ValueKind != JsonValueKind.String) throw Bad();
                    supported |= device.ValueEquals("askey,sbe1v1k");
                }
            }
            if (!supported) throw new UiText("固件元数据未列出 askey,sbe1v1k。",
                "Firmware metadata does not list askey,sbe1v1k.").Invalid();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Bad(); }
    }

    // Only serve these verified bytes, never reopen a filename from an RRQ.
    public static (byte[] First, byte[] Second) Load(string baseDirectory)
    {
        byte[] Read(string file, string request, int size)
        {
            string path = Path.Combine(baseDirectory, "boot", file);
            if (!File.Exists(path)) throw new UiText($"缺少 {file}，请完整解压助手 ZIP。",
                $"Missing {file}. Extract the entire assistant ZIP.").Invalid();
            using var input = File.OpenRead(path);
            if (input.Length != size) throw new UiText($"{file} 长度异常，请重新解压助手 ZIP。",
                $"Unexpected size for {file}. Extract the assistant ZIP again.").Invalid();
            var data = new byte[size];
            input.ReadExactly(data);
            Verify(request, data);
            return data;
        }
        return (Read(First, First, BootPins.FirstSize), Read(Original, Second, BootPins.SecondSize));
    }
}