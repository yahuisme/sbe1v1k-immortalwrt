# SBE1V1K flashing guide

[简体中文](sbe1v1k-first-flash.md) | English

<a id="files"></a>

## Choose a method

Check the label on the router. This guide is for **Spectrum / Askey SBE1V1K** only. If the result of a [previous write](#write-error) is still unknown, **do not power off or retry**.

Before disconnecting from the internet, save this page and download the files for your task from [one release](https://github.com/yahuisme/sbe1v1k-immortalwrt/releases/latest). The `*` stands for the filename prefix. Compare each file’s SHA-256 with its entry in `SHA256SUMS` from that release. If a value differs, stop and download the file again.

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

The stock operating system is not required, but the original low-level bootloader that runs at power-on must be intact. The Flash Assistant cannot verify this. **Stop if that bootloader was replaced or you are unsure.**

Installation and reinstallation erase the system and settings. Save important data separately on your PC, then [download and verify the matching Assistant and firmware](#files). For other images, [check compatibility](#compatibility) first. To export partitions without writing anything, follow [Backup only](#backup).

<a id="connect"></a>

### 01 Connect Device

1. On a Windows x64 PC, extract the entire `SBE1V1K-Flash-Assistant-win-x64.zip` archive. Open the extracted folder and locate `SBE1V1K-Flash-Assistant.exe`. Do not run it from inside the ZIP.
2. Put `*-squashfs-sysupgrade.bin` from the same release in the same folder as the EXE. Keep the original filename and leave the `.bin` intact so the Assistant can find and verify it automatically.
3. Temporarily disable Wi-Fi, VPNs, virtual adapters, connection sharing, network bridges, forwarding and automatic sleep on the PC.
4. Make sure no write is in progress or unconfirmed. Unplug the router’s power supply and remove all other Ethernet cables. Connect the PC’s Ethernet adapter directly to the router’s **LAN1 (2.5G) port**. **Leave the router off until the Assistant tells you to power on.**

<a id="network"></a>

#### Set up the Ethernet adapter

Run `SBE1V1K-Flash-Assistant.exe` from the extracted folder. Select the Ethernet adapter connected to LAN1. If the Assistant reports Wi-Fi, a VPN or another active connection, disconnect it. The Assistant checks again automatically. Click **Refresh** if the message does not change.

- **Automatic setup (recommended):** If this adapter normally uses DHCP with no alternate configuration, leave **Set IP automatically** checked. Verify the cable, check **Connected directly to LAN1**, click **Continue** and approve the Windows prompt. The Assistant temporarily changes only this adapter’s IPv4 settings, not DNS or the firewall. When Preparation opens, go to [step 02](#scope) to install or [select Backup Only](#backup-mode) to export partitions.
- **Manual setup:** If you normally use a static IP, automatic setup is unavailable or you decline permission, leave **Set IP automatically** unchecked and follow the instructions below. If told to exit first, confirm no write has started and close the Assistant before changing settings. If asked to check your IP after approval, there is no need to re-enter a matching static IP and mask. Check **IP checked · Direct LAN1 connection**, continue and restore the adapter manually after exiting.

<a id="ipv4"></a>

#### Enter IPv4 settings manually

In Windows Control Panel, open **Network and Internet → Network and Sharing Center → Change adapter settings**. Right-click the Ethernet adapter connected to LAN1. Select **Properties → Internet Protocol Version 4 (TCP/IPv4) → Properties**. Record the original IP and DNS settings, select **Use the following IP address**, enter the values below and save.

| PC IPv4 | Subnet mask | Default gateway and DNS |
| --- | --- | --- |
| `172.16.252.252` | `255.255.0.0` | Leave blank |

- **Using the Assistant:** Click **Refresh** in the Assistant. Verify your IP and cable, check the direct connection box and click **Continue**. Restore the original settings yourself after exiting.
- **Using a browser:** Do not start the Assistant. Reopen [172.16.252.1](http://172.16.252.1/) and [choose a recovery action](#recovery-actions).

<a id="scope"></a>

### 02 Preparation

For backup only, [select Backup Only](#backup-mode) first. To install or reinstall, leave it unchecked.

<a id="backup-scope"></a>

Choose a backup scope and check that the PC has enough free space:

| Backup scope | Contents | Free space |
| --- | --- | --- |
| Critical partitions (recommended) | Excludes the full system and user data | At least 256 MiB |
| All partitions (slower) | Includes system and user data | At least 9 GiB on NTFS or exFAT |

Click **Choose Folder** and select a folder on an internal drive that does not sync to cloud storage. Backups contain this router’s keys. Do not share them or use them on another router. Even a full backup does not guarantee a full restore.

For backup only, [choose the button for the router’s current state](#backup-start).

**To install or reinstall**, click **Boot & Back Up**. If a file picker opens, select `*-squashfs-sysupgrade.bin`. To replace the automatically detected image, click **Choose Other Firmware…** instead.

After verification, go straight to [step 03](#hold). If the file next to the EXE fails verification, **leave the router off** and download the matching image again. Do not bypass the check by choosing it manually.

<a id="backup"></a>

#### Backup only, without flashing

On Windows x64, [download and verify the Assistant ZIP](#files) and extract it completely. No `.bin` is needed. Make sure no write is in progress or unconfirmed, then follow the instructions for the current router state:

- **Router off:** Check the [original bootloader requirement](#first). Follow [step 01](#connect) to connect LAN1, run the Assistant and set up the adapter. Skip the firmware file and leave the router off.
- **Router already in recovery:** Keep power and LAN1 connected. Do not press Reset. Disconnect other networks on the PC and [set IPv4 manually](#ipv4). Run `SBE1V1K-Flash-Assistant.exe` from the extracted folder, select the LAN1 adapter, confirm the direct connection and click **Continue**.

<a id="backup-mode"></a>

On the Preparation screen, check **Backup Only**. When **Backup Preparation** appears, select the [backup scope and folder](#backup-scope).

<a id="backup-start"></a>

- Router still off: Click **Boot & Back Up** and follow [step 03](#hold).
- Already in recovery: Click only **Back Up Only (Already in Recovery)**. Do not restart the router.

<a id="backup-done"></a>

At **Backup Complete**, click **Open Backup Folder** and check the files. Once the backup is complete, [exit after backup only](#backup-exit). Do not proceed to flashing.

<a id="hold"></a>

### 03 Boot & Back Up

**Follow the Assistant window, not the router LED.** Hold Reset once, continuously:

1. At **Hold Reset and power on**, press and hold the router’s Reset button before connecting power.
2. At **Keep holding Reset**, keep the button down even when the file transfers finish.
3. Release only when the Assistant displays **Release Reset** in green. If the Assistant reports a boot timeout, release as instructed and see [Troubleshooting](#help).

The Assistant backs up and verifies the partitions automatically. For backup only, [check the files and exit](#backup-done). For installation or reinstallation, continue to step 04.

<a id="layout"></a>

### 04 Flash Firmware

If you have not backed up with the Assistant, [start at step 01](#first). At **Backup Complete**, verify the firmware filename and the detected current layout. If you see **Backup only. Do not flash.** or the layout is wrong or unknown, stop and check **Activity Log**. Do not try to flash through the web page. If you exit here after setting IPv4 manually, restore the original adapter settings.

Choose the installation method and target layout. Mainline and Expanded use the same firmware file from this project. If only one option is available, the button shows the target layout.

| Goal | Select | Effect |
| --- | --- | --- |
| Keep a compatible bootloader and layout | Reinstall System | Keeps Web U-Boot and boot settings |
| First install or default layout | Full Install · Mainline | 512 MiB for settings and packages |
| More space with firmware that supports Expanded | Full Install · Expanded | 1 GiB for settings and packages |

Full Install updates Web U-Boot and boot settings. You can [switch between Mainline and Expanded](#partitions) in either direction if the firmware meets the [target layout limits](#compatibility).

> [!WARNING]
> Both methods erase the system and settings. If the Assistant says it will rebuild the partition table, user data will also be lost, even on Mainline. Stop unless you have saved important files separately. For QWRT, [check the CDT risk and device authorization](#qwrt) first.

Click **Reinstall System** or **Full Install**. Check the target layout and what will be erased in the confirmation dialog. Choose **No** if anything differs. After confirming, do not unplug power or Ethernet, reboot, exit the Assistant or open the recovery page. Never resubmit after a [write error](#write-error).

### 05 Complete

An upload is not proof of a successful write. Wait for the Assistant’s **Complete** screen and **Firmware written** in **Activity Log**. Keep power and Ethernet connected. Do not reboot manually.

**Wait for the router to reboot automatically before clicking Finish.** The Assistant cannot detect the reboot. If you are unsure whether it has rebooted, leave the window open.

<a id="adapter"></a>

- **Automatic setup:** Click **Finish** once. The Assistant restores DHCP on the selected adapter and exits without another prompt or waiting for a new address.
- **Manual setup:** Click **Finish** to exit, then restore the original adapter settings, including DNS. If the old static IP is on a different subnet, temporarily use DHCP until you finish [first login](#login).

<a id="login"></a>

#### First login (this firmware)

1. Keep the PC connected directly to the router. If using DHCP, wait for a new address, then open [192.168.8.1](http://192.168.8.1/).
2. Sign in as `root` with a blank password. Check the model and firmware version, set an administrator password and change the Wi-Fi password.
3. Reboot from LuCI and confirm you can sign in again without the Assistant. Restore the PC’s original network settings before reconnecting to the internet.

<a id="upgrade"></a>

## Upgrade with LuCI

If you already run this firmware, can sign in to LuCI and want to keep the layout, [download and verify the firmware only](#files). This upgrade does not change the partition layout or update Web U-Boot.

1. Sign in at the current router address. Open **System → Backup / Flash Firmware** (系统 → 备份与更新) and click **Generate archive** to save the configuration on your PC.
2. Click **Flash image...** and upload `*-squashfs-sysupgrade.bin` without unpacking it.
3. Review the validation result and the option to keep settings. Clear that option when changing distributions or build configurations. You will need to configure the router again. **Click Continue only after validation passes. Never force an upgrade.**
4. Keep power and Ethernet connected and wait for the automatic reboot. If you kept settings, sign in at the previous address with your existing password and verify the version. Otherwise follow [first login](#login).

If the upgrade fails, use [Recovery Center](#recovery) only after confirming the write has stopped and this project’s Web U-Boot is already installed. Do not power off or flash again if the status is unknown.

<a id="recovery"></a>

## Web U-Boot Recovery Center

<a id="open-recovery"></a>

### Open Recovery Center

This method requires this project’s Web U-Boot to be installed. [Download and verify the files](#files) first. To back up a single partition in the browser, you need neither the firmware nor the Assistant.

**Use your browser. Do not run the Flash Assistant.** If a write is in progress or unconfirmed, [stop here](#write-error) and keep power connected. If already in Recovery Center, [choose an action](#recovery-actions) without restarting.

1. Unplug the router’s power supply and remove other Ethernet cables. Connect the PC’s Ethernet adapter directly to the router’s **LAN1 (2.5G) port**. Disconnect other networks on the PC. Record the adapter settings, then set it to obtain an IP address automatically.
2. **Connect power without pressing Reset.** Wait for the LED to blink green rapidly. Press and hold Reset during those 5 seconds. Release Reset when the LED pulses in multiple colors.
3. Open [172.16.252.1](http://172.16.252.1/) in a browser. If the PC did not get an IP address, [enter IPv4 settings manually](#ipv4) and reopen that address.

<a id="recovery-actions"></a>

Check that the page says **SBE1V1K Recovery Center**. Do not flash if the page or layout is unexpected, the layout is unknown or writing is locked. For QWRT, [check the risks and authorization](#qwrt) first.

- System will not start: [Recover the system](#restore).
- Update the bootloader without replacing the system: [Update Web U-Boot](#web-uboot).
- Back up a single partition: Open **Partition Backup**, select a partition and click **Download Partition**. Wait for the download to finish, then check the file size against the partition size on the page.

<a id="backup-exit"></a>

#### Exit after backup only

Proceed only if the backup is complete, no write was requested in this session and no operation is pending or unconfirmed.

1. Click **Finish** in the Assistant to exit and undo any automatic IP setup it performed. If you used a browser instead, close the recovery page. Restore any adapter settings you changed manually.
2. Power the router off and back on without pressing Reset.

<a id="restore"></a>

### Recover the system

[Open Recovery Center](#open-recovery) and confirm that you have saved important data. **Recovery erases the system and settings but keeps the layout and Web U-Boot.** For other firmware, [check compatibility](#compatibility) first.

1. Open **Flash Firmware**, click **Choose Firmware** and select the verified `*-squashfs-sysupgrade.bin` file.
2. Once the page recognizes the image, click **Upload and Flash Firmware**. Verify the filename and layout in the confirmation dialog. Cancel if either is wrong. Otherwise click **Confirm Flash**.
3. Keep power and Ethernet connected. Do not refresh or reboot manually. After the upload finishes, wait for **Firmware Flash Complete**. Do not retry after a [write error](#write-error).
4. Wait for the automatic reboot. If the PC still has the static recovery IP, switch to DHCP or an address on the new system’s subnet. For this project’s firmware, follow [first login](#login) at [192.168.8.1](http://192.168.8.1/) to verify the version, then restore the adapter settings.

<a id="web-uboot"></a>

### Update Web U-Boot Recovery Center

This updates only the bootloader. It keeps the partition table, boot settings, system and configuration. **Losing power during the update can prevent the router from starting. There is no automatic rollback.**

1. [Download and verify](#files) `SBE1V1K-Web-U-Boot.itb`. If an older page requires a SHA-256 value, save the matching entry from that release’s `SHA256SUMS` before going offline.
2. [Open the installed Recovery Center](#open-recovery), not a temporary Assistant session. Select **Update Web U-Boot**. Stop if this option is absent. The Assistant’s [Full Install](#first) also updates Web U-Boot but erases the system and settings.
3. Check the target partition. Mainline, Expanded and QWRT must all show `P40 · rsvd_2` (32 MiB). **Stop for any other layout, a target mismatch or a locked update.**
4. Click **Back Up Bootloader**. If the button is absent, download that partition under **Partition Backup** and return to the update page. Verify the download finished and the file is 32 MiB before proceeding.
5. Click **Choose Update** and select the `.itb` you downloaded. The page checks file and transfer integrity, not the source.
6. Once checks pass, click **Update Web U-Boot**, verify the target again and click **Confirm Update**. Do not unplug power or Ethernet, refresh or resubmit.
7. Wait for **Web U-Boot Update Complete** and the automatic reboot. Restore the adapter settings and sign in at the previous router address. Check the bootloader version next time you open Recovery Center.

**Verification Failed — Nothing Written** means the bootloader was not erased. Check the device and file before refreshing. For other errors, follow [write errors](#write-error).

<a id="help"></a>

## Troubleshooting

<a id="write-error"></a>

### Write errors or unknown status

Keep power and Ethernet connected. Leave the window and error visible. Do not exit, change network settings, refresh, reboot or resubmit. Rebooting cannot undo partition changes.

#### In the Flash Assistant

The Assistant will not restore the IP automatically after a failed or unconfirmed write. Check the full message:

- **Bootloader written. Firmware not submitted.**, **Device reports a write failure**, **Conflicting device write status** or **Final write request unconfirmed**: Keep the window open and retain your backup. Do not reboot manually. Use **Activity Log → Copy Diagnostic Summary**. Send the summary, not the backup, to the maintainer.
- **Write result unconfirmed**: Exit only if the Assistant also says **Final write request acknowledged** or **Firmware flashing started** and you have seen the router reboot automatically. Restore the adapter manually and [verify the version](#login). Exiting does not mean the write succeeded. Otherwise leave the window open and contact the maintainer.

#### In a browser

- **Preparation Request Unconfirmed**: Wait for the automatic check. Retry only if the page shows **Stopped** and explicitly allows a retry. Check the file first.
- **Preparation Status Unconfirmed**: No firmware was uploaded, but the device may still be busy. Keep power and Ethernet connected. Do not refresh or retry.
- **Failed or unconfirmed write**: Capture the error message and contact the maintainer. Do not launch the Assistant or follow its exit instructions.

### Connection, backup and login problems

| Problem | Action |
| --- | --- |
| Can't continue after selecting an adapter | Check [adapter settings](#network), click **Refresh** and reconfirm the connection. If prompted to exit first, confirm no write has started and exit before changing settings manually. |
| Image next to the EXE fails verification | Keep the router off. Download the matching image again. Don't bypass the check by selecting it manually. |
| Boot timeout | Release Reset as prompted. Check **Activity Log**. Verify the cable is in LAN1 and Windows Firewall allows inbound connections for the Assistant. |
| Backup folder ends in `.partial` | Incomplete backup. Stay connected. Use **Retry Backup** only after fixing the cause, while still in recovery and before any write. This only backs up. To install, [exit](#backup-exit) and [start over](#first). |
| A noncritical partition name differs | Only if the Assistant offers it, select **Critical partitions (recommended)** and click **Retry Backup**. Do not flash. |
| Request refused. Nothing written. | Check the device, image, backup and adapter. Don't flash if the cause is unclear. |
| DHCP restoration unverified or unexpected exit | Check the adapter only if no write started or the write succeeded and the router rebooted automatically. Restore manually if the temporary IP remains. |
| Can't open LuCI after reboot | Check whether the PC still has the static recovery IP. If you kept settings, use the previous router address. Otherwise follow [first login](#login). |

<a id="compatibility"></a>

## Other firmware and partitions

For other OpenWrt, ImmortalWrt or QWRT builds, use a trusted, complete SquashFS sysupgrade image specifically for SBE1V1K. Follow that build’s login instructions.

**File verification does not prove compatibility.** Check the firmware documentation for boot support on the target layout and the partitions used for later upgrades. Stop if you cannot confirm both.

| Layout | Max kernel | Max root filesystem | Max image (Assistant or web) | Kernel target for upgrades |
| --- | --- | --- | --- | --- |
| Mainline / QWRT | 7 MiB | 122 MiB | 129 MiB | `0:HLOS` (P25) |
| Expanded (`expanded`) | 32 MiB | 512 MiB | 545 MiB | `0:HLOS` (P28) |

The image limit includes packaging and metadata. Available RAM may further limit uploads. Expanded targets `0:HLOS` (P28), `rootfs` (P27) and `rootfs_data` (P29) by name. On Expanded, do not use images that hard-code P25 or require `rootfs_1` or `rootfs_data_1`.

<a id="qwrt"></a>

### QWRT

**Some QWRT images can erase CDT and prevent booting.** Choose **Full Install · QWRT** only for compatible Spectrum images. QWRT shares the Mainline partition table.

Verify your backup and device authorization first. Only when prompted to unlock, press Reset briefly 5 times within 10 seconds. This unlocks the current session only. It does not authorize the device. Neither tool issues authorization codes.

<a id="partitions"></a>

### Partition changes

- Full Install writes Web U-Boot to the target P40. To recreate P26, the installer copies partition 25 to verified free space and checks it by reading it back. You do not need to copy it yourself.
- On the `compact` stock layout, `rootfs` and `rsvd_2` move from P26 and P39 to P27 and P40 after rebuilding. Identify backups by original partition names.
- Expanded renames P25 to `stock_hlos`. Keeping its contents does not guarantee you can restore the stock OS. Switching back to Mainline or QWRT overwrites P25. Repartitioning isn't a secure erase.
- Routine upgrades leave Expanded's `P42 · user_data` (about 4.70 GiB) intact. Check for important data before formatting and mounting it manually. Back it up separately before switching layouts.

## Licenses

The Assistant's `licenses/` folder contains sources and licenses. [Flash Assistant and Web U-Boot build instructions](https://github.com/yahuisme/sbe1v1k-immortalwrt/blob/main/uboot/README.md) are also in `licenses/README.md` (Chinese).
