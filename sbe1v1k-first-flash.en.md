# SBE1V1K flashing guide

[简体中文](sbe1v1k-first-flash.md) | English

<a id="files"></a>

## Choose a method

For **Spectrum / Askey SBE1V1K** only. Before going offline, download the files from [one release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest) and check them against `SHA256SUMS`. If a check fails, download again. Don't unpack the `.bin`.

| Starting point | Task | Required files |
| --- | --- | --- |
| Original low-level bootloader intact | [Install, reinstall or switch layouts](#first) | `*-squashfs-sysupgrade.bin`<br>`SBE1V1K-Flash-Assistant-win-x64.zip` |
| Running this firmware with access to LuCI | [Upgrade](#upgrade) | `*-squashfs-sysupgrade.bin` |
| System won't boot, this project's Web U-Boot Recovery Center installed | [Recover the system](#recovery) | `*-squashfs-sysupgrade.bin` |
| Recovery Center offers a bootloader update | [Update Web U-Boot](#web-uboot) | `SBE1V1K-Web-U-Boot.itb` |
| Back up multiple partitions | [Backup only](#backup) | `SBE1V1K-Flash-Assistant-win-x64.zip` |

[Other firmware](#compatibility) · [Troubleshooting](#help) · If a [previous write](#write-error) is unresolved, **don't power off or retry**.

<a id="first"></a>

## Install or reinstall without opening the case

You need the original low-level bootloader, not the stock OS. The Assistant can't verify its origin. **Stop if it was replaced or you're unsure.**

**Installation and reinstallation erase the system and settings.** Save important data and [download the matching Assistant and firmware](#files). For other images, [check compatibility](#compatibility) first.

<a id="connect"></a>

### 01 Connect Device

1. Extract the entire Assistant ZIP on Windows x64. Put the matching `.bin` next to the EXE. Keep its name for automatic verification.
2. Disable Wi-Fi, VPNs, virtual adapters, sharing, bridging, forwarding and automatic sleep.
3. Check no write is pending. Power off the router and unplug other Ethernet cables. Connect a dedicated adapter directly to **LAN1 (2.5G)**. Wait for the Assistant's prompt before powering on.

<a id="network"></a>

Run `SBE1V1K-Flash-Assistant.exe` from the extracted folder. Select the LAN1 adapter. The Assistant rechecks when you disconnect other networks. Click **Refresh** if the prompt remains.

- **Set IP automatically** (DHCP, no alternate configuration): Enable this option, check **Connected directly to LAN1**, then click **Continue** and approve. The Assistant temporarily changes only this adapter’s IPv4, not DNS or the firewall.
- **Manual setup** (static IP, automatic setup unavailable or permission declined): Uncheck **Set IP automatically**. Record your settings, enter the values below and save. Click **Refresh**, confirm the IP and direct connection, then click **Continue**.

| PC IPv4 | Subnet mask | Default gateway and DNS |
| --- | --- | --- |
| `172.16.252.252` | `255.255.0.0` | Leave blank |

If the DHCP lease matches the target IP, you still need to set it manually.

If prompted after approval, compare the IP and mask. No change is needed if the address is static and both values match. Select **IP checked · Direct LAN1 connection** and continue. Restore settings manually after exit.

<a id="scope"></a>

### 02 Preparation

| Backup scope | Contents | Free space |
| --- | --- | --- |
| Critical partitions (recommended) | Excludes the full system and user data | At least 256 MiB |
| All partitions (slower) | Includes system and user data | At least 9 GiB on NTFS or exFAT |

Click **Choose Folder**. Use a non-synced folder on a local fixed drive. Backups contain keys. Never share them or use them on another device. Even a full backup doesn't guarantee a full restore.

**To install or reinstall**, click **Boot & Back Up** and select `*-squashfs-sysupgrade.bin` if prompted. To replace the detected image, click **Choose Other Firmware…** instead. After verification, follow [step 03](#hold).

<a id="backup"></a>

#### Backup only, without flashing

On Windows x64 you need only the [Assistant ZIP](#files). Confirm no write has started. Connect as shown below. Check **Backup Only**, select the [scope and folder](#scope) in **Backup Preparation**, then use the matching button.

| Router state | Connection | Start backup |
| --- | --- | --- |
| Powered off, original low-level bootloader intact | Follow [step 01](#connect) without the `.bin` | Click **Boot & Back Up** and follow [step 03](#hold) |
| Already in recovery | **Keep power and LAN1 connected. Don't press Reset.** Disable other networks, extract the ZIP and follow [manual setup](#network). Enter the IPv4 address and mask; leave the gateway and DNS blank. | Choose **Back Up Only (Already in Recovery)** |

At **Backup Complete**, click **Open Backup Folder** to check the files. Click **Finish** to exit. Automatic setup restores DHCP. For manual setup, restore your original adapter settings. Follow [Exit after backup only](#backup-exit).

<a id="hold"></a>

### 03 Boot & Back Up

Hold Reset once. **Follow the Assistant, not the router LED or a timer.**

1. **Hold Reset and power on**: Hold Reset before connecting power.
2. **Keep holding Reset** even after the files finish transferring.
3. Release only when the Assistant shows **Release Reset** in green. Wait for backup and verification. For [backup only](#backup), stop here. Otherwise continue.

<a id="layout"></a>

### 04 Flash Firmware

Skipped steps 01–03? [Connect and back up first](#first). At **Backup Complete**, check the filename and current layout. If only backup is available or the layout is wrong or unknown, stop. Check **Activity Log**. Don't try to flash via the web page. If you exit here after manual IP setup, restore your original adapter settings.

One image supports Mainline (default) and Expanded. With only one option, the button shows the layout.

| Goal | Select | Effect |
| --- | --- | --- |
| Keep a compatible bootloader and layout | Reinstall System | Keeps Web U-Boot and boot settings |
| First install or default layout | Full Install · Mainline | 512 MiB for settings and packages |
| More space with firmware that supports Expanded | Full Install · Expanded | 1 GiB for settings and packages |

Full Install updates Web U-Boot and boot settings. It can switch layouts in either direction. [Check the size limits for each layout](#compatibility).

- [Rebuilding the partition table](#partitions) **erases the system, settings and user data**, even on Mainline. Stop unless you've backed up your data separately.
- QWRT may erase CDT and prevent booting. [Check backups and authorization](#qwrt) first.

Click **Reinstall System** or **Full Install**. Check the target and what will be erased. Choose **No** if anything differs. Once confirmed, don't unplug power or Ethernet, reboot, exit or open the recovery page. Never resubmit after a [write error](#write-error).

### 05 Complete

Wait for the Assistant’s **Complete** screen, not just upload completion. **Firmware written** appears in the **Activity Log**. Keep power and Ethernet connected. Don't reboot manually.

**Wait for the router to reboot automatically, then click Finish.** The Assistant can't detect the reboot.

<a id="adapter"></a>

- **Automatic setup:** Click **Finish** once to restore DHCP and exit. No second prompt or wait for a new IP address.
- **Manual setup:** Restore the original adapter settings, including DNS, after exiting. If your static IP is on another subnet, use DHCP until you finish [first login](#login), then restore your settings.

<a id="login"></a>

#### First login (this firmware)

1. If using DHCP, wait for the PC to get a new address.
2. Open [192.168.8.1](http://192.168.8.1/). Sign in as `root` with a blank password. Check the model and version, set an administrator password and change the Wi-Fi password.
3. Reboot to confirm the router starts on its own. Restore the PC's original settings and reconnect to the internet.

<a id="upgrade"></a>

## Upgrade with LuCI

For this firmware, [download just the `.bin`](#files). Upgrades keep the layout and Web U-Boot.

1. Open **System → Backup / Flash Firmware** (系统 → 备份与更新). Click **Generate archive** to save your configuration.
2. Click **Flash image...** and upload `*-squashfs-sysupgrade.bin`. Don't keep settings across distributions or build configurations. **Click Continue only after validation passes. Never force an upgrade.**
3. Stay connected and wait for the automatic reboot. If you kept settings, sign in at the previous address and check the version. Otherwise follow [First login](#login).

After a failed upgrade, use [Recovery Center](#recovery) only once the write has stopped. If unsure, don't power off or flash again.

<a id="recovery"></a>

## Web U-Boot Recovery Center

<a id="open-recovery"></a>

### Open Recovery Center

Requires this project's installed Web U-Boot. [Download the files](#files) and confirm no write is pending or unresolved. **Don't run the Assistant.**

1. Power off the router and disconnect other networks. Connect directly to **LAN1 (2.5G)**. Record your adapter settings and set Ethernet to obtain an IP automatically.
2. **Power on without pressing Reset.** Hold Reset during the 5 seconds of rapid green blinking. Release when the LED pulses in multiple colors.
3. Open [172.16.252.1](http://172.16.252.1/) and look for **SBE1V1K Recovery Center**.

<a id="ipv4"></a>

No IP? Set the PC to `172.16.252.252`, mask `255.255.0.0`. Leave gateway and DNS blank. Reopen [172.16.252.1](http://172.16.252.1/).

**Don't flash if the page or layout differs or writes are locked.** For QWRT, [check risks and authorization](#qwrt) first.

- Backup only: In **Partition Backup**, select a partition and click **Download Partition**. Wait for the download, verify its size and restore the adapter settings. Follow [Exit after backup only](#backup-exit).
- Bootloader only: Skip to [Update Web U-Boot](#web-uboot).

<a id="backup-exit"></a>

**Exit after backup only:** Only after verifying the backup, with no write requested and no operation pending or unconfirmed, close the page or exit the Assistant. Power the router off and back on without pressing Reset.

<a id="restore"></a>

### Recover the system

[Open Recovery Center](#open-recovery) and confirm you've saved important data. **Recovery erases the system and settings but keeps the layout and Web U-Boot.**

1. Click **Flash Firmware → Choose Firmware** and select `*-squashfs-sysupgrade.bin`. For other images, [check compatibility](#compatibility) first.
2. Once recognized, click **Upload and Flash Firmware**. Check the filename and layout, then click **Confirm Flash**. Don't unplug power or Ethernet, refresh or reboot manually.
3. Wait for **Firmware Flash Complete** and the automatic reboot. Use DHCP or an address on the new system's subnet for [first login](#login) ([192.168.8.1](http://192.168.8.1/) for this build). Check the version, then restore the adapter settings. Don't retry after a [write error](#write-error).

<a id="web-uboot"></a>

### Update Web U-Boot Recovery Center

Only the bootloader changes. The partition table, boot settings, system and configuration stay intact. **Power loss can prevent booting. There's no automatic rollback.**

1. [Download and verify](#files) `SBE1V1K-Web-U-Boot.itb`. If an older page requires SHA-256, save the matching line from `SHA256SUMS` before going offline.
2. [Open the installed Recovery Center](#open-recovery), not a temporary Assistant session. Click **Update Web U-Boot**. Mainline, Expanded and QWRT target `P40 · rsvd_2` (32 MiB). **Stop for any other layout, target mismatch or update lock.**
3. Click **Back Up Bootloader**. If absent, download that partition under **Partition Backup**. Verify the download finished and the file is 32 MiB before continuing.
4. Click **Choose Update** and select the `.itb`. The page checks file and transfer integrity, not the source.
5. Once checks pass, click **Update Web U-Boot**, check the target and click **Confirm Update**. Don't unplug power or Ethernet, refresh or resubmit.
6. Wait for **Web U-Boot Update Complete** and the automatic reboot. Restore the adapter settings and check the system at its previous address. Check the bootloader version next time you open Recovery Center.

**Verification Failed — Nothing Written** means nothing was erased. Check the device and file before refreshing. See [write errors](#write-error) for other failures. If there's no update option, the Assistant's [Full Install](#first) also updates Web U-Boot but erases the system and settings.

<a id="help"></a>

## Troubleshooting

<a id="write-error"></a>

**Write errors or unknown status?** Keep power and Ethernet connected. Leave the window and error visible. Don't exit, change network settings, refresh, reboot or resubmit. Rebooting can't undo partition changes.

- **Web only:** If a write fails or its result is unknown, capture the page error and contact the maintainer. Don't start the Assistant or follow its exit instructions.
- **Assistant:** DHCP won't be restored automatically. Follow the Assistant messages.

  - **Device reports a write failure**, **Conflicting device write status** or **Final write request unconfirmed**: Keep the window open and retain your backup. Don't reboot manually. Use **Activity Log → Copy Diagnostic Summary**. Send the summary, not the backup, to the maintainer.
  - **Write result unconfirmed**: Exit only if the Assistant says **Final write request acknowledged** or **Firmware flashing started** and you've seen the router reboot automatically. Restore the adapter manually and [verify the version](#login). Exiting doesn't mean success.
- Web: **Preparation Request Unconfirmed**: Wait for the automatic check. Retry only if the page shows **Stopped** and explicitly allows a retry. Check the file first.
- Web: **Preparation Status Unconfirmed**: No firmware was uploaded, but the device may still be busy. Keep power and Ethernet connected. Don't refresh or retry.

| Problem | Action |
| --- | --- |
| Can't continue after selecting an adapter | Check [adapter settings](#network), click **Refresh** and reconfirm the connection. If prompted to exit first, confirm no write has started and exit before changing settings manually. |
| Image next to the EXE fails verification | Keep the router off. Download the matching image again. Don't bypass the check by selecting it manually. |
| Boot timeout | Release Reset as prompted. Check **Activity Log**, LAN1 and inbound firewall rules. |
| Backup folder ends in `.partial` | Incomplete backup. Stay connected. Use **Retry Backup** only after fixing the cause, while still in recovery and before any write. This only backs up. To install, [exit](#backup-exit) and [start over](#first). |
| A noncritical partition name differs | Only if the Assistant offers it, select **Critical partitions (recommended)** and click **Retry Backup**. Do not flash. |
| Request refused. Nothing written. | Check the device, image, backup and adapter. Don't flash if the cause is unclear. |
| DHCP restoration unverified or unexpected exit | Check the adapter only if no write started or the write succeeded and the router rebooted automatically. Restore manually if the temporary IP remains. |
| Can't open LuCI after reboot | Check the PC address. If you kept settings, use the previous router address. |

<a id="compatibility"></a>

## Other firmware and partitions

Use a trusted, complete SBE1V1K SquashFS sysupgrade image (OpenWrt, ImmortalWrt or QWRT). Follow its login instructions. **File checks don't prove compatibility. Stop unless you can verify boot support and correct upgrade targets for your layout.**

| Layout | Max kernel | Max root filesystem | Max image (Assistant or web) | Kernel target for upgrades |
| --- | --- | --- | --- | --- |
| Mainline / QWRT | 7 MiB | 122 MiB | 129 MiB | `0:HLOS` (P25) |
| Expanded (`expanded`) | 32 MiB | 512 MiB | 545 MiB | `0:HLOS` (P28) |

The image limit includes packaging and metadata. Available RAM may further limit uploads. Expanded targets `0:HLOS` (P28), `rootfs` (P27) and `rootfs_data` (P29) by name. Avoid images that hard-code P25 or require `rootfs_1` or `rootfs_data_1`.

<a id="qwrt"></a>

### QWRT

**Some images can erase CDT and prevent booting.** Choose **Full Install · QWRT** only for compatible Spectrum images. QWRT shares the Mainline partition table. Check your backup and device authorization. When prompted, press Reset briefly 5 times within 10 seconds. This unlocks only the current session. Neither tool issues authorization codes.

<a id="partitions"></a>

### Partition changes

- Full Install writes Web U-Boot to the target P40. To recreate P26, the installer copies partition 25 to verified free space and checks it by reading it back.
- On the `compact` stock layout, `rootfs` and `rsvd_2` move from P26 and P39 to P27 and P40 after rebuilding. Identify backups by original partition names.
- Expanded renames P25 to `stock_hlos`. Preserving its contents doesn't restore the stock OS. Switching back to Mainline or QWRT overwrites P25. Repartitioning isn't a secure erase.
- Routine upgrades leave Expanded's `P42 · user_data` (about 4.70 GiB) intact. Check for important data before formatting and mounting it manually. Back it up separately before switching layouts.

## Licenses

The Assistant's `licenses/` folder contains sources and licenses. [Flash Assistant and Web U-Boot build instructions](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/uboot/README.md) are also in `licenses/README.md` (Chinese).
