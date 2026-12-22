# Validate the exact members emmc.sh will consume before it invalidates the kernel.
sbe1v1k_image() {
	local dir=sysupgrade-askey_sbe1v1k members control kernel root
	members="$(tar tf "$1")" || return 1
	[ "$members" = "$dir/
$dir/CONTROL
$dir/kernel
$dir/root" ] || return 1
	control="$(tar -xOf "$1" "$dir/CONTROL")" || return 1
	case "$control" in
	"BOARD=askey_sbe1v1k
SBE1V1K_LAYOUTS=mainline,large") ;;
	"BOARD=askey_sbe1v1k"|"BOARD=askey_sbe1v1k
SBE1V1K_LAYOUT=mainline") [ "$2" = mainline ] || return 1 ;;
	*) return 1 ;;
	esac
	# Count bytes without relying on verbose tar output or buffering payloads.
	kernel="$(tar -xOf "$1" "$dir/kernel" | wc -c)" || return 1
	root="$(tar -xOf "$1" "$dir/root" | wc -c)" || return 1
	[ "$kernel" -gt 0 ] && [ "$kernel" -le 7340032 ] &&
		[ "$root" -gt 0 ] && [ "$root" -le 127926272 ]
}

# YYH large preserves p25 (0:HLOS) but boots the kernel from p28.
sbe1v1k_part() {
	local part="/sys/class/block/mmcblk0p$1" blocks
	grep -qx "PARTNAME=$2" "$part/uevent" &&
		[ "$(cat "$part/start")" = "$3" ] &&
		read -r blocks < "$part/size" || return 1
	if [ -n "$4" ]; then
		[ "$blocks" = "$4" ]
	else
		[ "$blocks" -ge 1048576 ]
	fi
}

sbe1v1k_targets() {
	local part
	sbe1v1k_part 25 0:HLOS 81954 14336 && sbe1v1k_part 26 0:HLOS_1 96290 14336 || return 1
	if sbe1v1k_part 27 rootfs 110626 249856 && sbe1v1k_part 29 rootfs_data 610338 1048576 &&
	   sbe1v1k_part 40 rsvd_2 5201954 65536; then
		sbe1v1k_image "$1" mainline || return 1
		EMMC_KERN_DEV=/dev/mmcblk0p25
		EMMC_ROOT_DEV=/dev/mmcblk0p27
		EMMC_DATA_DEV=/dev/mmcblk0p29
	elif sbe1v1k_part 27 chainloader 110626 8192 && sbe1v1k_part 28 kernel 118818 65536 &&
	     sbe1v1k_part 29 rootfs 184354 2097152 && sbe1v1k_part 30 rootfs_data 2281506; then
		# p30 consumes the remainder of the eMMC, including any stale tail.
		for part in /sys/class/block/mmcblk0p*; do
			[ "${part##*p}" -le 30 ] || return 1
		done
		sbe1v1k_image "$1" large || return 1
		EMMC_KERN_DEV=/dev/mmcblk0p28
		EMMC_ROOT_DEV=/dev/mmcblk0p29
		EMMC_DATA_DEV=/dev/mmcblk0p30
	else
		return 1
	fi
}
