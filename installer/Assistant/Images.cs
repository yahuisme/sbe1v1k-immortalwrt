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
            throw new UiText(name + " SHA-256 不符，请重新下载并解压助手 ZIP。",
                $"{name}: SHA-256 mismatch. Download and extract the assistant ZIP again.").Invalid();
    }

    internal static void VerifyFirmware(byte[] bytes, string pin, CancellationToken token = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < bytes.Length; offset += Chunk)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(bytes, offset, Math.Min(Chunk, bytes.Length - offset));
        }
        if (pin.Length != 64 || !string.Equals(pin, Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
            throw new UiText("同目录固件的 SHA-256 不符。",
                "Adjacent firmware SHA-256 mismatch.").Invalid();
    }

    // Only the published basename beside the executable, never the working directory or a wildcard.
    internal static string? AdjacentFirmware(string directory)
    {
        string path = Path.Combine(directory, BootPins.FirmwareName);
        return File.Exists(path) ? path : null;
    }

    // API 4 kernel padding and upload ceiling, in bytes. Total includes tar and fwtool.
    internal static (int Kernel, int Root, int Total) Limits(string profile) => profile switch
    {
        "expanded" => (32 << 20, 512 << 20, 545 << 20),
        "large" => (32 << 20, 1024 << 20, 1024 << 20),
        "mainline" or "qwrt" => (7 << 20, 122 << 20, 129 << 20),
        _ => default
    };

    internal enum Mark { Unspecified, Mainline, Large, Dual, Spectrum, Qwrt }
    internal sealed record Contents(Mark Layout, int Kernel, int Root, int Total, bool HasFwtool = true)
    {
        public bool Accepts(string profile)
        {
            bool allowed = profile switch
            {
                "mainline" or "expanded" => Layout is Mark.Unspecified or Mark.Mainline or Mark.Dual or Mark.Spectrum,
                "large" => Layout is Mark.Unspecified or Mark.Large or Mark.Dual,
                "qwrt" => Layout is Mark.Spectrum or Mark.Qwrt,
                _ => false
            };
            var limits = Limits(profile);
            return allowed && Kernel <= limits.Kernel && Root <= limits.Root && Total <= limits.Total;
        }
    }

    internal sealed record Package(byte[] Bytes, Contents Info, string? Pin = null)
    {
        public void Recheck(string profile)
        {
            if (Pin != null) VerifyFirmware(Bytes, Pin);
            if (Inspect(Bytes) != Info || !Info.Accepts(profile))
                throw new UiText("固件已变更或不适用于目标布局。",
                    "The firmware has changed or does not fit the target layout.").Invalid();
        }
    }

    const int Chunk = 1 << 20;

    internal static async Task<byte[]> ReadFirmware(Stream input, CancellationToken token)
    {
        long size = input.Length;
        CheckSize(size);
        token.ThrowIfCancellationRequested();
        var bytes = new byte[(int)size];
        for (int offset = 0; offset < bytes.Length; offset += Chunk)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(Chunk, bytes.Length - offset);
            await input.ReadExactlyAsync(bytes.AsMemory(offset, count), token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    // Only automatic selection supplies the release directory. Never reopen the picker path for upload.
    internal static Package Firmware(string path, string? directory = null) =>
        Firmware(path, directory, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task<Package> Firmware(string path, string? directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? pin = null;
        if (directory != null)
        {
            string file = Path.Combine(directory, "boot", "firmware.sha256");
            if (!File.Exists(file) || new FileInfo(file).Length is < 64 or > 66)
                throw new UiText("缺少有效的同版固件校验值。",
                    "Missing or invalid firmware checksum for this release.").Invalid();
            pin = File.ReadAllText(file).TrimEnd('\r', '\n');
        }
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] bytes = await ReadFirmware(input, token).ConfigureAwait(false);
        if (pin != null) VerifyFirmware(bytes, pin, token);
        return new(bytes, Inspect(bytes, token), pin);
    }

    static void CheckSize(long size)
    {
        if (size is < 4096 or > (1024L << 20)) throw new UiText("固件不完整或超过 1024 MiB。",
            "The firmware is incomplete or exceeds 1024 MiB.").Invalid();
    }

    // Read physical headers: logical tar readers may hide extensions or accept a missing end marker.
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

    internal static Contents Inspect(byte[] bytes, CancellationToken token = default)
    {
        CheckSize(bytes.Length);
        const string askey = "sysupgrade-askey_sbe1v1k/", spectrum = "sysupgrade-spectrum_sbe1v1k/";
        string prefix = bytes.AsSpan().StartsWith("sysupgrade-spectrum_sbe1v1k/"u8) ? spectrum : askey;
        if (prefix == askey && !bytes.AsSpan().StartsWith("sysupgrade-askey_sbe1v1k/"u8))
            throw new UiText("不支持独立 FIT/RAW 镜像。请选择 sysupgrade tar 格式的固件（通常以 sysupgrade.bin 结尾）。",
                "Choose a sysupgrade tar image (usually ending in sysupgrade.bin), not a standalone FIT/RAW image.").Invalid();
        int offset = 0;
        var members = new Dictionary<string, ReadOnlyMemory<byte>>();
        while (offset <= bytes.Length - 512 && bytes[offset] != 0)
        {
            var header = bytes.AsSpan(offset, 512);
            offset += 512;
            int sum = 8 * 32;
            for (int i = 0; i < 512; i++) if (i < 148 || i >= 156) sum += header[i];
            int size = Octal(header.Slice(124, 12));
            int end = header[..100].IndexOf((byte)0);
            string path = end < 0 ? "" : Encoding.ASCII.GetString(header[..end]);
            string name = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : "?";
            bool valid = name switch
            {
                "" => size == 0 && header[156] == '5',
                "CONTROL" => size is >= 1 and <= 256,
                "kernel" => size >= 512 && size <= (32 << 20),
                "root" => size >= 96 && size <= (1024 << 20),
                _ => false
            };
            // Recovery checks prefix[0] even where a GNU header stores atime.
            bool gnu = header.Slice(257, 8).SequenceEqual("ustar  \0"u8);
            if (!valid || header[end..100].ContainsAnyExcept((byte)0) ||
                (!gnu && (!header.Slice(257, 6).SequenceEqual("ustar\0"u8) || !header.Slice(263, 2).SequenceEqual("00"u8))) ||
                header[345] != 0 || header[(gnu ? 369 : 345)..500].ContainsAnyExcept((byte)0) ||
                sum != Octal(header.Slice(148, 8)) || (name != "" && header[156] is not (0 or 48)) ||
                size > bytes.Length - offset || !members.TryAdd(name, bytes.AsMemory(offset, size)))
                throw new UiText("sysupgrade tar 结构或容量不符：" + name,
                    $"Invalid sysupgrade tar structure or size: {name}").Invalid();
            offset += (size + 511) & ~511;
        }
        if (!members.TryGetValue("CONTROL", out var control) || !members.TryGetValue("kernel", out var kernelData) ||
            !members.TryGetValue("root", out var rootData) || bytes.Length - offset < 1024)
            throw new UiText("固件文件不完整。", "Incomplete firmware file.").Invalid();

        // BOARD, not the directory or filename, selects the archive rules.
        string text = Encoding.ASCII.GetString(control.Span);
        int split = text.IndexOf('\n') + 1;
        string board = text[..split];
        bool isSpectrum = board is "BOARD=spectrum_sbe1v1k\n" or "BOARD=spectrum,sbe1v1k\n";
        if (!isSpectrum && (board != "BOARD=askey_sbe1v1k\n" || prefix != askey ||
            !members.Keys.SequenceEqual(new[] { "", "CONTROL", "kernel", "root" })))
            throw new UiText("sysupgrade 板型或文件顺序不符。", "Wrong sysupgrade board or member order.").Invalid();
        Mark layout = text[split..] switch
        {
            "" => isSpectrum ? Mark.Spectrum : Mark.Unspecified,
            "SBE1V1K_LAYOUT=mainline\n" => Mark.Mainline,
            "SBE1V1K_LAYOUT=large\n" => Mark.Large,
            "SBE1V1K_LAYOUT=qwrt\n" when isSpectrum => Mark.Qwrt,
            "SBE1V1K_LAYOUTS=mainline,large\n" when !isSpectrum => Mark.Dual,
            _ => throw new UiText("CONTROL 板型或布局声明不符。",
                "Wrong board or layout in CONTROL.").Invalid()
        };
        // As before, recovery verifies the default FIT configuration, DTB identity and image hashes.
        var kernel = kernelData.Span;
        uint fit = ReadUInt32BigEndian(kernel[4..]);
        if (ReadUInt32BigEndian(kernel) != 0xd00dfeed || fit < 40 || fit > kernel.Length)
            throw new UiText("内核 FIT 格式或长度异常。",
                "Invalid kernel FIT format or size.").Invalid();
        var root = rootData.Span;
        ulong used = ReadUInt64LittleEndian(root[40..]);
        if (!root.StartsWith("hsqs"u8) || ReadUInt16LittleEndian(root[28..]) != 4 || used < 96 || used > (ulong)root.Length)
            throw new UiText("根文件系统 SquashFS 格式或长度异常。",
                "Invalid SquashFS root filesystem format or size.").Invalid();
        // Only a complete, all-zero tar terminator can stand in for absent fwtool data.
        bool hasFwtool = !isSpectrum || bytes.Length % 512 != 0 || bytes.AsSpan(offset).ContainsAnyExcept((byte)0);
        var info = new Contents(layout, kernel.Length, root.Length, bytes.Length, hasFwtool);
        if (!info.Accepts("mainline") && !info.Accepts("expanded") && !info.Accepts("large") && !info.Accepts("qwrt"))
            throw new UiText("固件超过声明布局的容量。", "Firmware exceeds the declared layout’s capacity.").Invalid();
        if (hasFwtool) CheckFwtool(bytes, offset, isSpectrum, token);
        return info;
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint v = (uint)index;
        for (int i = 0; i < 8; i++) v = (v >> 1) ^ ((v & 1) == 0 ? 0u : 0xedb88320u);
        return v;
    }).ToArray();

    static void CheckFwtool(byte[] bytes, int tarEnd, bool spectrum, CancellationToken token)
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
            while (offset < stop)
            {
                token.ThrowIfCancellationRequested();
                int limit = Math.Min(stop, offset + Chunk);
                while (offset < limit) crc = (crc >> 8) ^ CrcTable[(crc ^ bytes[offset++]) & 255];
            }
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
                    supported |= device.ValueEquals("askey,sbe1v1k") || spectrum && device.ValueEquals("spectrum,sbe1v1k");
                }
            }
            if (!supported) throw new UiText("固件元数据与设备不符。",
                "Firmware metadata does not match the device.").Invalid();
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
