# shellcheck shell=busybox
# Both profiles use the exact same, uncompressed sysupgrade archive.
# The platform already includes head, tr, mktemp and sha256sum in stage 2.
RAMFS_COPY_BIN="$RAMFS_COPY_BIN tee"

# Consume exactly the header, then count the rest without buffering the image.
sbe1v1k_size() (
	set -o pipefail
	tar -xOf "$1" "$2" | {
		local h rest size used
		h="$(dd bs=1 count="$3" 2>/dev/null | hexdump -v -e '1/1 "%02x"')" || return 1
		[ "${#h}" -eq "$((2 * $3))" ] || return 1
		rest="$(wc -c)" || return 1
		size=$((rest + $3))
		case "$2" in
			*/kernel)
				[ "$size" -ge 512 ] && [ "${h:0:8}" = d00dfeed ] || return 1
				used=$((0x${h:8:8})) ;;
			*/root)
				# SquashFS v4: little-endian bytes_used at offset 40.
				[ "${h:0:8}" = 68737173 ] && [ "${h:56:4}" = 0400 ] &&
					[ "${h:88:8}" = 00000000 ] || return 1
				used=$((0x${h:86:2}${h:84:2}${h:82:2}${h:80:2})) ;;
			*) return 1 ;;
		esac
		[ "$used" -ge "$3" ] && [ "$used" -le "$size" ] && echo "$size"
	}
)

sbe1v1k_image() {
	local dir=sysupgrade-askey_sbe1v1k members control
	members="$(tar tf "$1")" || return 1
	[ "$members" = "$dir/
$dir/CONTROL
$dir/kernel
$dir/root" ] || return 1
	# Bound the read, reject NULs before ash drops them and keep the final newline.
	control="$(set -o pipefail; tar -xOf "$1" "$dir/CONTROL" | head -c 64 | tr '\000' '?' && printf .)" || return 1
	case "$control" in
		"BOARD=askey_sbe1v1k
."|"BOARD=askey_sbe1v1k
SBE1V1K_LAYOUT=$2
."|"BOARD=askey_sbe1v1k
SBE1V1K_LAYOUTS=mainline,large
.") ;;
		*) return 1 ;;
	esac
	kernel_size="$(sbe1v1k_size "$1" "$dir/kernel" 40)" || return 1
	root_size="$(sbe1v1k_size "$1" "$dir/root" 96)" || return 1
	[ "$kernel_size" -le "$(($3 * 1048576))" ] && [ "$root_size" -le "$(($4 * 1048576))" ]
}

# YYH large preserves p25 (0:HLOS) but boots the kernel from p28.
sbe1v1k_part() {
	local part="/sys/class/block/mmcblk0p$1" blocks matches sectors
	# PARTLABEL must resolve to the same single partition as the writer.
	matches="$(grep -lFx "PARTNAME=$2" /sys/class/block/mmcblk0p*/uevent)" || return 1
	[ "$matches" = "$part/uevent" ] &&
		[ "$(cat "$part/start")" = "$3" ] &&
		read -r blocks < "$part/size" || return 1
	if [ -n "$4" ]; then
		[ "$blocks" = "$4" ]
	else
		# P30 ends immediately before the 32 backup GPT sectors and header.
		read -r sectors < /sys/class/block/mmcblk0/size &&
			[ "$sectors" -le 16777216 ] && [ "$blocks" -ge 1048576 ] &&
			[ "$sectors" -eq "$(($3 + blocks + 33))" ]
	fi
}

# Check every exposed range, not just the partitions selected by PARTLABEL.
# sysfs glob order is lexical (p10 before p2), so compare half-open intervals.
sbe1v1k_ranges() {
	local path start blocks end range ranges=''
	for path in /sys/class/block/mmcblk0p*; do
		read -r start < "$path/start" && read -r blocks < "$path/size" || return 1
		case "$start:$blocks" in *[!0-9:]*|:*|*:) return 1;; esac
		[ "$start" -ge 34 ] && [ "$start" -lt 16777216 ] &&
			[ "$blocks" -gt 0 ] && [ "$blocks" -lt 16777216 ] || return 1
		end=$((start + blocks))
		[ "$end" -lt 16777216 ] || return 1
		for range in $ranges; do
			[ "$start" -ge "${range#*:}" ] || [ "$end" -le "${range%:*}" ] || return 1
		done
		ranges="$ranges $start:$end"
	done
}

sbe1v1k_targets() {
	local part
	sbe1v1k_ranges || return 1
	sbe1v1k_part 26 0:HLOS_1 96290 14336 || return 1
	# Never let a failed Expanded image check fall through to another writer.
	if sbe1v1k_part 25 stock_hlos 81954 14336; then
		sbe1v1k_part 27 rootfs 110626 1048576 && sbe1v1k_part 28 0:HLOS 1159202 65536 &&
			sbe1v1k_part 29 rootfs_data 1224738 2097152 && [ ! -e /sys/class/block/mmcblk0p30 ] &&
			sbe1v1k_part 31 econfig 3321890 16384 && sbe1v1k_part 40 rsvd_2 5201954 65536 &&
			sbe1v1k_part 42 user_data 5398562 9850846 || return 1
		EMMC_KERN_DEV=/dev/mmcblk0p28
		EMMC_ROOT_DEV=/dev/mmcblk0p27
		EMMC_DATA_DEV=/dev/mmcblk0p29
		sbe1v1k_image "$1" mainline 32 512
		return $?
	fi
	sbe1v1k_part 25 0:HLOS 81954 14336 || return 1
	if sbe1v1k_part 27 rootfs 110626 249856 && sbe1v1k_part 28 rootfs_1 360482 249856 &&
	   sbe1v1k_part 29 rootfs_data 610338 1048576 && sbe1v1k_part 40 rsvd_2 5201954 65536; then
		EMMC_KERN_DEV=/dev/mmcblk0p25
		EMMC_ROOT_DEV=/dev/mmcblk0p27
		EMMC_DATA_DEV=/dev/mmcblk0p29
		sbe1v1k_image "$1" mainline 7 122
	elif sbe1v1k_part 27 chainloader 110626 8192 && sbe1v1k_part 28 kernel 118818 65536 &&
	     sbe1v1k_part 29 rootfs 184354 2097152 && sbe1v1k_part 30 rootfs_data 2281506; then
		# p30 consumes the remainder of the eMMC, including any stale tail.
		for part in /sys/class/block/mmcblk0p*; do
			[ "${part##*p}" -le 30 ] || return 1
		done
		EMMC_KERN_DEV=/dev/mmcblk0p28
		EMMC_ROOT_DEV=/dev/mmcblk0p29
		EMMC_DATA_DEV=/dev/mmcblk0p30
		sbe1v1k_image "$1" large 32 1024
	else
		return 1
	fi
}

# Run with pipefail in stage 2. Verify the exact prefix, including a partial last block.
sbe1v1k_write() {
	local expected actual
	local dev="$1" bytes="$2" offset="$3"
	shift 3
	# FD 3 feeds the source hash while dd writes the same stream. Both pipes
	# must finish successfully before we read the device back.
	expected="$( { "$@" | tee /proc/self/fd/3 | dd of="$dev" bs=64k oflag=seek_bytes seek="$offset" conv=notrunc,fsync; } 3>&1 | sha256sum)" || return 1
	actual="$(dd if="$dev" bs=64k iflag=skip_bytes,count_bytes skip="$offset" count="$bytes" | sha256sum)" || return 1
	[ "$actual" = "$expected" ]
}

# do_stage2 ignores return codes. Finish config here and abort that shell on error.
sbe1v1k_upgrade() (
	set -o pipefail
	local dir=sysupgrade-askey_sbe1v1k backup_size kernel_size root_size header
	sbe1v1k_targets "$1" || return 1
	for dev in "$EMMC_KERN_DEV" "$EMMC_ROOT_DEV" "$EMMC_DATA_DEV"; do
		[ -b "$dev" ] || return 1
	done
	if [ -n "$UPGRADE_BACKUP" ]; then
		backup_size="$(wc -c < "$UPGRADE_BACKUP")" || return 1
		[ "$backup_size" -gt 0 ] && [ "$backup_size" -le 536870912 ] || return 1
	fi
	header="$(mktemp)" || return 1
	trap 'rm -f "$header"' EXIT
	# Exercise the stage-2 tools and byte offsets in RAM before touching eMMC.
	sbe1v1k_write "$header" 512 512 dd if=/dev/zero bs=512 count=1 iflag=fullblock || return 1
	[ "$(wc -c < "$header")" -eq 1024 ] || return 1
	# Keep the kernel invalid until both rootfs and configuration are verified.
	sbe1v1k_write "$EMMC_KERN_DEV" 4096 0 head -c 4096 /dev/zero || return 1
	sbe1v1k_write "$EMMC_ROOT_DEV" "$root_size" 0 tar -xOf "$1" "$dir/root" || return 1
	if [ -n "$UPGRADE_BACKUP" ]; then
		sbe1v1k_write "$EMMC_DATA_DEV" "$backup_size" 0 cat "$UPGRADE_BACKUP"
	else
		sbe1v1k_write "$EMMC_DATA_DEV" 4096 0 head -c 4096 /dev/zero
	fi || return 1
	# Save only the FIT sector. Wait for tar and body readback before committing it.
	tar -xOf "$1" "$dir/kernel" | {
		dd bs=512 count=1 iflag=fullblock > "$header" &&
			sbe1v1k_write "$EMMC_KERN_DEV" "$((kernel_size - 512))" 512 cat
	} || return 1
	[ "$(wc -c < "$header")" -eq 512 ] && sbe1v1k_write "$EMMC_KERN_DEV" 512 0 cat "$header"
)
