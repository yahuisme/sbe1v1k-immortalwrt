# SBE1V1K ImmortalWrt

适用于 Spectrum / Askey SBE1V1K，基于 [ImmortalWrt 官方 master](https://github.com/immortalwrt/immortalwrt/tree/master)，首次安装可选默认（`mainline`）或大分区（`large`），两种布局共用同一份固件。

## 固件下载

[下载固件](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [首次免拆安装](sbe1v1k-first-flash.md#first) · [日常升级](sbe1v1k-first-flash.md#upgrade) · [网页恢复](sbe1v1k-first-flash.md#recovery)

首装请下载同版固件和助手，升级或恢复只需固件。先用 `SHA256SUMS` [核对文件](sbe1v1k-first-flash.md#files)。**首装和网页恢复会清空系统和配置。助手默认备份关键分区，可选备份所有分区。**

| 文件 | 用途 |
| --- | --- |
| `*-squashfs-sysupgrade.bin` | 系统固件，三种方式通用，无需解压 |
| `SBE1V1K-Assistant-win-x64.zip` | Windows x64 离线刷机助手，完整解压后运行 `SBE1V1K 刷机助手.exe` |
| `SHA256SUMS` | 固件和助手的 SHA-256 校验值 |

## 特性

- 中文 LuCI、Aurora 主题，主题和配置应用可通过作者的签名 APK 源更新
- [无线与网口补丁](user/sbe1v1k-patches/SOURCES.md)：优化三频初始化、漫游、密钥更新、射频地址及以太网收发
- 默认开启软件和硬件流量分载，实际效果取决于驱动和流量类型
- 免拆首装按住一次 Reset，按屏幕提示松手。助手校验同版固件、备份分区，确认后自动安装。另保留中文 Web U-Boot 手动安装和恢复入口

## 预装应用

| 应用 | 功能 |
| --- | --- |
| [风扇控制](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol) | 查看温度、PWM 和转速，系统自动／静音／增强／全速（保留高温保护） |
| [WiFi 7](https://github.com/yahuisme/packages/tree/main/luci-app-wifi7) | 管理三频无线、MLO 与已连接客户端 |
| [HomeProxy](https://github.com/yahuisme/packages/tree/main/luci-app-homeproxy) | 代理管理，内置 sing-box-tiny，需自行配置 |
| 网页终端 | 在浏览器中登录终端 |
| 网络唤醒 | 唤醒局域网设备 |

## 默认设置

首次启动或不保留配置升级后生效。

- 管理地址：[192.168.6.1](http://192.168.6.1/)
- 主机名：`SBE1V1K`
- LAN IPv6：开启 RA，关闭 DHCPv6 服务端
- 首次登录后请设置管理员密码并更改 Wi-Fi 密码

完整识别三频后才应用无线预设。默认区域为 US，请按所在地法规调整。

| 项目 | 2.4 GHz | 5 GHz | 6 GHz |
| --- | --- | --- | --- |
| 状态 | 开启 | 开启 | 关闭 |
| SSID | `SBE1V1K` | `SBE1V1K` | `SBE1V1K-6G` |
| 加密 | WPA2-PSK | WPA2-PSK | WPA3-SAE |
| 信道 | 1 | 36 | 37 |
| 模式 | EHT20 | EHT160 | EHT320 |
| 配置功率 | 23 dBm | 25 dBm | 25 dBm |

## 构建与发布

每日构建 ImmortalWrt，也可手动运行 [Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml)。仅保留最新一版，构建记录保留 30 天。

[刷机助手与 Web U-Boot 构建说明](uboot/README.md)