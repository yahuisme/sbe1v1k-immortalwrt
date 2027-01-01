import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from scripts.pin_layout import apply, configure_luci, configure_upgrade
from test_image import FIT, ROOTFS, INVALID


class LayoutTests(unittest.TestCase):
    def test_luci_reconnect(self):
        calls = ["ui.awaitReconnect('192.168.1.1', 'immortalwrt.lan');",
                 "ui.awaitReconnect(window.location.host, '192.168.1.1', 'immortalwrt.lan');",
                 'ui.awaitReconnect(window.location.host);',
                 "ui.awaitReconnect(window.location.host, '192.168.1.1', 'immortalwrt.lan');"]
        guard = ('if ((!is_valid || is_too_big || res[2].code != 0) && is_forceable) {'
                 '\n\t\t\t\t\tcntbtn.disabled = true;\n}')
        with tempfile.TemporaryDirectory() as tmp:
            script = Path(tmp) / 'flash.js'
            script.write_text('\n'.join([*calls, guard]))
            configure_luci(script)
            result = script.read_text()
            self.assertEqual(result.splitlines()[:4], [c.replace('192.168.1.1', '192.168.8.1') for c in calls])
            self.assertIn('cntbtn.disabled = !is_valid || is_too_big || res[2].code != 0;', result)
            changed = '\n'.join([*calls[:-1], guard])
            script.write_text(changed)
            with self.assertRaises(ValueError):
                configure_luci(script)
            self.assertEqual(script.read_text(), changed)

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

    def test_factory_tail(self):
        # YYH sbe1v1k_261116, board/qualcomm/sbe1v1k-chainloader-fit/FACTORY_PARTITIONS.md.
        # Evaluate the actual C boundary predicate with both the OEM and rebuilt P43.
        source = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        predicate = re.search(r'static bool recovery_valid_end\([^{}]+\{\s*return ([^;]+);', source)
        self.assertIsNotNone(predicate, 'OEM p43 ends at 15269887, not 15269854; need a source-only bound')
        expr = predicate[1].replace('&&', ' and ').replace('||', ' or ')
        expr = ' '.join(expr.split())
        self.assertRegex(expr, r'^[a-z0-9_ <>=()+-]+$')
        for factory, number, end, expected in [
            (False, 43, 15269854, True), (False, 43, 15269887, False),
            (True, 43, 15269887, True), (True, 43, 15269888, False),
            (True, 42, 15269887, False), (True, 43, 15269865, False),
            (True, 43, 15269854, True), (False, 30, 15269887, False)]:
            with self.subTest(factory=factory, number=number, end=end):
                self.assertEqual(eval(expr, {'__builtins__': {}}, dict(factory=factory, number=number,
                                     end=end, last=15269854)), expected)

    def test_stock_chainloader_boot(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        profile = src.split('static int recovery_boot_env(', 1)[1].split('\n}', 1)[0]
        template = re.search(r'snprintf\(boot_chainloader, sizeof\(boot_chainloader\),\s*"([^"]+)"', profile)[1]
        stub = 'mmc() { echo "mmc $*"; [[ $1 != "$fault" ]]; }\nbootm() { echo "bootm $*"; }\n'
        for start in (5201954, 110626):
            command = template.replace('%llx', f'{start:x}')
            steps = ['mmc dev 0 0', f'mmc read 0x44000000 0x{start:x} 0x2000', 'bootm 0x44000000']
            for fault, count in [('', 3), ('dev', 1), ('read', 2)]:
                with self.subTest(start=start, fault=fault):
                    log = subprocess.check_output(['bash', '-c', stub + command], text=True, env={'fault': fault})
                    self.assertEqual(log.splitlines(), steps[:count])

    def test_stock_chainloader_compatibility(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        profile = src.split('static int recovery_profile_env(', 1)[1].split('\n}', 1)[0]
        check = src.split('static int recovery_boot_env(', 1)[1].split('\n}', 1)[0]
        write = profile.split('if (action == ENV_PREFLIGHT_BOOT || action == ENV_PROBE)', 1)[1]
        legacy = '"mmc dev 0 0; mmc read 0x44000000 0x%llx 0x2000; bootm 0x44000000"'
        self.assertEqual(check.count(legacy), 1)
        self.assertNotIn(legacy, profile)
        self.assertIn('installed && strcmp(installed, boot_chainloader)', check)
        self.assertLess(check.index(legacy), check.index('recovery_verify_env_updates('))
        self.assertIn('layout->uboot_start', check)
        self.assertLess(write.index('blk_dread('), write.index('recovery_boot_env(profile, data, size, ENV_READBACK)'))
        self.assertIn('action == ENV_CHECK_BOOT && installed', check)
        verify = src.split('static int recovery_verify_env_updates(', 1)[1].split('\n}', 1)[0]
        self.assertIn('if (strcmp(value, updates[i].value))', verify)

    def test_previous_boot(self):
        src = Path('uboot/files/net/lwip/httpd_recovery.c').read_text()
        previous = src.split('static bool recovery_previous_boot(', 1)[1].split('\n}', 1)[0]
        for marker, current in [('mainline', 'LARGE'), ('qwrt', 'LARGE'), ('large', 'MAINLINE')]:
            branch = previous.split(f'!strcmp(marker, "{marker}")', 1)[1].split(';', 1)[0]
            self.assertIn(f'RECOVERY_SBE1V1K_LAYOUT_{current}', branch)
            self.assertIn(f'RECOVERY_SBE1V1K_LAYOUT_{marker.upper()}', branch)
            self.assertEqual('LAYOUT_FACTORY' in branch, marker != 'large')
        self.assertIn('recovery_sbe1v1k_layout_desc(previous)', previous)
        self.assertIn('!factory_gap', previous)
        read = src.split('static int recovery_read_loader_at(', 1)[1].split('\n}', 1)[0]
        for guard in ('desc->blksz != 512', 'layout->uboot_start > desc->lba',
                      'desc->lba - layout->uboot_start', 'fit_size > RECOVERY_MAX_UBOOT_SIZE_MMC'):
            self.assertLess(read.index(guard), read.index('blocks, fit)'))
        self.assertNotIn('blk_dwrite', read)

    def test_chainloader_boot(self):
        # Exercise the shipped commands with only U-Boot primitives replaced.
        source = Path('uboot/files/board/qualcomm/sbe1v1k-chainloader/sbe1v1k-chainloader.env')
        env = dict(line.split('=', 1) for line in source.read_text().splitlines() if '=' in line)
        stub = r"""
run() { eval "${!1}"; }
setenv() { export "$1=$2"; }
mmc() { [[ $fault != "$1" ]]; }
part() {
    [[ $fault != "$1$4" ]] || return 1
    case $1 in
        name) setenv "$5" "${labels[$4]}";;
        start|size) [[ $fault != "$1" ]] && setenv "$5" value;;
    esac
}
bootm() { echo "boot $kernpart $rootpart"; }
http_recovery() { echo recovery; }
labels=([25]=0:HLOS [27]=rootfs [28]=rootfs_1 [29]=rootfs_data)
if [[ $layout == large ]]; then labels[27]=chainloader; labels[28]=kernel; labels[29]=rootfs; fi
if [[ $layout == expanded ]]; then labels[25]=stock_hlos; labels[28]=0:HLOS; fi
if [[ $fault == badprefix ]]; then labels[25]=other; fi
if [[ $fault == mixed ]]; then labels[27]=other; fi
run bootcmd
"""
        for layout, target in [('mainline', '25 /dev/mmcblk0p27'), ('expanded', '28 /dev/mmcblk0p27'),
                               ('large', '28 /dev/mmcblk0p29')]:
            for fault in ('', 'dev', 'name25', 'name27', 'name28', 'name29', 'mixed', 'badprefix', 'start', 'size', 'read'):
                with self.subTest(layout=layout, fault=fault):
                    log = subprocess.check_output(['bash', '-c', stub], text=True,
                                                  env=dict(env, layout=layout, fault=fault)).splitlines()
                    self.assertEqual([s for s in log if s.startswith('boot ')], [] if fault else ['boot ' + target])
                    self.assertEqual(log[-1], 'recovery')  # bootm returned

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
            # Exercise the generated platform handler in a disposable filesystem.
            # Reboot and the generic writer must never be reached after failure.
            script.write_text(script.read_text().replace('/sys/class/block/', './')
                              .replace('/dev/mmcblk0p', './p').replace('[ -b ', '[ -f ') + '''
board_name() { echo askey,sbe1v1k; }
tar() {
    case "$3" in */kernel|*/root) echo "$3" >>extracts;; esac
    command tar "$@" || return 1
    if [ "$mode" = source ] && [ "$3" = sysupgrade-askey_sbe1v1k/root ] &&
       [ "$(grep -Fc /root extracts)" = 2 ]; then return 1; fi
}
tee() {
    command tee "$@" || return 1
    if [ "$mode" = tee ] || { [ "$mode" = latetee ] && [ -e probe ]; }; then return 1; fi
    if [ "$mode" = latetee ]; then touch probe; fi
}
emmc_do_upgrade() { echo unexpected generic writer; return 1; }
sha256sum() {
    [ "$mode" != nohash ] || return 127
    command sha256sum "$@"
}
dd() {
    case "$mode:$*" in
        nofull:*iflag=fullblock*|nobytes:*iflag=skip_bytes,count_bytes*) return 1;;
    esac
    case "$1" in of=./p*) ;; *) command dd "$@"; return;; esac
    echo "$*" >>trace
    case "$*" in
        *"of=$fault "*)
            case "$mode" in
                fail) return 1;;
                second|partial|commit)
                    n="$(grep -Fc "of=$fault " trace)"
                    if [ "$mode:$n" = partial:2 ]; then
                        head -c 513 | command dd "$@"
                        return 1
                    fi
                    [ "$mode:$n" != second:2 ] && [ "$mode:$n" != commit:3 ] || return 1;;
                short) head -c 2 >"$fault"; cat >/dev/null; return 0;;
            esac;;
    esac
    command dd "$@"
}
if [ "$1" = check ]; then platform_check_image image.tar; exit $?; fi
platform_do_upgrade image.tar
if [ -n "$UPGRADE_BACKUP" ]; then echo unexpected config copy; fi
echo 'Upgrade completed'
''')
            (root / 'config').write_bytes(b'backup')
            for index in (25, 27, 28, 29, 30):
                (root / f'p{index}').touch()
            # Do not silently exercise host coreutils from inside ash. For a native
            # replay, point SBE_UPGRADE_ROOT at a verified ARM64 SquashFS tree.
            tools = root / 'tools'
            tools.mkdir()
            image = os.environ.get('SBE_UPGRADE_ROOT')
            applets = 'ash cat dd grep head hexdump mktemp rm sha256sum tar tee touch tr wc'.split()
            if image:
                fs = Path(image).resolve()
                stage = (fs / 'lib/upgrade/stage2').read_text().replace('\\\n', ' ')
                copied = stage.split('for binary in', 1)[1].split('\n', 1)[0].split()
                self.assertIn('$RAMFS_COPY_BIN', copied)
                platform = (fs / 'lib/upgrade/platform.sh').read_text()
                self.assertIn(Path('scripts/sbe1v1k-upgrade.sh').read_text(), platform)
                for value in re.findall(r'^RAMFS_COPY_BIN=[\'"]([^\'"]+)', platform, re.M):
                    copied.extend(value.split())
                for name in applets:
                    self.assertTrue(name in copied or '/bin/' + name in copied, name)
                    path = next(fs / folder / name for folder in ('bin', 'usr/bin') if (fs / folder / name).exists())
                    self.assertEqual(path.resolve(), fs / 'bin/busybox')
                    wrapper = tools / name
                    wrapper.write_text('#!/bin/sh\nexec "$FS/lib/ld-musl-aarch64.so.1" '
                                       ' --library-path "$FS/lib:$FS/usr/lib" "$FS/' + str(path.relative_to(fs)) + '" "$@"\n')
                    wrapper.chmod(0o755)
            else:
                busybox = shutil.which('busybox')
                self.assertIsNotNone(busybox, 'BusyBox is required for the stage-2 replay')
                for name in applets:
                    (tools / name).symlink_to(busybox)
            shell = [str(tools / 'ash')]
            tool_env = dict(PATH=str(tools), FS=str(fs) if image else '', TMPDIR=str(root))

            def part(index, name, start, size):
                folder = root / f'mmcblk0p{index}'
                folder.mkdir(exist_ok=True)
                (folder / 'uevent').write_text(f'PARTNAME={name}\n')
                (folder / 'start').write_text(f'{start}\n')
                (folder / 'size').write_text(f'{size}\n')

            def check(expected=None, marker='SBE1V1K_LAYOUTS=mainline,large', kernel=FIT, rootfs=ROOTFS, raw=False):
                control = root / 'sysupgrade-askey_sbe1v1k/CONTROL'
                control.parent.mkdir(exist_ok=True)
                control.write_text('BOARD=askey_sbe1v1k\n' + (marker + '\n' if marker is not None else ''))
                (control.parent / 'kernel').write_bytes(kernel)
                (control.parent / 'root').write_bytes(rootfs)
                subprocess.run(['tar', '--sort=name', '-cf', 'image.tar', control.parent.name], cwd=root, check=True)
                if raw:
                    (root / 'image.tar').write_bytes(kernel + bytes(4096) + rootfs + b'askey,sbe1v1k')

                def invoke(action, fault='', mode='', backup='config'):
                    return subprocess.run([*shell, script, action], cwd=root, capture_output=True, text=True,
                                          env=dict(tool_env, fault=fault, mode=mode, UPGRADE_BACKUP=backup))

                result = invoke('check')
                self.assertEqual(result.returncode, 0 if expected else 74, result.stderr)
                trace = root / 'trace'
                trace.write_text('')
                extracts = root / 'extracts'
                extracts.write_text('')
                result = invoke('write')
                if not expected:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertNotIn('Upgrade completed', result.stdout)
                    self.assertEqual(trace.read_text(), '')
                    return
                k, r, d = (f'./p{i}' for i in expected)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), 'Upgrade completed')
                for name in ('root', 'kernel'):
                    self.assertEqual(extracts.read_text().count('/' + name), 2, name)
                self.assertEqual((root / k).read_bytes()[:len(kernel)], kernel)
                self.assertEqual((root / r).read_bytes()[:len(rootfs)], rootfs)
                self.assertEqual((root / d).read_bytes()[:6], b'backup')
                self.assertEqual(invoke('write', backup='').returncode, 0)
                self.assertEqual((root / d).read_bytes()[:4096], bytes(4096))
                for mode in ('nofull', 'nobytes', 'nohash', 'tee'):
                    with self.subTest(targets=expected, missing=mode):
                        trace.write_text('')
                        self.assertNotEqual(invoke('write', mode=mode).returncode, 0)
                        self.assertEqual(trace.read_text(), '', 'preflight touched a partition')
                if len(kernel) > 1025:
                    for mode in ('partial', 'commit'):
                        trace.write_text('')
                        self.assertNotEqual(invoke('write', k, mode).returncode, 0)
                        written = (root / k).read_bytes()
                        self.assertEqual(written[:512], bytes(512))
                        end = 1025 if mode == 'partial' else len(kernel)
                        self.assertEqual(written[512:end], kernel[512:end])
                for fault, mode in ((k, 'fail'), (k, 'second'), (r, 'fail'), (r, 'short'),
                                    (r, 'source'), (k, 'latetee'), (d, 'fail'), (d, 'short')):
                    with self.subTest(targets=expected, fault=fault, mode=mode):
                        (root / 'probe').unlink(missing_ok=True)
                        trace.write_text('')
                        extracts.write_text('')
                        result = invoke('write', fault, mode, '' if fault == d and mode == 'short' else 'config')
                        self.assertNotEqual(result.returncode, 0)
                        self.assertNotIn('Upgrade completed', result.stdout)
                        self.assertIn('of=' + fault, trace.read_text())
                        if mode == 'second':
                            self.assertEqual(trace.read_text().count('of=' + k + ' '), 2)
                            self.assertIn('of=' + d, trace.read_text())
                        if fault in (r, d):
                            self.assertEqual(trace.read_text().count('of=' + k + ' '), 1)
                            self.assertEqual((root / k).read_bytes()[:4096], bytes(4096))
                        if fault == r:
                            self.assertNotIn('of=' + d, trace.read_text())

            part(25, '0:HLOS', 81954, 14336)
            part(26, '0:HLOS_1', 96290, 14336)
            part(27, 'rootfs', 110626, 249856)
            part(29, 'rootfs_data', 610338, 1048576)
            part(40, 'rsvd_2', 5201954, 65536)
            check()  # Boot selector requires p28 even though the writer skips it.
            part(28, 'other', 360482, 249856)
            check()
            for start, size in ((360483, 249855), (360482, 249855), (360481, 249856), (360482, 249857), (360482, 0), (360482, 16777216)):
                with self.subTest(overlap_or_invalid=(start, size)):
                    part(28, 'rootfs_1', start, size)
                    check()
            part(28, 'rootfs_1', 360482, 249856)
            check((25, 27, 29), kernel=FIT + b'body' * 2000 + b'!')
            part(24, 'rootfs_data', 81953, 1)
            with self.subTest(duplicate='rootfs_data'):
                check()
            part(24, 'other', 81953, 1)
            for i, invalid in enumerate(INVALID):
                with self.subTest(invalid=i):
                    check(kernel=invalid.get('kernel', FIT), rootfs=invalid.get('root', ROOTFS))
            check(raw=True)
            check((25, 27, 29), marker=None)
            check((25, 27, 29), marker='SBE1V1K_LAYOUT=mainline')
            check(marker='')
            for marker in ('SBE1V1K_LAYOUT=large', 'SBE1V1K_LAYOUT=qwrt',
                           'SBE1V1K_LAY\0OUT=mainline', 'SBE1V1K_LAYOUTS=mainline,large\0',
                           'SBE1V1K_LAYOUTS=mainline,large\nSBE1V1K_LAYOUT=mainline'):
                with self.subTest(marker=marker):
                    check(marker=marker)
            with self.subTest(oversize=True):
                check(kernel=FIT + bytes((7 << 20) + 1 - len(FIT)))
            # Expanded boots the only 0:HLOS (p28), not the archived p25.
            part(27, 'rootfs', 110626, 1048576)
            part(28, '0:HLOS', 1159202, 65536)
            part(29, 'rootfs_data', 1224738, 2097152)
            part(31, 'econfig', 3321890, 16384)
            part(42, 'user_data', 5398562, 9850846)
            check()  # duplicate HLOS
            part(25, 'stock_hlos', 81954, 14336)
            for n in (25, 26, 40, 42):
                (root / f'p{n}').write_bytes(b'untouched')
            check(raw=True)
            check((28, 27, 29))
            check((28, 27, 29), marker=None, kernel=FIT + bytes(7 << 20))
            check((28, 27, 29), marker='SBE1V1K_LAYOUT=mainline')
            check(marker='SBE1V1K_LAYOUT=large')
            check(marker='SBE1V1K_LAYOUT=qwrt')
            check(marker=None, kernel=FIT + bytes((32 << 20) + 1 - len(FIT)))
            part(30, 'other', 5098706, 512)
            check()
            shutil.rmtree(root / 'mmcblk0p30')
            part(42, 'user_data', 5398562, 9850845)
            check()
            for n in (25, 26, 40, 42):
                self.assertEqual((root / f'p{n}').read_bytes(), b'untouched')
            part(25, '0:HLOS', 81954, 14336)
            for n in (31, 42):
                shutil.rmtree(root / f'mmcblk0p{n}')
            part(27, 'chainloader', 110626, 8192)
            check()
            part(28, 'kernel', 118818, 65536)
            part(29, 'rootfs', 184354, 2097152)
            disk = root / 'mmcblk0'
            disk.mkdir()
            (disk / 'size').write_text('15269888\n')
            part(30, 'rootfs_data', 2281506, 12988349)
            with self.subTest(stale_tail=True):
                check()
            shutil.rmtree(root / 'mmcblk0p40')
            check((28, 29, 30))
            check((28, 29, 30), marker=None, kernel=FIT + bytes(7 << 20))
            check((28, 29, 30), marker='SBE1V1K_LAYOUT=large')
            check(marker=None, kernel=FIT + bytes(32 << 20))
            for name in ('rootfs', 'kernel', 'rootfs_data'):
                with self.subTest(duplicate=name):
                    part(24, name, 81953, 1)
                    check()
            shutil.rmtree(root / 'mmcblk0p24')
            check(marker='SBE1V1K_LAYOUT=mainline')
            for blocks in (1048575, 1048576, 12988348, 12988350, 16777216 - 2281506):
                with self.subTest(data_blocks=blocks):
                    part(30, 'rootfs_data', 2281506, blocks)
                    check()
            part(30, 'rootfs_data', 2281506, 12988349)
            part(28, 'kernel', 118819, 65536)
            check()
