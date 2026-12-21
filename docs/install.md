# SBE1V1K 刷机指南

**首次安装、LuCI 升级和 Web U-Boot 重刷都用同一个 `sysupgrade.bin`，无需解压。**

| 当前状态 | 选择教程 | 所需文件 |
| --- | --- | --- |
| 原厂系统，未改引导和分区 | [首次免拆安装](#first) | 固件 `.bin`、助手 `.zip`、`SHA256SUMS` |
| 已装本项目，能进 LuCI | [日常升级](#upgrade) | 固件 `.bin`、`SHA256SUMS` |
| 已装 YYH Web U-Boot，系统无法启动 | [网页恢复](#recovery) | 固件 `.bin`、`SHA256SUMS` |

仅适用 SBE1V1K / RTQ7300T 标准 Mainline 布局，尚未完成实机验证。Large、QWRT、其他引导或分区不明的设备请勿照刷。

<a id="files"></a>

## 下载与校验

从[同一版 Release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) 下载上表所需文件，放进空文件夹。在该目录打开 PowerShell，运行：

```powershell
Get-ChildItem -File -Path *.bin, *.zip | Get-FileHash -Algorithm SHA256 | Format-List Path, Hash
```

用记事本打开 `SHA256SUMS`，逐一核对文件名和哈希值。缺文件或校验不符就停止。固件名应以 `askey_sbe1v1k-squashfs-sysupgrade.bin` 结尾。

<a id="first"></a>

## 首次免拆安装

### 1. 电脑直连 LAN1

1. 在 Windows x64 上[下载并校验](#files)三个文件。完整解压 `SBE1V1K-Assistant-win-x64.zip`，保留 `boot` 目录。引导文件已内置，后续无需联网。关闭电脑自动休眠。
2. 路由器先断电，拔掉其他网线。用网线直连电脑和 **LAN1（2.5G）**，不接 WAN 或交换机。断开 Wi-Fi、VPN 和其他网卡，关闭共享、网桥和转发，保留防火墙。
3. 按 `Win + R`，输入 `ncpa.cpl`。右键直连网卡 → 属性 → Internet 协议版本 4，记下原设置，再填写：

   - IP 地址：`172.16.252.252`
   - 子网掩码：`255.255.0.0`
   - 网关和 DNS：留空

### 2. 引导并备份

1. 运行 `SBE1V1K.exe`，选直连网卡，确认隔离。选本地非同步的私有目录（预留 256 MiB），点 **引导并备份**。
2. 看到 `DHCP / TFTP 已就绪`，按住 **Reset** 接通路由器电源。助手显示 `正在发送` 时松开。
3. 按提示授权临时添加 `192.168.255.2/24`，等待自动备份。若已进入恢复页但添加失败，手动设 IP `192.168.255.2`、掩码 `255.255.255.0`，网关和 DNS 留空，点 **仅备份**，无需再按 Reset。
4. 看到 `已核对 28 个关键分区的长度和 SHA-256`，把整个 `SBE1V1K-Critical-…` 文件夹复制到另一块磁盘。不要上传或与其他设备混用。若只看到 `.partial`、分区不符或校验失败，请停止。

**备份仅含 `boot0`、`boot1` 和 `p01`–`p26`，不能完整恢复原厂系统。** 安装会改写未备份的 `p27`、`p29` 和 `p40`，需要保留的数据请先另存。

### 3. 安装 Web U-Boot（仅原厂首装）

**以下操作会擦写设备。保持供电、网线连接和助手开启。若报错、超时或状态不明，记录提示，不要刷新、重复提交或断电。**

1. 点 **打开恢复页**，核对型号和布局。进入 **eMMC layout**，选 `OpenWrt mainline / factory-compatible`。即使已显示 `mainline`，原厂首装仍需执行这一步。
2. 输入 `SBE1V1K_REPARTITION`，点一次 **Apply mainline layout**。
3. 等页面显示 `eMMC migration complete. Upload firmware before rebooting.`。**此时不要重启，继续刷入固件。**

### 4. 刷入固件并登录

1. 打开 **Firmware**，选择已校验的 `.bin`。如需指定分区，选 `mainline — 7 MiB 0:HLOS`。目标必须是 `0:HLOS + rootfs`。
2. 点一次 **Upload firmware**。设备会先擦除再接收固件，清空配置，无法自动回滚。等页面显示重启倒计时并自动重启。
3. 点助手的 **完成并还原**，电脑改为自动获取 IP 和 DNS，打开 [192.168.6.1](http://192.168.6.1/)。原有静态地址需事后自行还原。
4. 核对型号和 ImmortalWrt 版本，修改管理密码和 Wi-Fi 密码。退出助手后正常重启路由器一次，确认能独立启动再接外网。

<a id="upgrade"></a>

## 日常升级 · LuCI

1. [下载并校验](#files)新版固件。在 LuCI 打开 **系统 → 备份与升级**，先导出配置。
2. 上传已校验的 `.bin`，按需勾选 **保留配置**。检查通过再确认，切勿强制刷写。
3. 等待自动重启。保留配置时用原管理地址登录，否则访问 [192.168.6.1](http://192.168.6.1/)。

<a id="recovery"></a>

## 网页恢复 · Web U-Boot

**仅限已安装 YYH 引导且当前没有写入操作的设备。重刷会清空配置，无需助手，也无需重新分区。**

1. [下载并校验](#files)固件。电脑直连 LAN1，自动获取地址。在二阶段引导启动时按住 **Reset**，尝试进入 [192.168.255.1](http://192.168.255.1/)。必要时手动设 `192.168.255.2`，掩码 `255.255.255.0`，网关和 DNS 留空。
2. 在 **Firmware** 选择 `.bin`，确认布局为 `mainline`、目标是 `0:HLOS + rootfs`。进不了恢复页或分区不符就停止。
3. 点一次 **Upload firmware**。等写入成功并自动重启，电脑改回自动获取地址，访问 [192.168.6.1](http://192.168.6.1/)。若写入状态不明，保持供电，不要重试。

---

引导组件：[前置启动器](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c)（MIT）和 [YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448)（GPLv2）均原样分发。许可和 U-Boot 对应源码在助手的 `licenses` 目录，刷机无需解压源码。
