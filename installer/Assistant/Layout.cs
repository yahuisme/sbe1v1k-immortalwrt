using System.IO;
using System.Text.Json;

namespace Assistant;

internal sealed record BackupImage(string Route, string FileName, long Size);

internal sealed class Layout
{
    // YYH2913/http-uboot sbe1v1k_261116, net/lwip/httpd_recovery.c.
    // Contiguous 512-byte sectors starting at LBA 34; p43 varies with the eMMC.
    internal static readonly (string Name, long Blocks)[] Mainline = [
        ("0:SBL1",2048), ("0:SBL1_1",2048), ("0:BOOTCONFIG",1024), ("0:BOOTCONFIG1",1024),
        ("0:QSEE",6144), ("0:QSEE_1",6144), ("0:DEVCFG",1024), ("0:DEVCFG_1",1024),
        ("0:APDP",1024), ("0:APDP_1",1024), ("0:TME",1024), ("0:TME_1",1024),
        ("0:RPM",1024), ("0:RPM_1",1024), ("0:CDT",1024), ("0:CDT_1",1024),
        ("0:APPSBLENV",512), ("0:APPSBL",4096), ("0:APPSBL_1",4096), ("0:ART",2048),
        ("0:ETHPHYFW",1024), ("0:LICENSE",512), ("0:WIFIFW",20480), ("0:WIFIFW_1",20480),
        ("0:HLOS",14336), ("0:HLOS_1",14336), ("rootfs",249856), ("rootfs_1",249856),
        ("rootfs_data",1048576), ("rootfs_data_1",1048576), ("econfig",16384), ("edata",32768),
        ("log",262144), ("persist",32768), ("usr_app",2097152), ("tls",8192),
        ("backup_tls",8192), ("bypass_cert",4096), ("rsvd_1",32768), ("rsvd_2",65536),
        ("rsvd_3",131072), ("user_data",9850846), ("ASKEYMFC",0)
    ];

    // p25 keeps its bytes under a new name. The active kernel is p28.
    // /partitions omits p30. A smaller usr_app keeps p36..43 at their original LBAs.
    static readonly (string Name, long Blocks)[] Expanded = [
        .. Mainline.Take(24), ("stock_hlos",14336), ("0:HLOS_1",14336),
        ("rootfs",1048576), ("0:HLOS",65536), ("rootfs_data",2097152), ("",0),
        ("econfig",16384), ("edata",32768), ("log",262144), ("persist",32768),
        ("usr_app",1482752), .. Mainline.Skip(35)
    ];

    static readonly (string Name, long Blocks)[] Large = [
        .. Mainline.Take(26), ("chainloader",8192), ("kernel",65536), ("rootfs",2097152), ("rootfs_data",0)
    ];

    public IReadOnlyList<BackupImage> Images { get; }
    public long TotalBytes => Images.Sum(item => item.Size);

    public bool CanMainline { get; }

    private Layout(List<BackupImage> images, long end)
    {
        Images = images.AsReadOnly();
        // The variable last partition must have at least one usable block.
        CanMainline = end > 34 + Mainline.Sum(part => part.Blocks);
    }
    static InvalidDataException Bad(UiText what) =>
        (new UiText("备份核对失败：", "Backup verification failed: ") + what).Invalid();

    public static Layout Parse(string json, bool full = false, string profile = "mainline", string factory = "", bool criticalOnly = false,
        bool checkCriticalRetry = false)
    {
        using var doc = JsonDocument.Parse(json);
        Recovery.RequireUniqueFields(doc.RootElement);
        var rows = doc.RootElement.GetProperty("partitions");
        var map = profile switch
        {
            "mainline" or "qwrt" or "factory" => Mainline,
            "expanded" => Expanded,
            "large" => Large,
            _ => throw Bad(new UiText("未知布局", "unknown layout"))
        };
        bool large = profile == "large";
        if (factory is not ("" or "tail" or "gap" or "compact") || (profile == "factory") != (factory != ""))
            throw Bad(new UiText("原厂迁移状态不符", "unexpected stock migration state"));
        int omitted = profile == "expanded" ? 30 : factory is "gap" or "compact" ? 26 : 0;
        // Only a GPT-locked, unpaired device can use the reduced inventory.
        // Verify the prefix and the boot slot at their canonical offsets, never
        // derive a filename, download target or install capacity from other rows.
        int boot = large ? 27 : 40;
        if (criticalOnly && (full || factory != "")) throw Bad(new UiText("仅限关键分区备份", "critical partitions only"));
        if (criticalOnly ? rows.GetArrayLength() < 29 : rows.GetArrayLength() != map.Length + 2 - (omitted != 0 ? 1 : 0))
            throw Bad(new UiText("分区数量不符", "unexpected partition count"));
        var files = new List<BackupImage>();
        long next = 34;
        int previous = 0;
        bool renamed = false;
        for (int i = 0; i < rows.GetArrayLength(); i++)
        {
            var row = rows[i];
            Recovery.RequireUniqueFields(row);
            long blocks = row.GetProperty("blocks").GetInt64();
            long size = row.GetProperty("size").GetInt64();
            long start = row.GetProperty("start").GetInt64();
            if (row.GetProperty("block_size").GetInt64() != 512 || blocks is <= 0 or >= 16777216 || size != blocks * 512)
                throw Bad(new UiText("分区字节数错误", "wrong partition size"));
            string? kind = row.GetProperty("kind").GetString();
            string? id = row.GetProperty("id").GetString();
            string? name = row.GetProperty("name").GetString();
            // Never use a device-provided URL or filename as a download target.
            // A gap keeps physical GPT numbering; compact omits the empty entry.
            int number = i - 1;
            if (omitted != 0 && number >= omitted) number++;
            if (criticalOnly && i >= 2)
            {
                number = row.GetProperty("number").GetInt32();
                if (kind != "gpt" || number <= previous || number > 128 || start < next || start > 16777216 - blocks)
                    throw Bad(new UiText("分区顺序或范围错误", "invalid partition order or range"));
                previous = number;
                next = start + blocks;
                if (number > 26 && number != boot) continue;
                if (start != 34 + map.Take(number - 1).Sum(p => p.Blocks)) throw Bad(new UiText("关键分区位置不符", "unexpected critical partition offset"));
            }
            int actual = number - (factory == "compact" && number >= 27 ? 1 : 0);
            string route = i < 2 ? $"/backup/boot{i}.bin" : $"/backup/partition-{actual}.bin";
            if (row.GetProperty("path").GetString() != route) throw Bad(new UiText("分区下载地址不符", "unexpected partition download URL"));
            if (i < 2)
            {
                if (kind != "hardware" || id != $"boot{i}" || name != $"eMMC boot{i}" || start != 0 ||
                    size > 64L * 1024 * 1024 || (i == 1 && size != files[0].Size))
                    throw Bad(new UiText("硬件启动区不匹配", "hardware boot partition mismatch"));
                files.Add(new(route, $"emmc-boot{i}.img", size));
                continue;
            }
            if (omitted == 26 && number == 27) next += Mainline[25].Blocks;
            var expected = map[number - 1];
            // Defer only a noncritical label mismatch. Still check every row, including later ones.
            bool changedLabel = full && checkCriticalRetry && number > 26 && number != boot &&
                !string.IsNullOrWhiteSpace(name) && name != expected.Name;
            renamed |= changedLabel;
            if (kind != "gpt" || id != $"partition-{actual}" || row.GetProperty("number").GetInt32() != actual ||
                (name != expected.Name && !changedLabel) || (!criticalOnly && start != next) || (expected.Blocks != 0 && expected.Blocks != blocks))
                throw Bad(new UiText($"p{actual:00} 与预期布局不符，停止安装", $"p{actual:00} does not match the expected layout. Installation stopped."));
            if (start > 16777216 - (factory != "" && number == 43 ? 0 : 33) - blocks || (large && number == 30 && blocks < 1048576))
                throw Bad(new UiText("分区容量超出支持范围", "unsupported partition size"));
            if (full || number <= 26 || number == boot)
                files.Add(new(route, $"p{actual:00}-{expected.Name.Replace(':', '_')}.img", size));
            next = start + blocks;
        }
        if (renamed)
        {
            // Prove the independent critical route against this snapshot. Never return the full list.
            _ = Parse(json, profile: profile, factory: factory, criticalOnly: true);
            throw new Recovery.CriticalOnly();
        }
        if (criticalOnly && files.Count != 29) throw Bad(new UiText("缺少关键分区", "missing critical partition"));
        return new Layout(files, criticalOnly ? 0 : next);
    }
}