# SBE1V1K ImmortalWrt

[简体中文](README.md) | English

Firmware for the Spectrum / Askey SBE1V1K, built from the [official ImmortalWrt master branch](https://github.com/immortalwrt/immortalwrt/tree/master).

## Downloads

[Latest release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [Install or reinstall](sbe1v1k-first-flash.en.md#first) · [Upgrade](sbe1v1k-first-flash.en.md#upgrade) · [Web recovery](sbe1v1k-first-flash.en.md#recovery) · [Update Web U-Boot](sbe1v1k-first-flash.en.md#web-uboot)

SBE1V1K Assistant detects firmware from the same release. You can also select a compatible OpenWrt or ImmortalWrt image. Upgrades and web recovery need only the firmware. [Check layout and file compatibility](sbe1v1k-first-flash.en.md#files) first.

| File | Use |
| --- | --- |
| `*-squashfs-sysupgrade.bin` | Install, upgrade or recover. Do not unpack. |
| `SBE1V1K-Assistant-win-x64.zip` | Offline assistant for Windows x64. Extract the entire ZIP and run `SBE1V1K 刷机助手.exe`. |
| `SBE1V1K-Web-U-Boot.itb` | Update an existing compatible Web U-Boot through its web interface without reinstalling the system. |
| `SHA256SUMS` | Optional SHA-256 checksums for all three files. |

**Installation, reinstallation and web recovery erase the system and settings.** Web recovery and standalone bootloader updates each require an installed version of Web U-Boot that supports the operation.

## Features

- Switch between Simplified Chinese and English offline in the upper right of the Assistant or Web U-Boot.
- With the original low-level bootloader intact, you don't need to restore the stock OS. The Assistant backs up and verifies critical partitions by default, or all partitions on request, before installation.
- If the Assistant detects a compatible bootloader, it defaults to **Reinstall System Only**. **Full Install** also updates Web U-Boot.
- One image supports Mainline (`mainline`, default) and Expanded (`expanded`), with 512 MiB and 1 GiB of writable system space respectively. Legacy Large (`large`) users can keep upgrading with this project’s firmware or [switch layouts](sbe1v1k-first-flash.en.md#layout) using the Assistant. Web U-Boot and the Assistant also recognize QWRT for compatible third-party firmware.
- Software and hardware flow offloading are enabled by default. Results depend on the driver and traffic type.
- Includes Simplified Chinese translations for LuCI and the Aurora theme. The Storage section on the overview page shows the eMMC model, capacity, estimated wear and pre-EOL status.

## Included apps

| App | Function |
| --- | --- |
| [Fan Control](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol) | Monitor temperature, PWM and RPM. Choose automatic, quiet, boost or full speed. Overheat protection stays on. |
| [WiFi 7](https://github.com/yahuisme/packages/tree/main/luci-app-wifi7) | Manage all three bands, MLO and connected clients. |
| [HomeProxy](https://github.com/yahuisme/packages/tree/main/luci-app-homeproxy) | Manage proxy connections. Includes sing-box-tiny. Requires configuration. |
| Aurora Config | Customize the theme and interface. |
| Terminal | Run shell commands in the browser. |
| Wake on LAN | Wake devices on the local network. |

Update the theme, configuration app and Chinese language pack through [Aurora's signed APK feed](https://github.com/eamonxg/luci-theme-aurora).

## Defaults

These apply after a fresh install or an upgrade without keeping settings. Set an administrator password and change the Wi-Fi password at first login.

- LuCI: [192.168.6.1](http://192.168.6.1/)
- Username: `root` (leave the password blank)
- Wi-Fi password: `12345678`
- Hostname: `SBE1V1K`
- LAN IPv6: router advertisements enabled, DHCPv6 server disabled

When all three bands are first detected and the wireless configuration is empty, the system applies these settings by band without renumbering radios. Upgrades that keep settings preserve your Wi-Fi configuration. Set the country code (default `US`) to comply with local regulations. Power levels are configured values, not measurements.

| Setting | 2.4 GHz | 5 GHz | 6 GHz |
| --- | --- | --- | --- |
| Status | On | On | Off |
| SSID | `SBE1V1K` | `SBE1V1K` | `SBE1V1K-6G` |
| Encryption | WPA2-PSK | WPA2-PSK | WPA3-SAE |
| Channel | 1 | 36 | 37 |
| Mode | EHT20 | EHT160 | EHT320 |
| TX power | 23 dBm | 25 dBm | 25 dBm |

## Builds and releases

Builds run daily or on demand through [GitHub Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml). Only the latest release is kept. Build records are retained for 30 days.

[Building the Assistant and Web U-Boot](uboot/README.md) · [Patches and sources](user/sbe1v1k-patches/SOURCES.md) (in Chinese)
