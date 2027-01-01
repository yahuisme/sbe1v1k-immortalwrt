# SBE1V1K flashing guide

[简体中文](sbe1v1k-first-flash.md) | English

<a id="files"></a>

## Choose a method

Check the label: **Spectrum / Askey SBE1V1K** only. Do not power off or retry if a [previous write](#write-error) is unresolved.

Before going offline, save this guide and download the files from [one release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). Verify each SHA-256 against `SHA256SUMS`. Download again if it differs. `*` stands for the filename prefix.

| Starting point | Task | Required files |
| --- | --- | --- |
| Original low-level bootloader intact | [Install, reinstall or switch layouts](#first) | `*-squashfs-sysupgrade.bin`<br>`SBE1V1K-Flash-Assistant-win-x64.zip` |
| Running this firmware with access to LuCI | [Upgrade](#upgrade) | `*-squashfs-sysupgrade.bin` |
| System won't boot, this project's Web U-Boot Recovery Center installed | [Recover the system](#recovery) | `*-squashfs-sysupgrade.bin` |
| Recovery Center offers a bootloader update | [Update Web U-Boot](#web-uboot) | `SBE1V1K-Web-U-Boot.itb` |
| Back up multiple partitions | [Backup only](#backup) | `SBE1V1K-Flash-Assistant-win-x64.zip` |

[Other firmware and partitions](#compatibility) · [Troubleshooting](#help)

<a id="first"></a>

## Install or reinstall without opening the case

You need the original low-level bootloader, not the stock OS. The Assistant can't verify its origin. **Stop if it was replaced or you're unsure.**

**Installation and reinstallation erase the system and settings.** Save important data and [download and verify the matching Assistant and firmware](#files). For other images, [check compatibility](#compatibility) first. To export partitions without flashing, see [Backup only](#backup).

<a id="connect"></a>

### 01 Connect Device

1. On Windows x64, extract the entire `SBE1V1K-Flash-Assistant-win-x64.zip`. Put `*-squashfs-sysupgrade.bin` from the same release in the folder containing the extracted EXE. Do not rename or unpack the firmware.
2. Temporarily disable Wi-Fi, VPNs, virtual adapters, connection sharing, bridging, forwarding and automatic sleep.
3. Make sure no write is pending or unconfirmed. Unplug the router’s power and other Ethernet cables. Connect your PC’s Ethernet adapter directly to the router’s **LAN1 (2.5G) port**. Leave the router off until prompted.

<a id="network"></a>

#### Set up the Ethernet adapter

Run `SBE1V1K-Flash-Assistant.exe` from the extracted folder and select the adapter connected to LAN1. If prompted, disconnect Wi-Fi, VPNs or other networks. The Assistant rechecks automatically. Click **Refresh** if the message persists.

- **Automatic (recommended):** For DHCP without an alternate configuration, check **Set IP automatically** and **Connected directly to LAN1**. Click **Continue** and approve the Windows prompt. Only this adapter’s IPv4 changes temporarily, not DNS or the firewall. Go to [step 02](#scope).
- **Manual:** For a static IP, unavailable automatic setup or declined permission, leave **Set IP automatically** unchecked and use the settings below. If told to exit first, confirm no write has started before closing the Assistant.

<a id="ipv4"></a>

#### Enter IPv4 settings manually

Open **Control Panel → Network and Internet → Network and Sharing Center → Change adapter settings**. Right-click the LAN1 adapter and select **Properties → Internet Protocol Version 4 (TCP/IPv4) → Properties**. Note your IP and DNS settings. Select **Use the following IP address** and save these values:

| PC IPv4 | Subnet mask | Default gateway and DNS |
| --- | --- | --- |
| `172.16.252.252` | `255.255.0.0` | Leave blank |

- **Assistant:** No need to re-enter a matching static IP and mask. Click **Refresh**, check the cable, confirm the direct connection and click **Continue**. Restore the original settings manually after exiting.
- **Browser:** Reopen [172.16.252.1](http://172.16.252.1/) and [choose a recovery action](#recovery-actions).

<a id="scope"></a>

### 02 Preparation

Leave **Backup Only** unchecked to install or reinstall. To back up without flashing, follow [Backup only](#backup-mode).

<a id="backup-scope"></a>

| Backup scope | Contents | Free space |
| --- | --- | --- |
| Critical partitions (recommended) | Excludes the full system and user data | At least 256 MiB |
| All partitions (slower) | Includes system and user data | At least 9 GiB on NTFS or exFAT |

Select a scope and click **Choose Folder**. Use an internal drive with no cloud syncing. Backups contain device keys. Do not share them or use them on another router. Even a full backup does not guarantee a full restore.

**To install or reinstall**, click **Boot & Back Up** and select `*-squashfs-sysupgrade.bin` if prompted. To replace the detected image, click **Choose Other Firmware…** instead. After verification, follow [step 03](#hold). If verification fails, leave the router off and see [Troubleshooting](#help).

<a id="backup"></a>

#### Backup only, without flashing

[Download and verify the Assistant ZIP](#files) only. Check the [original bootloader requirement](#first). Follow [step 01](#connect) to extract the ZIP, connect LAN1 and configure the adapter. Skip the firmware file and leave the router off.

<a id="backup-mode"></a>

Check **Backup Only** on the Preparation screen. In **Backup Preparation**, select a [backup scope](#backup-scope) and click **Choose Folder** to pick a local folder.

<a id="backup-start"></a>

Click **Boot & Back Up**. When [prompted](#hold), hold Reset and power on. Release only at the green prompt and wait for verification.

<a id="backup-done"></a>

At **Backup Complete**, click **Open Backup Folder**. Check the files before [exiting](#backup-exit).

<a id="hold"></a>

### 03 Boot & Back Up

Hold Reset once. **Follow the Assistant, not the router LED or a timer.**

1. **Hold Reset and power on**: Hold Reset before connecting power.
2. **Keep holding Reset** even after the files finish transferring.
3. Release only when the Assistant shows **Release Reset** in green. If boot times out, release as prompted and see [Troubleshooting](#help).

The Assistant backs up and verifies the partitions. For backup only, [check the files and exit](#backup-done). Otherwise continue to step 04.

<a id="layout"></a>

### 04 Flash Firmware

Skipped steps 01–03? [Connect and back up first](#first). At **Backup Complete**, check the filename and current layout. If only backup is available or the layout is wrong or unknown, stop. Check **Activity Log**. Don't try to flash via the web page. If you exit here after manual IP setup, restore your original adapter settings.

One image supports Mainline (default) and Expanded. With only one option, the button shows the layout.

| Goal | Select | Effect |
| --- | --- | --- |
| Keep a compatible bootloader and layout | Reinstall System | Keeps Web U-Boot and boot settings |
| First install or default layout | Full Install · Mainline | 512 MiB for settings and packages |
| More space with firmware that supports Expanded | Full Install · Expanded | 1 GiB for settings and packages |

Full Install updates Web U-Boot and boot settings. You can [switch layouts](#partitions) in either direction. Check the [size limits](#compatibility).

> [!WARNING]
> Both methods erase the system and settings. Rebuilding the partition table also erases user data, even on Mainline. Stop unless you have a separate backup. For QWRT, [check the CDT risk and authorization](#qwrt) first.

Click **Reinstall System** or **Full Install**. Check the target layout and what will be erased. Choose **No** if anything differs. Once confirmed, do not unplug power or Ethernet, reboot, exit or open the recovery page. Never resubmit after a [write error](#write-error).

### 05 Complete

Wait for the Assistant’s **Complete** screen, not just upload completion. **Firmware written** appears in the **Activity Log**. Keep power and Ethernet connected. Don't reboot manually.

**Wait for the router to reboot automatically, then click Finish.** The Assistant can't detect the reboot. If unsure, leave the window open.

<a id="adapter"></a>

- **Automatic setup:** **Finish** restores DHCP on the selected adapter and closes the Assistant.
- **Manual setup:** Restore IP and DNS settings after exiting. If your static IP is on another subnet, use DHCP until you finish [first login](#login), then restore your settings.

<a id="login"></a>

#### First login (this firmware)

1. Stay connected by Ethernet. If using DHCP, wait for the PC to get a new address.
2. Open [192.168.8.1](http://192.168.8.1/). Sign in as `root` with a blank password. Check the model and version, set an administrator password and change the Wi-Fi password.
3. Reboot from LuCI and confirm you can sign in again. Restore the PC's original settings and reconnect to the internet.

<a id="upgrade"></a>

## Upgrade with LuCI

If you run this firmware and can access LuCI, [download and verify only the `.bin`](#files). Upgrades keep the layout and Web U-Boot.

1. Open **System → Backup / Flash Firmware** (系统 → 备份与更新). Click **Generate archive** to save your configuration.
2. Click **Flash image...** and upload `*-squashfs-sysupgrade.bin` without unpacking it. Don't keep settings across distributions or build configurations. **Click Continue only after validation passes. Never force an upgrade.**
3. Keep power and Ethernet connected and wait for the automatic reboot. If you kept settings, sign in at the previous address and check the version. Otherwise follow [First login](#login).

After a failed upgrade, use [Recovery Center](#recovery) only once the write has stopped. If unsure, don't power off or flash again.

<a id="recovery"></a>

## Web U-Boot Recovery Center

<a id="open-recovery"></a>

### Open Recovery Center

Requires this project’s installed Web U-Boot. [Download and verify the files](#files) unless you are only backing up a partition. **Do not run the Assistant.** If a write is pending or unconfirmed, [do not power off](#write-error).

1. Unplug the router’s power and other Ethernet cables. Connect the PC’s Ethernet adapter directly to **LAN1 (2.5G)** and disconnect other networks. Record the adapter settings and switch to DHCP.
2. **Power on without pressing Reset.** Hold Reset during the 5 seconds of rapid green blinking. Release when the LED pulses in multiple colors.
3. Open [172.16.252.1](http://172.16.252.1/) in a browser. If the PC did not get an IP address, [set IPv4 manually](#ipv4) and reopen the page.

<a id="recovery-actions"></a>

Check that the page says **SBE1V1K Recovery Center**. Do not flash if the page or layout is unexpected, the layout is unknown or writing is locked. For QWRT, [check the risks and authorization](#qwrt) first.

- [Recover the system](#restore) · [Update only Web U-Boot](#web-uboot)
- Back up a single partition: Open **Partition Backup**, select a partition and click **Download Partition**. Verify the completed file matches the displayed partition size.

<a id="backup-exit"></a>

#### Exit after backup only

Check the backup is complete, no write was requested and no operation is pending or unconfirmed. Click **Finish** in the Assistant or close the browser page. The Assistant undoes its automatic IP setup. Restore any manual changes yourself. Power the router off and back on without pressing Reset.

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

### Write errors or unknown status

Keep power and Ethernet connected. Leave the window and error visible. Do not exit, change network settings, refresh, reboot or resubmit. Rebooting cannot undo partition changes.

#### In the Flash Assistant

The Assistant will not restore the IP automatically after a failed or unconfirmed write.

- **Bootloader written. Firmware not submitted.**, **Device reports a write failure**, **Conflicting device write status** or **Final write request unconfirmed**: Keep the window open and retain your backup. Do not reboot manually. Use **Activity Log → Copy Diagnostic Summary**. Send the summary, not the backup, to the maintainer.
- **Write result unconfirmed**: Exit only if the Assistant also says **Final write request acknowledged** or **Firmware flashing started** and you have seen the router reboot automatically. Restore the adapter manually and [verify the version](#login). Exiting does not mean success.

#### In a browser

- **Preparation Request Unconfirmed**: Wait for the automatic check. Retry only if the page shows **Stopped** and explicitly allows a retry. Check the file first.
- **Preparation Status Unconfirmed**: No firmware was uploaded, but the device may still be busy. Keep power and Ethernet connected. Do not refresh or retry.
- **Failed or unconfirmed write**: Capture the error message and contact the maintainer. Do not launch the Assistant or follow its exit instructions.

### Connection, backup and login problems

| Problem | Action |
| --- | --- |
| Can't continue after selecting an adapter | Check [adapter settings](#network), click **Refresh** and reconfirm the connection. If prompted to exit first, confirm no write has started and exit before changing settings manually. |
| Image next to the EXE fails verification | Keep the router off. Download the matching image again. Don't bypass the check by selecting it manually. |
| Boot timeout | Release Reset as prompted. Check **Activity Log**, the LAN1 cable and inbound firewall rules. |
| Backup folder ends in `.partial` | Incomplete backup. Stay connected. Use **Retry Backup** only after fixing the cause, while still in recovery and before any write. This only backs up. To install, [exit](#backup-exit) and [start over](#first). |
| A noncritical partition name differs | Only if the Assistant offers it, select **Critical partitions (recommended)** and click **Retry Backup**. Do not flash. |
| Request refused. Nothing written. | Check the device, image, backup and adapter. Don't flash if the cause is unclear. |
| DHCP restoration unverified or unexpected exit | Check the adapter only if no write started or the write succeeded and the router rebooted automatically. Restore manually if the temporary IP remains. |
| Can't open LuCI after reboot | Check whether the PC still has the static recovery IP. If you kept settings, use the previous router address. Otherwise follow [first login](#login). |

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

**Some QWRT images can erase CDT and prevent booting.** Choose **Full Install · QWRT** only for compatible Spectrum images. QWRT shares the Mainline partition table.

Verify your backup and device authorization first. Only when prompted to unlock, press Reset briefly 5 times within 10 seconds. This unlocks the current session only. It does not authorize the device. Neither tool issues authorization codes.

<a id="partitions"></a>

### Partition changes

- Full Install writes Web U-Boot to the target P40. To recreate P26, the installer copies partition 25 to verified free space and checks it by reading it back.
- On the `compact` stock layout, `rootfs` and `rsvd_2` move from P26 and P39 to P27 and P40 after rebuilding. Identify backups by original partition names.
- Expanded renames P25 to `stock_hlos`. Preserving its contents doesn't restore the stock OS. Switching back to Mainline or QWRT overwrites P25. Repartitioning isn't a secure erase.
- Routine upgrades leave Expanded's `P42 · user_data` (about 4.70 GiB) intact. Check for important data before formatting and mounting it manually. Back it up separately before switching layouts.

## Licenses

The Assistant's `licenses/` folder contains sources and licenses. [Flash Assistant and Web U-Boot build instructions](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/uboot/README.md) are also in `licenses/README.md` (Chinese).
