# SBE1V1K 引导组件

原厂 Reset 要求 DHCP 租约位于 `172.16.0.0/16`，并向 `172.16.252.252` 请求 `rtq7300t_boot_auto_upgrade_fw.img`。助手临时分配 `172.16.252.10`，电脑固定为 `172.16.252.252/16`。

2026-12-21：基于 [hhaa12321](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c) 的 MIT 启动脚本，沿用同一 TFTP 地址，仅在下载成功后从内存启动。请求名 `initramfs.itb` 对应 `sbe1v1k-chainloader.itb`，不是系统固件。

[YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448) 保留原有许可。`recovery.patch` 将恢复服务设为 `172.16.252.1/16`，为自动获取地址的电脑分配 `172.16.252.252`，首装可选默认（`mainline`）或大分区（`large`）。网页先预检双布局固件并保留内存副本，写入引导后重新核对 GPT 和写入锁，用户确认后上传同一份固件。`index.html` 是构建时嵌入的页面，不要直接打开它刷机。

### 恢复接口与校验边界

- `GET /about` 增加整数 `"sbe_api":2`。新版页面要求版本匹配、`firmware_locked` 为 `0`，并核对 `/partitions` 的完整分区表。恢复只写当前布局；手动首装只从标准 Mainline 开始，选定布局并单独确认后才会写引导。设备端在写入前独立核对主 GPT 的 CRC、扇区边界、分区名和顺序，拒绝重叠、缺项和额外分区（含 Large p30 后的旧尾项）。无法确认布局时不要尝试重新分区。
- 页面只接受带双布局标记及 fwtool 元数据的 sysupgrade 包，校验元数据和可选签名尾块的 CRC32。这能发现意外损坏，但不验证签名或来源；仍须核对可信发布渠道的 SHA-256。页面保留同一份文件快照，首次安装和恢复都在写入前检查，不能把设备端写后校验当作文件预检。
- 请求路径、查询参数和请求体不变，无需提交摘要。`/upload/firmware` 返回成功仅表示接收成功。设备保留 FIT 校验，用现有 1 MiB 流缓冲区分块回读整个 rootfs，将 SHA-256 与接收时计算的摘要比较，不计 tar 填充及末扇区补零。回读期间 `/status` 保持 `phase=2`，即使字节进度已到 100% 也不是成功。仅 `ok=1` 且 `reboot=1` 表示固件校验通过并将重启；引导步骤成功为 `ok=1` 且 `reboot=0`。回读出错为 `error=1`，不安排重启。超时或结果不明时保持供电，勿重复提交。

### 离线重建

在 Ubuntu 24.04 x86_64 安装工作流中的依赖后，从本目录执行 `bash build.sh ../new-bundle`，目标目录必须不存在。助手 `licenses/` 目录含同一套脚本和原始源码包，可离线重建；从仓库运行时会下载并校验固定源码。保留 LF 换行。

```sh
sudo apt-get install build-essential gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu libc6-dev-arm64-cross bison flex bc swig libssl-dev libgnutls28-dev libncurses-dev python3-dev python3-setuptools python3-pyelftools python3-pycryptodome device-tree-compiler u-boot-tools uuid-dev patch curl
```

`process_button_cmds()` 在启动倒计时前检测 Reset。状态灯绿色快闪 5 秒，期间每 10 毫秒检查一次，按下后等 60 毫秒再次确认。首装时已按住也能识别。确认后走原有 `http_recovery`，恢复页使用彩色呼吸灯。灯光初始化失败不影响按键检测。

未按键时继续 3 秒串口倒计时，再尝试从 eMMC 启动。原来的 8 秒分为 5 秒按键提示和 3 秒倒计时；不改变原厂上电按键逻辑。LuCI 升级不会更新已安装的引导。

验证时区分 DHCP 租约、首个文件请求、两份文件传输完成和进入网页；任何一项均不等于已经持久安装。
