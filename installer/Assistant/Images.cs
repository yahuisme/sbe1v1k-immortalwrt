using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace Assistant;

internal static class Images
{
    public const string First = "rtq7300t_boot_auto_upgrade_fw.img";
    public const string Second = "initramfs.itb";
    public const string Original = "sbe1v1k-chainloader.itb";

    // Only reached by explicit request, before the direct connection.
    public static async Task<string> PrepareAsync(string parent, CancellationToken token)
    {
        using var client = new HttpClient { MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        var first = await client.GetByteArrayAsync("https://raw.githubusercontent.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/7563171dfa72aa139944b875805859467862d21c/tftp-root/" + First, token);
        Verify(First, first);
        var second = await client.GetByteArrayAsync("https://github.com/YYH2913/http-uboot/releases/download/sbe1v1k_261116/" + Original, token);
        Verify(Second, second);
        string folder = Directory.CreateDirectory(Path.Combine(parent, $"SBE1V1K-Boot-{Guid.NewGuid():N}")).FullName;
        foreach (var (file, bytes) in new[] { (First, first), (Original, second) })
        {
            await using var output = new FileStream(Path.Combine(folder, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await output.WriteAsync(bytes.AsMemory(), token);
        }
        return folder;
    }

    public static void Verify(string name, byte[] data)
    {
        string expected = name switch
        {
            // hhaa12321/SBE1V1K-OpenWrt-Flash-Guide 7563171dfa72aa139944b875805859467862d21c tftp-root
            First => "498bc402dc720bd7cd93ffc400fbbd308d64785e950a8a5bc54ae72896a09bba",
            // YYH2913/http-uboot sbe1v1k_261116, sbe1v1k-chainloader.itb
            Second => "52bc76d14fd2e24d1b22565cec950309785cd4d8049e9e23292b007649480d0a",
            _ => throw new InvalidDataException("未知文件")
        };
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException(name + " SHA-256 不符，请核对来源和版本。");
    }

    // Only serve these verified bytes, never reopen a filename from an RRQ.
    public static byte[] Load(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        if (name == Second && File.Exists(Path.Combine(folder, Original))) path = Path.Combine(folder, Original);
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or >= 32 * 1024 * 1024 - 512) throw new InvalidDataException(name + " 长度异常");
        var data = new byte[(int)input.Length];
        input.ReadExactly(data);
        Verify(name, data);
        return data;
    }
}
