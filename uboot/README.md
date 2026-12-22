# SBE1V1K 引导组件

原厂 Reset 要求 DHCP 租约位于 `172.16.0.0/16`，并向 `172.16.252.252` 请求 `rtq7300t_boot_auto_upgrade_fw.img`。助手临时分配 `172.16.252.10`，电脑固定为 `172.16.252.252/16`。

2026-12-21：基于 [hhaa12321](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c) 的 MIT 启动脚本，沿用同一 TFTP 地址，仅在下载成功后从内存启动。请求名 `initramfs.itb` 对应 `sbe1v1k-chainloader.itb`，不是系统固件。

[YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448) 保留原有许可。`recovery.patch` 将恢复服务设为 `172.16.252.1/16`，为自动获取地址的电脑分配 `172.16.252.252`，首装可选默认（`mainline`）或大分区（`large`）。网页先预检双布局固件并保留内存副本，写入引导后重新核对 GPT 和写入锁，用户确认后上传同一份固件。`index.html` 是构建时嵌入的页面，不要直接打开它刷机。

在 Ubuntu 24.04 x86_64 安装工作流中的依赖后，从本目录执行 `bash build.sh ../new-bundle`，目标目录必须不存在。助手 `licenses/` 目录含同一套脚本和原始源码包，可离线重建；从仓库运行时会下载并校验固定源码。保留 LF 换行。

```sh
sudo apt-get install build-essential gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu libc6-dev-arm64-cross bison flex bc swig libssl-dev libgnutls28-dev libncurses-dev python3-dev python3-setuptools python3-pyelftools python3-pycryptodome device-tree-compiler u-boot-tools uuid-dev patch curl
```

`process_button_cmds()` 在启动倒计时前检测 Reset。状态灯绿色快闪 5 秒，期间每 10 毫秒检查一次，按下后等 60 毫秒再次确认。首装时已按住也能识别。确认后走原有 `http_recovery`，恢复页使用彩色呼吸灯。灯光初始化失败不影响按键检测。

未按键时继续 3 秒串口倒计时，再尝试从 eMMC 启动。原来的 8 秒分为 5 秒按键提示和 3 秒倒计时；不改变原厂上电按键逻辑。LuCI 升级不会更新已安装的引导。

验证时区分 DHCP 租约、首个文件请求、两份文件传输完成和进入网页；任何一项均不等于已经持久安装。
