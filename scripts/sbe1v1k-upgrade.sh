# shellcheck shell=busybox
# Both profiles use the exact same, uncompressed sysupgrade archive.
# Check magic and size in one pass. dd must consume exactly the first four bytes.
sbe1v1k_size() (
	set -o pipefail
	tar -xOf "$1" "$2" | {
		local magic rest
		magic="$(dd bs=1 count=4 2>/dev/null)" && [ "$magic" = "$3" ] &&
			rest="$(wc -c)" && echo "$((rest + 4))"
	}
)

sbe1v1k_image() {
	local dir=sysupgrade-askey_sbe1v1k members control
	members="$(tar tf "$1")" || return 1
	[ "$members" = "$dir/
$dir/CONTROL
$dir/kernel
$dir/root" ] || return 1
	control="$(tar -xOf "$1" "$dir/CONTROL" && printf .)" || return 1
	[ "$control" = "BOARD=askey_sbe1v1k
SBE1V1K_LAYOUTS=mainline,large
." ] || return 1
	kernel_size="$(sbe1v1k_size "$1" "$dir/kernel" "$(printf '\320\015\376\355')")" || return 1
	root_size="$(sbe1v1k_size "$1" "$dir/root" hsqs)" || return 1
	[ "$kernel_size" -le 7340032 ] && [ "$root_size" -le 127926272 ]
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
		EMMC_KERN_DEV=/dev/mmcblk0p25
		EMMC_ROOT_DEV=/dev/mmcblk0p27
		EMMC_DATA_DEV=/dev/mmcblk0p29
	elif sbe1v1k_part 27 chainloader 110626 8192 && sbe1v1k_part 28 kernel 118818 65536 &&
	     sbe1v1k_part 29 rootfs 184354 2097152 && sbe1v1k_part 30 rootfs_data 2281506; then
		# p30 consumes the remainder of the eMMC, including any stale tail.
		for part in /sys/class/block/mmcblk0p*; do
			[ "${part##*p}" -le 30 ] || return 1
		done
		EMMC_KERN_DEV=/dev/mmcblk0p28
		EMMC_ROOT_DEV=/dev/mmcblk0p29
		EMMC_DATA_DEV=/dev/mmcblk0p30
	else
		return 1
	fi
	sbe1v1k_image "$1"
}

# Run with pipefail in stage 2. Verify the exact prefix, including a partial last block.
sbe1v1k_write() {
	local expected actual
	local dev="$1" bytes="$2"
	shift 2
	expected="$("$@" | sha256sum)" || return 1
	"$@" | dd of="$dev" bs=64k conv=fsync || return 1
	actual="$(head -c "$bytes" "$dev" | sha256sum)" || return 1
	[ "$actual" = "$expected" ]
}

# do_stage2 ignores return codes. Finish config here and abort that shell on error.
sbe1v1k_upgrade() (
	set -o pipefail
	local dir=sysupgrade-askey_sbe1v1k backup_size kernel_size root_size
	sbe1v1k_targets "$1" || return 1
	for dev in "$EMMC_KERN_DEV" "$EMMC_ROOT_DEV" "$EMMC_DATA_DEV"; do
		[ -b "$dev" ] || return 1
	done
	if [ -n "$UPGRADE_BACKUP" ]; then
		backup_size="$(wc -c < "$UPGRADE_BACKUP")" || return 1
		[ "$backup_size" -gt 0 ] && [ "$backup_size" -le 536870912 ] || return 1
	fi
	# Invalidate the kernel first. Leave it invalid on rootfs write failure.
	sbe1v1k_write "$EMMC_KERN_DEV" 4096 head -c 4096 /dev/zero || return 1
	sbe1v1k_write "$EMMC_ROOT_DEV" "$root_size" tar -xOf "$1" "$dir/root" || return 1
	sbe1v1k_write "$EMMC_KERN_DEV" "$kernel_size" tar -xOf "$1" "$dir/kernel" || return 1
	if [ -n "$UPGRADE_BACKUP" ]; then
		sbe1v1k_write "$EMMC_DATA_DEV" "$backup_size" cat "$UPGRADE_BACKUP"
	else
		sbe1v1k_write "$EMMC_DATA_DEV" 4096 head -c 4096 /dev/zero
	fi
)
