# SBE1V1K flashing guide

[简体中文](sbe1v1k-first-flash.md) | English

<a id="files"></a>

## Choose a method

Confirm the model is Spectrum / Askey SBE1V1K. Download the files from [one release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). Keep the `.bin` intact. **If verification fails, stop and download again.**

| Starting point | Task | Required files |
| --- | --- | --- |
| Original low-level bootloader intact | [Install, reinstall or change layout](#first) | `*-squashfs-sysupgrade.bin`<br>`SBE1V1K-Flash-Assistant-win-x64.zip` |
| Running this firmware with access to LuCI | [Upgrade](#upgrade) | `*-squashfs-sysupgrade.bin` |
| System won't boot, this project's Web U-Boot Recovery Center installed | [Restore the system](#recovery) | `*-squashfs-sysupgrade.bin` |
| Web U-Boot Recovery Center offers a bootloader update | [Update Web U-Boot Recovery Center](#web-uboot) | `SBE1V1K-Web-U-Boot.itb` |
| Save partitions without flashing | [Backup only](#backup) | `SBE1V1K-Flash-Assistant-win-x64.zip` |

[Other firmware](#compatibility) · [Troubleshooting](#help)

If a previous write is unresolved, **don't power off or retry**. See [write errors](#write-error).

<a id="first"></a>

## Install or reinstall without opening the case

You need the original low-level bootloader, not the stock OS. The Assistant can't verify its origin. **Don't flash if it was replaced or you aren't sure.**

**Installation and reinstallation erase the system and settings.** Save important data and [download the matching Assistant and firmware](#files). For other images, [check compatibility](#compatibility) first.

<a id="connect"></a>

### 01 Connect Device

1. Extract the entire ZIP on a Windows x64 PC. Place the matching `.bin` next to the EXE without renaming it for automatic detection and verification.
2. Disable Wi-Fi, VPNs, virtual adapters, sharing, bridging, forwarding and automatic sleep.
3. Power off the router. Unplug other Ethernet cables and connect a dedicated Ethernet adapter directly to **LAN1 (2.5G)**. Wait for the Assistant before powering on.

<a id="network"></a>

4. Run `SBE1V1K-Flash-Assistant.exe` and select the LAN1 adapter. If prompted, disconnect other networks. The Assistant checks again automatically. Click **Refresh** if the prompt remains.
5. **Set IP automatically:** Use only with DHCP and no alternate configuration. Confirm the direct connection, click **Continue** and approve the Windows prompt. The Assistant temporarily sets IPv4 on the selected adapter and opens [Preparation](#scope). It checks the IP at power-on. DNS and firewall settings stay unchanged.

If asked to check the PC's IP and mask after approval, compare them with the table below. If they match, leave them unchanged, select **IP checked · Direct LAN1 connection** and continue. In this case the Assistant cannot restore the IP automatically. Restore the original settings after exit.

**Manual setup:** If automatic setup stays disabled, you use a static IP or you decline authorization, leave **Set IP automatically** unchecked. Note the original IP and DNS settings. Enter the values below. Click a number to copy it.

| PC IPv4 | Subnet mask | Default gateway and DNS |
| --- | --- | --- |
| `172.16.252.252` | `255.255.0.0` | Leave blank |

After manual setup, click **Refresh**. Check the cable and IP. When available, select **Manual IP set · Direct LAN1 connection** and click **Continue**. The Assistant checks the IP at power-on.

<a id="scope"></a>

### 02 Preparation

| Backup scope | Contents | Free space |
| --- | --- | --- |
| Critical partitions (recommended) | Excludes the full system and user data | At least 256 MiB |
| All partitions (slower) | Includes system and user data | At least 9 GiB on NTFS or exFAT |

Click **Choose Folder**. Use a non-synced folder on a local fixed drive. Keep backups private and use them only on this device. A full backup doesn't guarantee a full restore.

For installation, click **Boot & Back Up** and select `*-squashfs-sysupgrade.bin` if prompted. To override automatic detection, click **Choose Other Firmware…** instead. Follow the prompts after verification.

<a id="backup"></a>

<details>
<summary>Backup only, without flashing</summary>

You need only the [Assistant ZIP](#files) and a Windows x64 PC. If Web U-Boot Recovery Center is already running, confirm no write has started. **Keep power and LAN1 connected. Don't press Reset.**

1. Extract the ZIP. Skip the `.bin`. For a cold start, [connect the device](#connect). If Web U-Boot Recovery Center is already running, disable other networks and start at [Run the Assistant](#network).
2. Check **Backup Only**. In **Backup Preparation**, select the [backup scope and folder](#scope). Don't select firmware.
3. With the router off, click **Boot & Back Up** and follow the [Reset prompts](#hold). If Web U-Boot Recovery Center is already running, click **Back Up Only (Already in Recovery)** instead.
4. At **Backup Complete**, click **Open Backup Folder** to check the files. Click **Finish**. Follow the prompt to restore the adapter settings automatically or manually. Stop here.

</details>

<a id="hold"></a>

### 03 Boot & Back Up

Hold Reset once. Follow the screen, not a timer.

| Assistant prompt | Action |
| --- | --- |
| Hold Reset and power on | Hold Reset first, then connect power. |
| Keep holding Reset | Keep holding even when the transfer ends. |
| Release Reset | Release only at the green prompt. Wait for backup and verification. |

<a id="layout"></a>

### 04 Flash Firmware

At **Backup Complete**, check the filename and current layout. If the Assistant allows only backups or the layout is wrong or unknown, **stop**. Check **Activity Log**. Don't try to flash through Web U-Boot Recovery Center.

One image supports Mainline (`mainline`, default) and Expanded (`expanded`).

| Goal | Select | Effect |
| --- | --- | --- |
| Keep a compatible bootloader and layout | Reinstall System | Keeps Web U-Boot Recovery Center and boot settings |
| Use the default layout | Full Install · Mainline | 512 MiB for settings and packages |
| Use a larger third-party image that supports Expanded, or get more writable space | Full Install · Expanded | 1 GiB for settings and packages |

Use **Full Install** to migrate from stock or switch layouts in either direction. It also updates Web U-Boot Recovery Center and boot settings.

If asked to [rebuild the partition table](#partitions), **the current system, settings and user data will be lost**, even on Mainline. Back up user data separately first.

QWRT only: some images can erase CDT and prevent booting. [Check the risks before unlocking](#qwrt).

Check the write scope, click **Reinstall System** or **Full Install** and confirm. Don't open Web U-Boot Recovery Center, exit the Assistant, disconnect power or Ethernet, or reboot. For [write errors](#write-error), don't resubmit.

### 05 Complete

At **Firmware written**, keep power and Ethernet connected. The Assistant can't detect a reboot. **Wait until you see the router reboot automatically** before clicking **Finish** and confirming exit. Don't reboot manually.

<a id="login"></a>

#### First login (this firmware)

1. With automatic setup, the Assistant restores DHCP after you confirm the reboot and exits without waiting for a new IP address. If restoration is unverified or the Assistant closes unexpectedly, check the selected adapter only after verifying no write started or the router rebooted successfully. Restore DHCP manually if needed. For manual setup, set Ethernet to obtain IP and DNS automatically before signing in.
2. Once the PC has a new address, open [192.168.8.1](http://192.168.8.1/). Log in as `root` with a blank password. Check the model and version, set an administrator password and change the Wi-Fi password.
3. Reboot the router to confirm it starts without the Assistant. Reconnect to the internet and restore the PC's original settings.

<a id="upgrade"></a>

## Upgrade with LuCI

If you can log in to this firmware, [download just the `.bin`](#files). Upgrades keep the layout and Web U-Boot Recovery Center.

1. Open **System → Backup / Flash Firmware** (系统 → 备份与更新) and export your configuration.
2. Upload `*-squashfs-sysupgrade.bin`. Don't keep settings when changing distributions or build configurations. **Proceed only if validation passes. Never force an upgrade.**
3. Wait for the automatic reboot. Log in and check the version. If you kept settings, use the previous address. Otherwise use the new firmware's default ([192.168.8.1](http://192.168.8.1/) for this build).

Use [Web U-Boot Recovery Center](#recovery) only after a reported failure and a confirmed stop. If unsure, don't power off or flash again.

<a id="recovery"></a>

## Web U-Boot Recovery Center

<a id="open-recovery"></a>

### Open Web U-Boot Recovery Center

This project's Web U-Boot Recovery Center must already be installed. [Download the files](#files) first. Confirm no write is pending or unresolved. **Don't run the Assistant.**

1. Disconnect other networks and connect the PC directly to **LAN1 (2.5G)**. Note your settings and set Ethernet to obtain an IP automatically.
2. **Power on without pressing Reset.** Hold Reset during the 5 seconds of rapid green blinking. Release when the LED pulses in multiple colors.
3. Open [172.16.252.1](http://172.16.252.1/) and look for **SBE1V1K Recovery Center**.

<a id="ipv4"></a>

No IP? Set the PC to `172.16.252.252`, mask `255.255.0.0`. Leave gateway and DNS blank. Reopen [172.16.252.1](http://172.16.252.1/).

**Don't flash if the layout is wrong or writes are locked.** QWRT may prevent booting. [Check authorization and backups](#qwrt) first. For one partition, select it under **Partition Backup**, click **Download Partition** and wait for the download to finish.

<a id="restore"></a>

### Recover the system

**Erases the system and settings. Keeps the layout and Web U-Boot Recovery Center.** For a bootloader update only, skip to [Update Web U-Boot Recovery Center](#web-uboot).

1. Click **Flash Firmware → Choose Firmware**. Select `*-squashfs-sysupgrade.bin`. For other firmware, [check compatibility](#compatibility) first.
2. Once the page recognizes the image, click **Upload and Flash Firmware**. Check the filename and layout, then click **Confirm Flash**. Don't disconnect power or Ethernet, refresh or reboot manually.
3. Wait for **Firmware Flash Complete** and the automatic reboot. Set IP and DNS to automatic. Log in ([192.168.8.1](http://192.168.8.1/) for this build), [check the version and change passwords](#login), then restore the PC settings.

<a id="web-uboot"></a>

### Update Web U-Boot Recovery Center

Keeps the partition table, boot settings, system and configuration. **Power loss can prevent booting. There is no automatic rollback.**

1. Download `SBE1V1K-Web-U-Boot.itb` from the [release page](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). If the page requires SHA-256, save the matching `.itb` line from `SHA256SUMS` before going offline.
2. [Open the installed Web U-Boot Recovery Center](#open-recovery). Do not boot through the Assistant. Stop if updates are locked.
3. Check the target under **Update Web U-Boot**. Mainline, Expanded and QWRT use `P40 · rsvd_2` (32 MiB). Stop for any other layout or if the target differs.
4. Click **Back Up Bootloader**. If there's no backup button, download that partition under **Partition Backup**. Verify the download finished and the file is 32 MiB before continuing.
5. Click **Choose Update** and select the `.itb`. The page checks file and transfer integrity, not the source.
6. Once checked, click **Update Web U-Boot**, verify the target partition and click **Confirm Update**. Keep power and Ethernet connected. Don't refresh or resubmit.
7. Wait for **Web U-Boot Update Complete** and the automatic reboot. Restore the adapter settings and check the system at its previous address. Check the bootloader version next time you open Web U-Boot Recovery Center.

**Verification Failed — Nothing Written** means nothing was erased. Check the device and file before refreshing. See [write errors](#write-error) for other failures. If there's no update option, the Assistant's [Full Install](#first) also updates the bootloader but erases the system and settings.

<a id="help"></a>

## Troubleshooting

<a id="write-error"></a>

**Write errors or unknown status:** The Assistant will not restore DHCP automatically. Keep power and Ethernet connected. Leave the window and error message open. Don't exit, change network settings, refresh, reboot or resubmit. Rebooting cannot undo a layout change.

- **Device reports a write failure:** Check **Activity Log** to see whether the partition table, bootloader or firmware write failed. The device won't reboot automatically. Keep the backup. Click **Copy Diagnostic Summary** and send the summary to the maintainer. Do not share partition backups.
- **Write result unconfirmed:** Exit and [check the version](#login) only if the Assistant confirms the final write request, tells you to wait for an automatic reboot and you see it happen. Exiting doesn't mean success. If the final write request is unconfirmed, keep the window open and leave the adapter settings unchanged.
- **Preparation request unconfirmed:** The page hasn't uploaded the firmware. Wait for the automatic check. Retry manually only when the page allows it again.

| Problem | Action |
| --- | --- |
| Can't continue after selecting an adapter | Check the [adapter settings](#network), click **Refresh** and reconfirm the cable connection. |
| Image next to the EXE fails verification | Keep the router off. Download the matching firmware again. |
| Boot fails or times out | Release Reset as prompted. Check **Activity Log**, LAN1 and inbound firewall rules. |
| Write not started, or device refused without writing | Check **Activity Log**, the device, image, backup and adapter. Don't flash if the cause is unclear. |
| Backup folder ends in `.partial` | The backup is incomplete. Confirm the device is still running Web U-Boot Recovery Center and no write has started. Keep power and the direct connection intact. Fix the problem, then click **Retry Backup** (backup only). |
| Can't open LuCI after reboot | Check that the PC has a new address. If you kept settings, use the previous router address. |

<a id="compatibility"></a>

## Other firmware and partitions

Use a trusted, complete OpenWrt, ImmortalWrt or QWRT SquashFS sysupgrade image for this device. Follow its login instructions. **Confirm it boots on your layout and that upgrades target the correct partitions. Passing file checks does not prove compatibility. If unsure, stop.**

| Target layout | Max kernel | Max root filesystem | Max image (Assistant or web) | Kernel partition for later upgrades |
| --- | --- | --- | --- | --- |
| Mainline (default) / QWRT | 7 MiB | 122 MiB | 129 MiB | `0:HLOS` (P25) |
| Expanded (`expanded`) | 32 MiB | 512 MiB | 545 MiB | `0:HLOS` (P28) |

Expanded targets `0:HLOS` (P28), `rootfs` (P27) and `rootfs_data` (P29) by name. Do not use images that hard-code P25 for the kernel or require `rootfs_1` or `rootfs_data_1`. The upload limit includes archive overhead and metadata. Available RAM may further limit uploads.

<a id="qwrt"></a>

### QWRT

**Some images can erase CDT and prevent booting.** Select **Full Install · QWRT** only for compatible Spectrum images. QWRT shares the Mainline partition table. Verify your backup and device authorization. When prompted to unlock, press Reset five times within 10 seconds. This applies only to the current session. Neither tool issues authorization codes.

<a id="partitions"></a>

### Partition changes

- Full Install writes Web U-Boot to partition 40 in the target layout. To recreate partition 26, the installer first copies partition 25 to verified free space and checks the copy by reading it back.
- On the `compact` stock layout, `rootfs` and `rsvd_2` are partitions 26 and 39, respectively. After rebuilding, they are partitions 27 and 40. Identify backups by the original partition names.
- Switching to Expanded renames partition 25 to `stock_hlos`. Keeping its contents doesn't restore the stock OS. Switching to Mainline or QWRT overwrites it. Repartitioning isn't a secure erase.
- Routine upgrades leave Expanded's `P42 · user_data` (about 4.70 GiB) alone. Check for important data before formatting and mounting it manually. Back it up separately before switching layouts.

## Licenses

See the Assistant's `licenses/` folder for sources and licenses. [Build instructions and credits](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/uboot/README.md) are also in `licenses/README.md` (Chinese).
