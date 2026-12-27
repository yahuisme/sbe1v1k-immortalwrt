# 刷机助手与 Web U-Boot 构建说明

安装、升级或恢复 Spectrum / Askey SBE1V1K，请看[刷机教程](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/sbe1v1k-first-flash.md)。

## 自动构建

助手和 Web U-Boot 共用页脚版本号 `YYYYMMDD-rN`。任一工具有改动时同步更新，按香港日期从 `r1` 起，当天后续更新递增。仅重新构建不改号。

[构建工作流](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/.github/workflows/SBE1V1K.yaml)并行构建固件和引导。引导校验通过后构建 Windows 助手，发布时再与同版固件配对。

1. **Web U-Boot**：在 Ubuntu 24.04 上构建并校验前置启动器和带中文恢复页的 Web U-Boot。
2. **刷机助手**：用 .NET 8 直接编译 [C# / WPF 源码](https://github.com/yahuisme/sbe1v1k-immortalwrt/tree/main/installer/Assistant)，生成 Windows x64 应用，内置两份引导文件的长度和 SHA-256，通过自检后打包。
3. **发布**：将同版固件的 SHA-256 写入助手 ZIP 的 `boot/firmware.sha256`。从已校验的 ZIP 中原样提取 `boot/sbe1v1k-chainloader.itb`，以 `SBE1V1K-Web-U-Boot.itb` 发布。`SHA256SUMS` 覆盖固件、助手和独立引导文件。

## 单独重建引导

此命令只构建引导文件，不生成 Windows 助手或系统固件。

在 Ubuntu 24.04 x86_64 上安装下方依赖，进入仓库的 `uboot/` 或助手解压后的 `licenses/`。确认 `../new-bundle` 不存在后执行：

```sh
bash build.sh ../new-bundle
```

成功后，`../new-bundle/boot/` 包含两份引导文件，`../new-bundle/licenses/` 包含源码、定制文件、脚本和许可。

已安装依赖且目录中有随包源码 `http-uboot-source.tar.gz` 时可离线重建。缺少源码包时，脚本会下载并校验固定版本。

<details>
<summary>安装构建依赖</summary>

```sh
sudo apt-get update
sudo apt-get install -y --no-install-recommends \
  build-essential gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu libc6-dev-arm64-cross \
  bison flex bc swig libssl-dev libgnutls28-dev libncurses-dev python3-dev \
  python3-setuptools python3-pyelftools python3-pycryptodome device-tree-compiler \
  u-boot-tools uuid-dev curl patch
```

</details>

## 技术参考与致谢

感谢 aosudh（繁星若尘）分享[《三台 SBE1V1K 刷机全记录》](https://aosudh.github.io/posts/sbe1v1k-openwrt-qwrt-guide)。文中使用 Windows 和 Tftpd64 引导原厂设备，再从内存启动 Web U-Boot，为本项目的免拆安装流程提供了实机参考。刷机助手内置 DHCP 和 TFTP 服务，无需安装 Tftpd64。

## 源码与许可

- [hhaa12321 前置启动器](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c)（MIT）：仅在下载成功后从内存启动 Web U-Boot。
- [YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448)（GPLv2）：构建前按 `upstream.sha256` 核对上游原文件，全部匹配才用 `files/` 覆盖。`build.sh` 另修正 lwIP 对末行 `Content-Length` 的解析，补丁不匹配时停止构建。
