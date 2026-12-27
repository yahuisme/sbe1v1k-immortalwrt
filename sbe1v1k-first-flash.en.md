# SBE1V1K flashing guide

[简体中文](sbe1v1k-first-flash.md) | English

For the Spectrum / Askey SBE1V1K. One firmware image supports Mainline, Expanded and Legacy Large layouts.

The Assistant follows the Windows display language; Web U-Boot follows the browser language. Both use Simplified Chinese for Chinese locales and English otherwise. Switch instantly at the top right, even offline.

<a id="files"></a>

## Choose a method

| Device or task | Method | Files needed |
| --- | --- | --- |
| Original low-level bootloader intact; first install, reinstall or layout change | [Install or reinstall](#first) | `*-squashfs-sysupgrade.bin`<br>`SBE1V1K-Assistant-win-x64.zip` |
| Save partitions without flashing | [Backup Only](#first) | `SBE1V1K-Assistant-win-x64.zip` |
| Running this firmware with access to LuCI | [Upgrade](#upgrade) | `*-squashfs-sysupgrade.bin` |
| System won't boot; this project's Web U-Boot is installed | [Web recovery](#recovery) | `*-squashfs-sysupgrade.bin` |
| Bootloader update only; the recovery page offers an unlocked update option | [Update Web U-Boot](#web-uboot) | `SBE1V1K-Web-U-Boot.itb` |

The Assistant needs the original network bootloader, not the stock OS. Replacing the OS or second-stage bootloader doesn't necessarily replace the low-level bootloader. The Assistant can't verify its origin. **Do not flash if the low-level bootloader has been replaced or its origin is unknown.**

### Download files

Get the files you need from the [release page](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). The Assistant automatically verifies matching firmware next to the EXE. Web U-Boot checks the update file and transfer integrity, not the source. **If verification fails, stop and download the file again.**

If your installed recovery page still has a SHA-256 field, save the `.itb` line from the same release’s `SHA256SUMS` before going offline.

### Other firmware

Use a complete OpenWrt, ImmortalWrt or QWRT SquashFS sysupgrade image for this device. For official, third-party or custom builds, use a trusted source, confirm compatibility and follow the publisher's login instructions.

| Target layout | Max kernel | Max root filesystem | Max image (Assistant or web) | Kernel partition for later upgrades |
| --- | --- | --- | --- | --- |
| Mainline (default) / QWRT | 7 MiB | 122 MiB | 129 MiB | `0:HLOS` (P25) |
| Expanded (`expanded`) | 32 MiB | 512 MiB | 545 MiB | `0:HLOS` (P28) |
| Legacy Large (`large`) | 32 MiB | 1 GiB | 1 GiB | `kernel` |

If the image doesn't specify a layout, confirm it can boot on the target layout and that later upgrades write to the partition shown above. **Model and size alone aren't enough. If unsure, stop.** Do not use unmarked Spectrum images on Legacy Large.

Expanded targets `0:HLOS` (P28), `rootfs` (P27) and `rootfs_data` (P29) by name. Do not use images that hard-code P25 for the kernel or require `rootfs_1` or `rootfs_data_1`. The upload limit includes archive overhead and metadata. Available RAM may further limit uploads. **Do not flash official images that upgrade `0:HLOS` directly on Legacy Large.**

<a id="first"></a>

## Install or reinstall without opening the case

[Check the device and files](#files) first. Use a Windows x64 PC, a dedicated Ethernet adapter and a network cable. **Installation and reinstallation erase the system and settings. Save important data first.**

### 01 Connect Device

1. Extract the entire Assistant ZIP. For automatic detection, put the `.bin` from the same release next to the EXE without renaming it.
2. Temporarily disable Wi-Fi, VPNs, virtual adapters, network sharing, bridging, forwarding and automatic sleep.
3. **Already in recovery for backup only?** Confirm no write has started and **keep power and the direct LAN1 connection intact**. Otherwise, power off the router, remove all other Ethernet cables and connect the PC directly to **LAN1 (2.5G)**. Wait for the Assistant's prompt before powering on.

<a id="network"></a>

Run `SBE1V1K 刷机助手.exe` and select the adapter connected to LAN1. Click each value to copy it.

<a id="ipv4"></a>

Note your original IP and DNS settings. Set these values manually on your PC’s Ethernet adapter:

| PC IPv4 address | Subnet mask | Default gateway and DNS |
| --- | --- | --- |
| `172.16.252.252` | `255.255.0.0` | Leave blank |

- **Web recovery:** Save, open [172.16.252.1](http://172.16.252.1/) and resume at [step 3 of Open the recovery page](#open-recovery). Do not start the Assistant.
- **Flash Assistant:** Save and click **Refresh**. Once the Assistant confirms the settings or detects the Ethernet adapter, check the cable and IP, tick the confirmation box and click **Continue**. With the router off, you can only prepare. The Assistant checks the IP automatically at power-on.

### 02 Preparation

| Backup | Contents | Free space |
| --- | --- | --- |
| Back Up Critical Partitions (recommended) | Excludes the full system and user data | At least 256 MiB |
| Back Up All Partitions | Includes the system and user data; takes longer | At least 9 GiB on NTFS or exFAT |

Click **Choose Folder** and select a non-synced folder on a local fixed drive. Keep backups private and use them only on this device. Even a full backup doesn't guarantee a complete restore.

- **Install or reinstall:** Click **Boot & Back Up** and select a compatible image if prompted. To override automatic detection, click **Choose Other Firmware** instead. Boot and backup start automatically after verification.
- **Backup Only:** Select this option to skip flashing. With the router off, click **Boot & Back Up**. If already on the recovery page and no write has started, click **Back Up Only (Already in Recovery)**. Don't press Reset in that case.

### 03 Boot & Backup

Follow the on-screen prompts. **Press and hold Reset once.** No timing is needed.

| Assistant prompt | Action |
| --- | --- |
| Hold Reset and power on | Hold Reset first, then connect power. |
| Keep holding Reset | Keep holding even when the transfer ends. |
| Release Reset | Release only when this prompt turns green. Wait for backup and verification. |

For backup only, wait for **Backup Complete**. Click **Open Backup Folder**, then **Finish** to exit. Restore your original adapter settings manually.

If the Assistant allows only backups and warns against flashing, check the layout and reason in **Activity Log**. Keep the backup. Don't repeat the boot sequence or try to flash through the web interface.

<a id="layout"></a>

### 04 Flash Firmware

After **Backup Complete**, check the filename and current layout. If only backups are allowed or the layout is wrong or unknown, stop and check **Activity Log**.

This firmware supports Mainline (`mainline`, default), Expanded (`expanded`) and existing Legacy Large (`large`) installations. You cannot create a new Legacy Large layout. **Every option erases the system and settings.**

| Option | Effect |
| --- | --- |
| Reinstall System Only | Default with a compatible bootloader. Keeps the layout, Web U-Boot and boot settings. |
| Full Install · Mainline | Settings and packages share 512 MiB. Updates Web U-Boot on partition 40 and the boot settings. |
| Full Install · Expanded | Settings and packages share 1 GiB. Updates Web U-Boot on partition 40 and the boot settings. |
| Full Install · QWRT | For compatible Spectrum images. Shares the Mainline partition table. Updates Web U-Boot on partition 40 and the boot settings. |

**QWRT only:** Some images may erase CDT and prevent boot. Check your backup and device authorization first. The Assistant and Web U-Boot do not issue authorization codes. When prompted, press Reset five times within 10 seconds. This unlocks flashing for this session only.

**Migrating from stock or switching layouts in either direction:** Choose **Full Install** for the target layout. If the Assistant prompts you to rebuild the partition table, **all data from partition 27 onward will be lost**, even on Mainline. Switching to Expanded renames partition 25 to `stock_hlos` without overwriting it. Switching to Mainline or QWRT overwrites that partition. Keeping the old kernel does not restore the stock OS. Repartitioning is not a secure erase.

Expanded keeps `P42 · user_data` (about 4.70 GiB) separate. Before first use, check for data you need, format if necessary and mount it manually. Routine system upgrades do not write to this partition. Back it up separately before switching layouts.

If partition 26 needs to be added, the Assistant first copies partition 25 to verified free space and reads it back to verify the copy.

Click **Reinstall System** or **Full Install**. Confirm only after checking the layout and what will be written. During the write, don't open the recovery page, exit the Assistant, disconnect power or Ethernet, or reboot manually. For errors, see [Write errors](#write-error).

### 05 Complete

At **Firmware written**, keep power and Ethernet connected. **Wait until you see the router reboot automatically** before clicking **Finish** and confirming exit. If it hasn't rebooted, keep waiting. Don't reboot manually.

<a id="login"></a>

**First login**

1. After exiting, set the Ethernet adapter to obtain IP and DNS addresses automatically.
2. Once the PC has a new address, open [192.168.6.1](http://192.168.6.1/) for this firmware. Log in as `root` with a blank password. Check the model and version, set an administrator password and change the Wi-Fi password.
3. Reboot the router and confirm it starts without the Assistant. Then reconnect to the internet and restore your PC's original settings.

<a id="upgrade"></a>

## Upgrade with LuCI

This keeps your layout and Web U-Boot. No Assistant is needed.

1. Open **System → Backup / Flash Firmware** (系统 → 备份与更新) and export your configuration.
2. Upload the [compatible image](#files). Don't keep settings when changing distributions or build configurations. Proceed only if validation passes. Never force an upgrade.
3. Wait for the automatic reboot, log in and check the version. If you kept settings, use the previous address. Otherwise use the new firmware's default ([192.168.6.1](http://192.168.6.1/) for this build).

**If the status is unclear, don't power off or flash again.** Use [web recovery](#recovery) only if LuCI reports a write failure and you've confirmed writing has stopped. After reinstalling, restore your configuration from backup.

<a id="recovery"></a>

## Web recovery with Web U-Boot

Requires this project's Web U-Boot to be installed. Choose either system recovery or a bootloader update.

<a id="open-recovery"></a>

### Open the recovery page

1. [Download the required files](#files). Confirm no write is in progress or unresolved. Don't run the Assistant. Disconnect other networks, connect the PC directly to **LAN1 (2.5G)** and set the adapter to obtain an IP address automatically.
2. **Power on without pressing Reset.** Press and hold Reset while the **green LED flashes rapidly (5 seconds)**. Release Reset when the LED **pulses in multiple colors**.
3. Open [172.16.252.1](http://172.16.252.1/) and look for **SBE1V1K Recovery Center**. If the PC gets no address, [set one manually](#ipv4). For a QWRT lock, [review the risk and unlock](#layout) first. **Don't flash if the layout doesn't match or writes are locked.** If **Partition Backup** opens automatically, follow the prompts to download partitions.

For a single partition, select it under **Partition Backup**, click **Download Partition** and wait for the browser to finish downloading. Use the [Assistant](#first) for batch backups.

### Recover the system

**Erases the system and settings. Keeps the layout and Web U-Boot.**

1. Click **Flash Firmware → Choose Firmware** and select the `*-squashfs-sysupgrade.bin`. If the image doesn't specify a layout, [check compatibility](#files) first.
2. Once the page recognizes the SBE1V1K firmware, click **Upload and Flash Firmware**. Check the filename and layout, then click **Confirm Flash**. Don't disconnect power or Ethernet, refresh the page or reboot manually.
3. Wait for **Firmware Flash Complete** and the automatic reboot. Set IP and DNS to automatic. Log in to the new firmware ([192.168.6.1](http://192.168.6.1/) for this build), check the version and restore the PC's original settings.

<a id="web-uboot"></a>

### Update Web U-Boot

This updates only the bootloader. It keeps the partition table, boot settings, system and configuration. **Power loss can leave the router unable to boot. There is no automatic rollback.**

1. Download `SBE1V1K-Web-U-Boot.itb` from the [project release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). [Open the recovery page](#open-recovery) without booting through the Assistant. Stop if updates are locked.
2. Click **Update Web U-Boot → Back Up Bootloader**. Wait for the download to finish and check its size: Mainline, Expanded and QWRT `P40 · rsvd_2` (32 MiB), Legacy Large `P27 · chainloader` (4 MiB). If there's no backup button, download that partition under **Partition Backup**.
3. Click **Choose Update**, select the `.itb` and wait for the automatic check. Never upload the `.itb` as system firmware.
4. Click **Update Web U-Boot**, check the target partition and click **Confirm Update**. The device erases only after verification passes. Keep power and Ethernet connected. Don't refresh or resubmit.
5. Wait for **Web U-Boot Update Complete** and the automatic reboot. Restore the adapter settings and check the system at its previous address. Check the bootloader version next time you open the recovery page.

If verification failed and the page confirms nothing was written, nothing was erased. Check the device and file before refreshing. For other errors, see [Write errors](#write-error). If an older version has no update option, use the Assistant's [Full Install](#first) instead. **This erases the system and settings.** Legacy Large requires a layout change; back up your data first.

<a id="help"></a>

## Troubleshooting

<a id="write-error"></a>

**Write errors or unknown status:** Keep power and Ethernet connected. Leave the window and error message open. Don't exit, change network settings, refresh, reboot or resubmit. An interrupted layout change can leave the partition table and boot settings out of sync. Rebooting won't roll back the change.

- **Device reports a write failure:** Check **Activity Log** to see whether the partition table, bootloader or firmware write failed. The device won't reboot automatically. Keep the backup. Click **Copy Diagnostic Summary** and send the summary to the maintainer. Do not share partition backups.
- **Write result unconfirmed:** Exit and [check the version](#login) only if the Assistant confirms the final write request, tells you to wait for an automatic reboot and you see it happen. Exiting doesn't mean success. If the final write request is unconfirmed, keep the window open and leave the adapter settings unchanged.
- **Preparation request unconfirmed:** The page hasn't uploaded the firmware. Wait for the automatic check. Retry manually only when the page allows it again.

| Problem | Action |
| --- | --- |
| Can't continue after selecting an adapter | Check the [adapter settings](#network), click **Refresh** and reconfirm the cable connection. |
| Image next to the EXE fails verification | Keep the router off. Download the matching firmware again or select another trusted, compatible image when prompted. |
| Boot fails or times out | Release Reset as prompted. Check **Activity Log**, LAN1 and inbound firewall rules. |
| Write not started, or device refused without writing | Check **Activity Log**, the device, image, backup and adapter. Don't flash if the cause is unclear. |
| Backup folder ends in `.partial` | The backup is incomplete. Confirm the device is still in recovery and no write has started. Keep power and the direct connection intact. Fix the problem, then click **Retry Backup** (backup only). |
| Can't open LuCI after reboot | Check that the PC has a new address. If you kept settings, use the previous router address. |

## Licenses

This project builds customized versions of the [launcher](https://github.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/tree/7563171dfa72aa139944b875805859467862d21c) (MIT) and [YYH HTTP U-Boot](https://github.com/YYH2913/http-uboot/tree/2e22419e8f7e52fed4103543c659ed2947851448) (GPLv2). The Assistant's `licenses` folder contains the sources, customizations and licenses. See `licenses/README.md` for [build instructions and credits](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/uboot/README.md) (in Chinese).