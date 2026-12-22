"""Route eMMC upgrades and declare both layouts before tar creation and signing."""
from pathlib import Path


board_line = 'echo "BOARD=${board}" > "${tmpdir}/sysupgrade-${board}/CONTROL"'
layout = """if [ "$board" = askey_sbe1v1k ]; then
    echo 'SBE1V1K_LAYOUTS=mainline,large' >> "${tmpdir}/sysupgrade-${board}/CONTROL" || exit 1
fi"""


def apply(script):
    text = script.read_text()
    anchor = '\n' + board_line + '\n'
    if text.count(anchor) != 1 or 'SBE1V1K_LAYOUT' in text:
        raise ValueError('Review upstream sysupgrade CONTROL generation')
    script.write_text(text.replace(anchor, anchor + layout + '\n'))


def configure_upgrade(script):
    text = script.read_text()
    helper = Path(__file__).with_name('sbe1v1k-upgrade.sh').read_text()
    check = 'platform_check_image() {\n\tcase "$(board_name)" in\n'
    write = '\taskey,sbe1v1k)\n\t\tCI_KERNPART="0:HLOS"\n\t\tCI_ROOTPART="rootfs"\n\t\tCI_DATAPART="rootfs_data"\n'
    write += '\t\temmc_do_upgrade "$1"'
    if (text.count(check) != 1 or text.count(write) != 1
            or 'sbe1v1k_targets' in text):
        raise ValueError('Review upstream SBE1V1K platform upgrade')
    preflight = '''	askey,sbe1v1k)
		sbe1v1k_targets "$1" || {
			echo "Unsupported SBE1V1K partition layout or firmware" >&2
			return 1
		}
		;;
'''
    # Stage 2 runs in a new shell. Never rely on the preflight environment.
    guard = '''	askey,sbe1v1k)
		sbe1v1k_upgrade "$1" || {
			echo "SBE1V1K upgrade failed; check Web U-Boot recovery" >&2
			exit 1
		}
		unset UPGRADE_BACKUP'''
    script.write_text(text.replace(check, helper + '\n' + check + preflight).replace(write, guard))


if __name__ == '__main__':
    configure_upgrade(Path('target/linux/qualcommbe/ipq95xx/base-files/lib/upgrade/platform.sh'))
    apply(Path('scripts/sysupgrade-tar.sh'))
