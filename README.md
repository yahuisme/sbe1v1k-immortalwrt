# SBE1V1K · ImmortalWrt Snapshot

适用于 Spectrum SBE1V1K / Askey RTQ7300T，使用 [ImmortalWrt 官方 master](https://github.com/immortalwrt/immortalwrt) 的 `qualcommbe/ipq95xx`、`askey_sbe1v1k` 和标准 Mainline 分区。

**开发版，尚未通过实机首装和冷启动验收。**

[下载最新版本](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · 固件、Windows x64 免拆助手和 `SHA256SUMS` 在同一页。首次安装下载三项，日常升级只需固件和校验文件。

- [原厂首次免拆安装](docs/install.md#first) · Windows 网线直连，仅备份 `boot0`、`boot1` 和 `p01`–`p26`，再由用户确认写入。不能靠这份备份完整恢复原厂系统。
- [日常升级](docs/install.md#upgrade) · 已安装本项目的设备使用 LuCI，不重装引导器。
- [网页恢复](docs/install.md#recovery) · 已安装 YYH 二阶段引导且分区完好时使用。

## 默认设置

- 管理地址 `192.168.6.1`，主机名 `SBE1V1K`。首次登录后立即设置管理密码和独立无线密码。
- 中文 LuCI、Aurora 侧栏、`0.125rem` 圆角。主题、配置组件和中文包通过作者的签名 APK 源安装和更新。
- LAN 开启 IPv6 RA，关闭 DHCPv6 服务端。开启软件和硬件流量分载选项，实际加速取决于驱动和流量类型。
- 完整识别三频才应用无线预设：2.4 GHz 与 5 GHz 共用 `SBE1V1K`，6 GHz 为 `SBE1V1K-6G`，默认关闭。区域预设为 US，请按所在地法规调整。保留配置升级不会重新套用预设。

## 下载与构建

每日构建，也可在 [Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml) 手动触发。仅保留最新一版正式 Release；新版本通过校验后再清理旧版。构建记录在 Actions 保留 30 天。

固件使用 `*-askey_sbe1v1k-squashfs-sysupgrade.bin`，不要解压。首次安装时另解压 `SBE1V1K-Assistant-win-x64.zip`，运行 `SBE1V1K.exe`。助手自带两份引导文件和教程，自动校验，无需联网或选择引导目录。系统固件单独下载。需手动设置直连网卡的初始 IPv4，写入由用户在恢复网页确认。
