# SBE1V1K ImmortalWrt

简体中文 | [English](README.en.md)

适用于 Spectrum / Askey SBE1V1K，基于 [ImmortalWrt 官方 master 分支](https://github.com/immortalwrt/immortalwrt/tree/master)。

## 固件下载

[下载最新版](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [按设备状态选择文件](sbe1v1k-first-flash.md#files)

| 文件 | 工具版本 | 用途 |
| --- | --- | --- |
| `*-squashfs-sysupgrade.bin` | — | [免拆安装与重装](sbe1v1k-first-flash.md#first)、[日常升级](sbe1v1k-first-flash.md#upgrade)或[通过 Web U-Boot 恢复中心恢复系统](sbe1v1k-first-flash.md#recovery)，无需解压 |
| `SBE1V1K-Flash-Assistant-win-x64.zip` | `20270101-r2` | 安装、重装或[仅备份](sbe1v1k-first-flash.md#backup)。在 Windows x64 上完整解压，运行 `SBE1V1K-Flash-Assistant.exe` |
| `SBE1V1K-Web-U-Boot.itb` | `20270101-r2` | 仅用于[更新已安装的 Web U-Boot 恢复中心](sbe1v1k-first-flash.md#web-uboot)，保留系统和配置 |
| `SHA256SUMS` | — | 核对上述文件的 SHA-256 |

**安装、重装和网页恢复会清空系统与配置。** 安装或重装需同版助手和固件。日常升级和网页恢复只需固件，网页恢复须已安装本项目的 Web U-Boot 恢复中心。

## 固件特性

- 保留原厂底层引导即可免拆安装。刷机助手会先备份并校验分区，支持[切换布局](sbe1v1k-first-flash.md#layout)。
- 默认布局（`mainline`）和大分区（`expanded`）共用一份固件，可写空间分别为 512 MiB 和 1 GiB。[其他固件兼容性](sbe1v1k-first-flash.md#compatibility)
- 刷机助手和 Web U-Boot 恢复中心支持在右上角离线切换简体中文和英语。
- 默认开启软件和硬件流量分载，效果取决于驱动和流量类型。
- 中文 LuCI 预装 Aurora 主题。

## 预装应用

| 应用 | 功能 |
| --- | --- |
| [风扇控制](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol) | 查看温度、PWM 和转速，切换自动、静音、增强或全速模式，保留高温保护 |
| [WiFi 7](https://github.com/yahuisme/packages/tree/main/luci-app-wifi7) | 管理三频无线、MLO 和已连接客户端 |
| [EasyMesh](https://github.com/yahuisme/packages/tree/main/luci-app-easymesh) | 配置主路由和子路由，查看回程连接，默认关闭 |
| [EasyProxy](https://github.com/yahuisme/packages/tree/main/luci-app-easyproxy) | 管理代理连接，内置 sing-box-tiny，需自行配置 |
| Aurora 配置 | 调整主题和界面设置 |
| 网页终端 | 在浏览器中使用命令行 |
| 网络唤醒 | 远程唤醒局域网设备 |

Aurora 主题、配置应用和中文包可通过 [Aurora 项目的签名 APK 源](https://github.com/eamonxg/luci-theme-aurora)更新。

## 默认设置

适用于全新安装或不保留配置的升级。登录后请立即设置管理员密码并修改 Wi-Fi 密码。

- 管理地址：[192.168.8.1](http://192.168.8.1/)
- 登录账号：`root`，初始密码留空
- Wi-Fi 密码：`12345678`
- 主机名：`SBE1V1K`
- LAN IPv6：开启 RA，关闭 DHCPv6 服务端

首次检测到完整三频且无线配置为空时应用下表设置。保留配置升级不重置无线设置。默认区域为 `US`，请按当地法规调整。功率为配置值。

| 项目 | 2.4 GHz | 5 GHz | 6 GHz |
| --- | --- | --- | --- |
| 状态 | 开启 | 开启 | 关闭 |
| SSID | `SBE1V1K` | `SBE1V1K` | `SBE1V1K-6G` |
| 加密 | WPA2-PSK | WPA2-PSK | WPA3-SAE |
| 信道 | 1 | 36 | 37 |
| 模式 | EHT20 | EHT160 | EHT320 |
| 发射功率 | 25 dBm | 25 dBm | 25 dBm |

DFS 信道可用性检查（CAC）默认 10 秒；原需更久的信道也缩短到 10 秒。这不满足要求更长检查的地区规定。请使用当地允许的非 DFS 信道和带宽，例如信道 36、80 MHz。[补丁说明](user/sbe1v1k-patches/SOURCES.md#ath12k)

## 构建与发布

每日构建，也可手动运行 [Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml)。仅保留最新一版固件，构建记录保留 30 天。

[刷机助手与 Web U-Boot 构建说明](uboot/README.md) · [补丁说明与来源](user/sbe1v1k-patches/SOURCES.md)