# SBE1V1K 引导组件

2026-12-21：基于 [hhaa12321](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c) 的 MIT 启动脚本，改用 `192.168.255.2`，仅在 TFTP 成功后从内存启动。请求名 `initramfs.itb` 对应 `sbe1v1k-chainloader.itb`，不是系统固件。

[YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448) 保留原有许可。`recovery.patch` 修改 `lib/lwip/httpd/htdocs/index.html`，提供中文 Mainline 页面和写入前检查，不修改后端接口。`index.html` 是构建时嵌入的页面，不要直接打开它刷机。

在 Ubuntu 24.04 x86_64 安装工作流中的依赖后，从本目录执行 `bash build.sh ../new-bundle`，目标目录必须不存在。助手 `licenses/` 目录含同一套脚本和原始源码包，可离线重建；从仓库运行时会下载并校验固定源码。保留 LF 换行。

```sh
sudo apt-get install build-essential gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu libc6-dev-arm64-cross bison flex bc swig libssl-dev libgnutls28-dev libncurses-dev python3-dev python3-setuptools python3-pyelftools python3-pycryptodome device-tree-compiler u-boot-tools uuid-dev patch curl
```

原厂 Reset 是否向 `192.168.255.2` 请求首个 `.img` 尚待实测。验证时区分 DHCP 租约、首个文件请求、两份文件传输完成和进入网页；任何一项均不等于已经持久安装。
