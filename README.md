# SBE1V1K ImmortalWrt

简体中文 | [English](README.en.md)

适用于 Spectrum / Askey SBE1V1K，基于 [ImmortalWrt 官方 master 分支](https://github.com/immortalwrt/immortalwrt/tree/master)。

## 固件下载

[下载固件](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [免拆安装与重装](sbe1v1k-first-flash.md#first) · [日常升级](sbe1v1k-first-flash.md#upgrade) · [网页恢复](sbe1v1k-first-flash.md#recovery) · [更新 Web U-Boot](sbe1v1k-first-flash.md#web-uboot)

刷机助手可自动识别同版固件，也可手选兼容的 OpenWrt 或 ImmortalWrt。日常升级和网页恢复只需固件。操作前请[确认布局与文件兼容性](sbe1v1k-first-flash.md#files)。

| 文件 | 用途 |
| --- | --- |
| `*-squashfs-sysupgrade.bin` | 安装、升级和恢复通用，无需解压 |
| `SBE1V1K-Assistant-win-x64.zip` | Windows x64 离线刷机助手，完整解压后运行 `SBE1V1K 刷机助手.exe` |
| `SBE1V1K-Web-U-Boot.itb` | 仅用于网页更新已有的兼容 Web U-Boot，不重装系统 |
| `SHA256SUMS` | 可选，供核对上述文件的 SHA-256 |

**安装、重装和网页恢复会清空系统与配置。** 网页恢复和单独更新引导都要求设备已安装支持相应功能的 Web U-Boot。

## 固件特性

- 刷机助手和 Web U-Boot 均可在右上角离线切换简体中文和英语。
- 保留原厂底层引导的设备无需先恢复原厂系统。刷机助手在安装前备份并校验分区，默认备份关键分区，也可备份所有分区。
- 识别到兼容引导时，助手默认仅重装系统。完整安装会同时更新 Web U-Boot。
- 默认布局（`mainline`）和大分区（`expanded`）共用同一份固件，系统可写空间分别为 512 MiB 和 1 GiB。旧大分区（`large`）可继续升级本项目固件，也可用助手[切换布局](sbe1v1k-first-flash.md#layout)。助手和 Web U-Boot 也可识别适配第三方固件的 QWRT 布局。
- 默认开启软件和硬件流量分载，实际效果取决于驱动和流量类型。
- 预装中文 LuCI 和 Aurora 主题。系统概览的存储区显示 eMMC 型号、容量、寿命损耗区间和预警状态。

## 预装应用

| 应用 | 功能 |
| --- | --- |
| [风扇控制](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol) | 查看温度、PWM 和转速，切换自动、静音、增强或全速模式，保留高温保护 |
| [WiFi 7](https://github.com/yahuisme/packages/tree/main/luci-app-wifi7) | 管理三频无线、MLO 和已连接客户端 |
| [HomeProxy](https://github.com/yahuisme/packages/tree/main/luci-app-homeproxy) | 管理代理连接，内置 sing-box-tiny，需自行配置 |
| Aurora 配置 | 调整主题和界面设置 |
| 网页终端 | 在浏览器中使用命令行 |
| 网络唤醒 | 远程唤醒局域网设备 |

Aurora 主题、配置应用和中文包可通过 [Aurora 项目的签名 APK 源](https://github.com/eamonxg/luci-theme-aurora)更新。

## 默认设置

首次安装或不保留配置升级后生效。登录后请立即设置管理员密码并修改 Wi-Fi 密码。

- 管理地址：[192.168.6.1](http://192.168.6.1/)
- 登录账号：`root`，初始密码留空
- Wi-Fi 密码：`12345678`
- 主机名：`SBE1V1K`
- LAN IPv6：开启 RA，关闭 DHCPv6 服务端

首次检测到完整三频且无线配置为空时，系统按频段应用预设，不改变 radio 编号。保留配置升级不会重置已有无线设置。默认区域为 `US`，请按所在地法规调整。配置功率不代表实测值。

| 项目 | 2.4 GHz | 5 GHz | 6 GHz |
| --- | --- | --- | --- |
| 状态 | 开启 | 开启 | 关闭 |
| SSID | `SBE1V1K` | `SBE1V1K` | `SBE1V1K-6G` |
| 加密 | WPA2-PSK | WPA2-PSK | WPA3-SAE |
| 信道 | 1 | 36 | 37 |
| 模式 | EHT20 | EHT160 | EHT320 |
| 配置功率 | 23 dBm | 25 dBm | 25 dBm |

## 构建与发布

每日构建，也可手动运行 [Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml)。仅保留最新一版固件，构建记录保留 30 天。

[刷机助手与 Web U-Boot 构建说明](uboot/README.md) · [补丁说明与来源](user/sbe1v1k-patches/SOURCES.md)
