# SBE1V1K ImmortalWrt

适用于 Spectrum / Askey SBE1V1K，基于 [ImmortalWrt 官方 master](https://github.com/immortalwrt/immortalwrt/tree/master)，仅支持标准 Mainline 分区布局。

## 固件下载

[下载固件](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [首次免拆安装](docs/install.md#first) · [日常升级](docs/install.md#upgrade) · [网页恢复](docs/install.md#recovery)

首次安装请下载同一版本的全部三个文件。日常升级和网页恢复只需固件与校验文件。

| 文件 | 用途 |
| --- | --- |
| `*-squashfs-sysupgrade.bin` | 首次安装、LuCI 升级和 Web U-Boot 恢复共用的系统固件，无需解压 |
| `SBE1V1K-Assistant-win-x64.zip` | SBE1V1K 刷机助手（Windows x64 离线版），完整解压后运行 `SBE1V1K.exe` |
| `SHA256SUMS` | [校验固件和助手](docs/install.md#files) |

**首次免拆安装和冷启动尚未完成实机验证。** 请使用新版助手，电脑 IP 地址设为 `172.16.252.252`，子网掩码设为 `255.255.0.0`。旧版助手不兼容原厂 Reset 引导。

## 特性

- 中文 LuCI、Aurora 主题，主题和配置应用可通过作者的签名 APK 源更新
- [无线与网口补丁](user/sbe1v1k-patches/SOURCES.md)：优化三频初始化、漫游、密钥更新、射频地址及以太网收发
- 默认开启软件和硬件流量分载，实际效果取决于驱动和流量类型
- 刷机助手内置引导文件，电脑直连 LAN1，引导和备份期间无需更改 IP
- 首次安装只选一次固件，中文恢复页先检查兼容性，再分别确认安装 Web U-Boot 和刷入固件

助手仅备份 `boot0`、`boot1` 和 `p01`–`p26`，不能用这份备份完整恢复原厂系统。网页重刷会清空配置，日常升级建议使用 LuCI。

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

[前置启动器与 Web U-Boot 构建说明](uboot/README.md)
