# SBE1V1K 刷机指南

> 开发版验收流程，尚未完成实机验证。只适用于 SBE1V1K / RTQ7300T 原厂标准分区或已按本指南安装的设备。改过引导、分区不明、Large、QWRT 用户请停止，不要按原厂首装处理。

<a id="first"></a>
## 原厂首次免拆安装

### 1. 先准备好文件

- Windows x64 电脑、一张专用有线网卡、一根网线。接通稳定电源，关闭自动休眠，备份请在本地固定磁盘预留 256 MiB。先把教程和文件保存到本地。
- 从[同一版 Release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) 下载 `SBE1V1K-Assistant-win-x64.zip`、`*-askey_sbe1v1k-squashfs-sysupgrade.bin` 和 `SHA256SUMS`，放入同一文件夹。不要解开 `.bin`，不要用 `factory.bin`、Linux initramfs 或其他项目固件。
- 在下载目录打开 PowerShell，核对下列两个文件的 SHA-256 与本版 `SHA256SUMS` 一致后，解压助手 ZIP。任一文件缺失或校验不符都不要继续。

```powershell
Get-FileHash .\*-askey_sbe1v1k-squashfs-sysupgrade.bin, .\SBE1V1K-Assistant-win-x64.zip -Algorithm SHA256
```

- 保持联网，运行解压目录中的 `SBE1V1K.exe`，点 **下载引导文件**，选择本地目录。助手会从上游下载并校验两个固定版本的文件。若下载失败，将 [前置启动器](https://raw.githubusercontent.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/7563171dfa72aa139944b875805859467862d21c/tftp-root/rtq7300t_boot_auto_upgrade_fw.img) 和 [YYH 二阶段引导](https://github.com/YYH2913/http-uboot/releases/download/sbe1v1k_261116/sbe1v1k-chainloader.itb) 原名放进同一文件夹，点 **引导目录** 选择，无需改名。
### 2. 网线直连，进入临时恢复环境

1. 拔掉路由器电源和其他网线，电脑直连 **LAN1（2.5G）**，不用 10G WAN，不经过交换机。断开其他网络，包括 Wi-Fi、VPN 和虚拟网卡；关闭共享、桥接和转发。
2. 记下专用网卡原设置。按 `Win + R` 输入 `ncpa.cpl`，右键该网卡 → 属性 → Internet 协议版本 4。设 IP `172.16.252.252`，掩码 `255.255.0.0`，网关和 DNS 留空。不关闭系统防火墙。
3. 在向导里刷新并选中该网卡，确认隔离，选择非同步的私有备份目录，点 **引导并备份**。出现 DHCP / TFTP 已就绪后，按住 Reset 接通电源，看到设备开始请求引导文件后松开。
4. 两份文件传完后，允许助手临时添加 `192.168.255.2/24`，等待自动识别 [YYH 恢复页](http://192.168.255.1/) 并备份。若添加失败且已进入恢复环境，可手动改为该地址、掩码 `255.255.255.0`，不填网关，选 **仅备份**。不需要再次按 Reset。

此时引导器仅运行在内存。**不要点更新引导器，也不要上传固件。** 先核对型号、版本和实际分区。不是原厂标准 Mainline 几何、看不到完整分区或身份不明时停止。

### 3. 只备份关键分区

助手核对标准 Mainline 的完整分区表，但只下载两个硬件启动区 `boot0`、`boot1` 和 `p01`–`p26`（54 MiB 加两个启动区的实际大小）。无需在网页重复下载。若分区不符、恢复环境锁定或任一校验失败，停止安装。

看到 28 个镜像的长度和 SHA-256 校验通过后，将整个 `SBE1V1K-Critical-…` 文件夹复制到另一块磁盘，保留 `about.json`、`partitions.json` 和 `SHA256SUMS`。`.partial` 目录未完成，不能用于恢复。备份含本机校准数据等隐私信息，不要上传或与其他机器混用。

**关键备份不能完整恢复原厂系统。** 安装会改写未备份的 `p27`（rootfs）、`p29`（rootfs_data）和 `p40`（rsvd_2）。如需保留这些内容或用户数据，请在写入前另行备份。

### 4. 在恢复页完成安装

**从这里开始会写入 eMMC。** 保持助手和网线连接，不关机、不刷新、不重复提交。确认固件已在本地且备份通过。

1. 点向导的 **打开恢复页**，进入 **eMMC layout**，选择 **OpenWrt mainline / factory-compatible**。即使页面已显示 `mainline`，原厂首次也需要执行这一步安装持久引导。核对无误后按页面要求输入 `SBE1V1K_REPARTITION` 并应用一次。
2. 等网页显示 `eMMC migration complete. Upload firmware before rebooting.`，再继续上传固件。**不要重启或断电**，不需要另刷 `.itb`、分区镜像或硬件 boot 区。如果报错或状态不明，保持供电，记录页面提示，不要重复迁移。
3. 进入固件上传页，选择刚核验的 `.bin`。如要求指定分区，仍选 **Mainline**，核对目标是 `0:HLOS + rootfs`。若不是这两个目标，停止。
4. 点击一次 **Upload firmware**。此操作先擦除再上传，会清空 `rootfs_data`，没有自动回滚。等待写入成功并自动重启。出现超时、失败或状态不明，保持供电和现场，记录最后状态，不要再点一次或直接拔电。

### 5. 登录验收

确认固件写入成功并已重启后，点 **完成并还原**。助手只移除自己添加的临时地址；手动设置的 IP 和 DNS 请自行还原。使用自动获取 IPv4 的电脑直连 LAN，打开 [192.168.6.1](http://192.168.6.1/)。核对型号和 ImmortalWrt 版本，立即修改管理密码和无线密码、核对地区后再接入外网。未完整识别三频时请在 LuCI 检查无线配置。

关闭所有临时引导服务，正常重启一次，再确认能独立进入相同系统。仅网页能打开不能证明安装成功。若地址不通，先检查电脑实际获取的地址和网关，区分原厂页面、恢复页和 LuCI，不要直接重刷。

<a id="upgrade"></a>
## 日常升级

只适用于本项目已正常启动且仍为 Mainline 布局的设备。先导出配置，校验新版 `.bin`，在 LuCI 的 **系统 → 备份与升级** 上传 `sysupgrade.bin` 对应的完整文件。检查通过再继续；不强制刷写。保留配置会沿用现有设置。不要重跑首装或应用分区布局。

<a id="recovery"></a>
## 网页恢复

仅当已装 YYH 且没有写入进行中：电脑直连 LAN，在二阶段启动时按住 Reset 尝试进入恢复页。电脑可用 DHCP，必要时手动设 `192.168.255.2/24`，不填网关。打开 `http://192.168.255.1/`，核实设备及 Mainline 分区未变。已安装引导器无需重新应用布局。按首装第 4 节第 3、4 步重装匹配的固件，会清除配置。完成后恢复电脑网络。

若无法确认当前状态、分区异常或进不了网页，请停止并保留备份与日志；不保证所有故障均可免拆恢复。

## 引导组件与依据

- [原厂网线入口及前置启动器](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c)，原厂请求 `rtq7300t_boot_auto_upgrade_fw.img`。
- [YYH2913 HTTP U-Boot](https://github.com/YYH2913/http-uboot/releases/tag/sbe1v1k_261116) · [对应源码和操作说明](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448)。第二个 TFTP 请求名为 `initramfs.itb`，实际载入 `sbe1v1k-chainloader.itb`。
- [Windows 免拆实测参考](https://aosudh.github.io/posts/sbe1v1k-openwrt-qwrt-guide)：社区使用过不同版本的引导器和固件，不等于本项目验证结果。
