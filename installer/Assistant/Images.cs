using System.IO;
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
