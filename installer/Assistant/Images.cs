using System.IO;
using System.Formats.Tar;
using System.Security.Cryptography;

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
            _ => throw new InvalidDataException("未知文件")
        };
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException(name + " SHA-256 不符，请重新解压校验通过的助手 ZIP。");
    }

    internal static void VerifyFirmware(byte[] bytes, string pin)
    {
        if (pin.Length != 64 || !string.Equals(pin, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("固件 SHA-256 不符。请使用同一版的助手和固件。");
    }

    // Only the published basename beside the executable, never the working directory or a wildcard.
    internal static string? AdjacentFirmware(string directory)
    {
        string path = Path.Combine(directory, BootPins.FirmwareName);
        return File.Exists(path) ? path : null;
    }

    // Retain the exact checked bytes. The picker path is never reopened for the upload.
    public static byte[] Firmware(string path, string? directory = null)
    {
        string pin = Path.Combine(directory ?? AppContext.BaseDirectory, "boot", "firmware.sha256");
        if (!File.Exists(pin) || new FileInfo(pin).Length is < 64 or > 66)
            throw new InvalidDataException("缺少有效的固件校验值。请完整解压正式发布的助手 ZIP。");
        using var input = File.OpenRead(path);
        if (input.Length is < 4096 or > (129L << 20)) throw new InvalidDataException("固件大小异常。");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        VerifyFirmware(bytes, File.ReadAllText(pin).TrimEnd('\r', '\n'));
        const string prefix = "sysupgrade-askey_sbe1v1k/";
        using var reader = new TarReader(new MemoryStream(bytes, writable: false));
        TarEntry Member(string name, long max)
        {
            var entry = reader.GetNextEntry();
            if (entry == null || entry.Name != prefix + name || entry.Length > max ||
                (name == "" ? entry.EntryType != TarEntryType.Directory :
                 entry.EntryType != TarEntryType.RegularFile || entry.Length == 0))
                throw new InvalidDataException("固件结构或分区容量不符：" + name);
            return entry;
        }
        Member("", 0);
        var control = Member("CONTROL", 4096);
        using var text = new StreamReader(control.DataStream!);
        if (text.ReadToEnd() != "BOARD=askey_sbe1v1k\nSBE1V1K_LAYOUTS=mainline,large\n")
            throw new InvalidDataException("请选择本项目的双布局固件。");
        static void Magic(TarEntry entry, ReadOnlySpan<byte> expected)
        {
            Span<byte> header = stackalloc byte[4];
            entry.DataStream!.ReadExactly(header);
            if (!header.SequenceEqual(expected)) throw new InvalidDataException("固件内容不符：" + entry.Name);
        }
        Magic(Member("kernel", 7L << 20), [0xd0, 0x0d, 0xfe, 0xed]);
        Magic(Member("root", 122L << 20), "hsqs"u8);
        if (reader.GetNextEntry() != null) throw new InvalidDataException("固件含额外条目。");
        return bytes;
    }

    // Only serve these verified bytes, never reopen a filename from an RRQ.
    public static (byte[] First, byte[] Second) Load(string baseDirectory)
    {
        byte[] Read(string file, string request, int size)
        {
            string path = Path.Combine(baseDirectory, "boot", file);
            if (!File.Exists(path)) throw new InvalidDataException($"缺少 {file}，请完整解压助手 ZIP。");
            using var input = File.OpenRead(path);
            if (input.Length != size) throw new InvalidDataException($"{file} 长度异常，请重新解压助手 ZIP。");
            var data = new byte[size];
            input.ReadExactly(data);
            Verify(request, data);
            return data;
        }
        return (Read(First, First, BootPins.FirstSize), Read(Original, Second, BootPins.SecondSize));
    }
}
