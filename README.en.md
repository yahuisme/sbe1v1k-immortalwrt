# SBE1V1K ImmortalWrt

[简体中文](README.md) | English

Firmware for the Spectrum / Askey SBE1V1K, built from the [official ImmortalWrt master branch](https://github.com/immortalwrt/immortalwrt/tree/master).

## Downloads

[Latest release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) · [Choose files for your device](sbe1v1k-first-flash.en.md#files)

| File | Tool version | Use |
| --- | --- | --- |
| `*-squashfs-sysupgrade.bin` | — | [Install or reinstall](sbe1v1k-first-flash.en.md#first), [upgrade](sbe1v1k-first-flash.en.md#upgrade) or [restore the system via Web U-Boot Recovery Center](sbe1v1k-first-flash.en.md#recovery). Do not unpack. |
| `SBE1V1K-Flash-Assistant-win-x64.zip` | `20270101-r2` | Install, reinstall or [back up only](sbe1v1k-first-flash.en.md#backup). On Windows x64, extract the entire ZIP and run `SBE1V1K-Flash-Assistant.exe`. |
| `SBE1V1K-Web-U-Boot.itb` | `20270101-r2` | [Update an installed Web U-Boot Recovery Center](sbe1v1k-first-flash.en.md#web-uboot) without changing the system or settings. |
| `SHA256SUMS` | — | Verify the SHA-256 checksums of these files. |

**Installation, reinstallation and web recovery erase the system and settings.** Install or reinstall with the Assistant and firmware from the same release. Upgrades and web recovery need only the firmware. Web recovery requires this project's installed Web U-Boot Recovery Center.

## Features

- Install without opening the case if the original low-level bootloader is intact. The Assistant backs up and verifies partitions before installation and can [switch layouts](sbe1v1k-first-flash.en.md#layout).
- One image supports Mainline (`mainline`, default) and Expanded (`expanded`), with 512 MiB and 1 GiB of writable space respectively. [Other firmware](sbe1v1k-first-flash.en.md#compatibility)
- Switch between Simplified Chinese and English offline in the upper right of the Assistant or Web U-Boot Recovery Center.
- Software and hardware flow offloading are on by default. Results depend on the driver and traffic.
- LuCI includes Simplified Chinese and the Aurora theme.

## Included apps

| App | Function |
| --- | --- |
| [Fan Control](https://github.com/yahuisme/packages/tree/main/luci-app-sbe1v1k-fancontrol) | Monitor temperature, PWM and RPM. Choose automatic, quiet, boost or full speed. Overheat protection stays on. |
| [WiFi 7](https://github.com/yahuisme/packages/tree/main/luci-app-wifi7) | Manage all three bands, MLO and connected clients. |
| [EasyMesh](https://github.com/yahuisme/packages/tree/main/luci-app-easymesh) | Set up controllers and agents and check backhaul status. Disabled by default. |
| [EasyProxy](https://github.com/yahuisme/packages/tree/main/luci-app-easyproxy) | Manage proxy connections. Includes sing-box-tiny. Requires configuration. |
| Aurora Config | Customize the theme and interface. |
| Terminal | Run shell commands in the browser. |
| Wake on LAN | Wake devices on the local network. |

Update the theme, configuration app and Chinese language pack through [Aurora's signed APK feed](https://github.com/eamonxg/luci-theme-aurora).

## Defaults

These apply after a fresh install or an upgrade without keeping settings. Set an administrator password and change the Wi-Fi password at first login.

- LuCI: [192.168.8.1](http://192.168.8.1/)
- Username: `root` (leave the password blank)
- Wi-Fi password: `12345678`
- Hostname: `SBE1V1K`
- LAN IPv6: router advertisements enabled, DHCPv6 server disabled

These presets apply when all three bands are detected and Wi-Fi is unconfigured. Keeping settings preserves Wi-Fi configuration. Adjust the country code (default `US`) to local regulations. Power levels are settings, not measurements.

| Setting | 2.4 GHz | 5 GHz | 6 GHz |
| --- | --- | --- | --- |
| Status | On | On | Off |
| SSID | `SBE1V1K` | `SBE1V1K` | `SBE1V1K-6G` |
| Encryption | WPA2-PSK | WPA2-PSK | WPA3-SAE |
| Channel | 1 | 36 | 37 |
| Mode | EHT20 | EHT160 | EHT320 |
| TX power | 25 dBm | 25 dBm | 25 dBm |

## Builds and releases

Builds run daily or on demand through [GitHub Actions](https://github.com/yahuisme/sbe1v1k-immortalwrt/actions/workflows/SBE1V1K.yaml). Only the latest release is kept. Build records are retained for 30 days.

[Building the Assistant and Web U-Boot](uboot/README.md) · [Patches and sources](user/sbe1v1k-patches/SOURCES.md) (in Chinese)