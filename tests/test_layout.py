import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from scripts.pin_layout import apply, configure_upgrade


class LayoutTests(unittest.TestCase):
    def test_target_only(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            script = root / 'sysupgrade-tar.sh'
            script.write_text('#!/bin/sh\necho "BOARD=${board}" > "${tmpdir}/sysupgrade-${board}/CONTROL"\n')
            apply(script)
            for board in ('askey_sbe1v1k', 'other'):
                out = root / ('sysupgrade-' + board)
                out.mkdir()
                subprocess.run(['sh', script], env={'board': board, 'tmpdir': tmp}, check=True)
                extra = 'SBE1V1K_LAYOUTS=mainline,large\n' if board == 'askey_sbe1v1k' else ''
                self.assertEqual((out / 'CONTROL').read_text(), f'BOARD={board}\n' + extra)
            for source in (script.read_text(), '# new upstream\n'):
                script.write_text(source)
                with self.assertRaises(ValueError):
                    apply(script)
                self.assertEqual(script.read_text(), source)

    def test_upgrade_targets(self):
        upstream = '''platform_check_image() {
	case "$(board_name)" in
	*) return 0;;
	esac
}
platform_do_upgrade() {
	case "$(board_name)" in
	askey,sbe1v1k)
		CI_KERNPART="0:HLOS"
		CI_ROOTPART="rootfs"
		CI_DATAPART="rootfs_data"
		emmc_do_upgrade "$1"
		;;
	esac
}
'''
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            script = root / 'platform.sh'
            script.write_text(upstream)
            configure_upgrade(script)
            with self.assertRaises(ValueError):
                configure_upgrade(script)
            script.write_text(script.read_text().replace('/sys/class/block/', './') + '''
board_name() { echo askey,sbe1v1k; }
emmc_do_upgrade() { echo "$EMMC_KERN_DEV $EMMC_ROOT_DEV $EMMC_DATA_DEV"; }
UPGRADE_BACKUP=config
"$1" "$2"
''')
            def part(index, name, start, size):
                folder = root / f'mmcblk0p{index}'
                folder.mkdir(exist_ok=True)
                (folder / 'uevent').write_text(f'PARTNAME={name}\n')
                (folder / 'start').write_text(f'{start}\n')
                (folder / 'size').write_text(f'{size}\n')

            def check(expected=None, marker='SBE1V1K_LAYOUTS=mainline,large', kernel=16):
                control = root / 'sysupgrade-askey_sbe1v1k/CONTROL'
                control.parent.mkdir(exist_ok=True)
                control.write_text(f'BOARD=askey_sbe1v1k\n{marker}\n')
                (control.parent / 'kernel').write_bytes(bytes(kernel))
                (control.parent / 'root').write_bytes(b'hsqs')
                subprocess.run(['tar', '--sort=name', '-cf', 'image.tar', control.parent.name], cwd=root, check=True)
                for action in ('platform_check_image', 'platform_do_upgrade'):
                    result = subprocess.run(['sh', script, action, 'image.tar'], cwd=root, capture_output=True, text=True)
                    self.assertEqual(result.returncode == 0, bool(expected), result.stderr)
                    targets = expected if expected and action == 'platform_do_upgrade' else ()
                    self.assertEqual(result.stdout.strip(), ' '.join(f'/dev/mmcblk0p{i}' for i in targets))

            part(25, '0:HLOS', 81954, 14336)
            part(26, '0:HLOS_1', 96290, 14336)
            part(27, 'rootfs', 110626, 249856)
            part(29, 'rootfs_data', 610338, 1048576)
            part(40, 'rsvd_2', 5201954, 65536)
            check((25, 27, 29))
            check((25, 27, 29), marker='SBE1V1K_LAYOUT=mainline')
            check((25, 27, 29), marker='')
            for marker in ('SBE1V1K_LAYOUT=large', 'SBE1V1K_LAYOUT=qwrt',
                           'SBE1V1K_LAYOUTS=mainline,large\nSBE1V1K_LAYOUT=mainline'):
                with self.subTest(marker=marker):
                    check(marker=marker)
            with self.subTest(oversize=True):
                check(kernel=7 * 1024 * 1024 + 1)
            part(27, 'chainloader', 110626, 8192)
            check()
            part(28, 'kernel', 118818, 65536)
            part(29, 'rootfs', 184354, 2097152)
            part(30, 'rootfs_data', 2281506, 12988349)
            with self.subTest(stale_tail=True):
                check()
            shutil.rmtree(root / 'mmcblk0p40')
            check((28, 29, 30))
            check(marker='SBE1V1K_LAYOUT=mainline')
            part(28, 'kernel', 118819, 65536)
            check()
