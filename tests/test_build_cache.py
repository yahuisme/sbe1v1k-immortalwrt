import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import yaml
from scripts import cache, cache_helper, cache_recovery, image, toolchain_archive


class BuildCache(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.out = self.root / 'archive'
        job = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())['jobs']['firmware']
        self.builder = job['env']['BUILDER_IMAGE']
        self.steps = {s['name']: s.get('run', '') for s in job['steps']}

    def test_parallel_preparation_joins_all_workers_and_only_exports_download(self):
        start = self.steps['Start container build']
        block = self.steps['Check firmware contracts, rolling caches and builder']
        self.assertLess(list(self.steps).index('Start container build'), list(self.steps).index('Restore compiler cache'))
        # Run in separate shells and force the builder to overlap both cache restores.
        stub = """
        docker() {
            [ "$*" = 'build --platform linux/arm64 -t sbe1v1k-builder:local docker' ] || return 99
            read -r < builder
            read -r < contracts
            touch image
            echo build-log
            if [ "$FAIL" = lost ]; then exit 23; fi
            [ "$FAIL" != image ] || return 17
        }
        python3() {
            if [ "$1" = -m ]; then
                [ "$*" = '-m unittest test_image test_layout test_go_host test_apps test_release_inventory' ] || return 99
                echo ready > contracts
                [ "$FAIL" != contracts ] || return 17
                return 0
            fi
            mkdir -p "$4"
            touch "$3"
            if [ "$3" = ccache ]; then read -r < sync; else echo ready > builder; echo ready > sync; fi
            echo "matched-key=$3"
            [ "$FAIL" != "$3" ] || return 17
        }
        """
        for fail in ('', 'ccache', 'dl', 'image', 'contracts', 'lost'):
            with self.subTest(fail=fail), tempfile.TemporaryDirectory() as tmp:
                base = Path(tmp)
                os.mkfifo(base / 'sync')
                os.mkfifo(base / 'builder')
                os.mkfifo(base / 'contracts')
                output = base / 'output'
                env = dict(os.environ, FAIL=fail, GITHUB_OUTPUT=str(output), RUNNER_TEMP=tmp,
                           BUILDER_IMAGE=self.builder)
                subprocess.run(['bash', '-e', '-c', stub + start], cwd=base, env=env,
                               capture_output=True, text=True, timeout=5, check=True)
                result = subprocess.run(['bash', '-e', '-c', stub + block], cwd=base, env=env,
                                        capture_output=True, text=True, timeout=5)
                self.assertEqual(result.returncode, 1 if fail == 'lost' else 17 if fail else 0, result.stderr)
                self.assertIn('build-log', result.stdout)
                self.assertTrue(all((base / kind).exists() for kind in ('ccache', 'dl', 'image')))
                if not fail:
                    self.assertEqual(output.read_text(), 'matched-key=dl\n')

    def test_parallel_cache_preparation(self):
        steps = yaml.safe_load(Path('.github/actions/maintain-caches/action.yml').read_text())['runs']['steps']
        block = next(s['run'] for s in steps if s.get('id') == 'cc_budget')
        self.assertIn('dlcache.py check', block)
        stub = """
        docker_exec() {
            if [ "$4" = ccache ]; then
                read -r < sync
                if [ "$FAIL" != check ]; then read -r < packing; fi
                case "$FAIL" in dl|hit|poisoned) ;; *) read -r < cold ;; esac
                [ "$FAIL" != ccache ] || return 17
            elif [ "$4" = dl ]; then
                echo packing > packing
                [ "$FAIL" != dl ] || return 18
            elif [ "$4" = toolchain ]; then
                if [ "$FAIL" != dl ]; then echo ready > cold; fi
                [ "$FAIL" != toolchain ] || return 19
            fi
            touch "$4"
        }
        sudo() {
            if [ "$1" = chown ]; then test -e ccache; return; fi
            echo ready > sync
            [ "$FAIL" != check ] || return 1
            echo save=true
        }
        python3() { touch admitted; }
        """
        for fail in ('check', '', 'ccache', 'dl', 'toolchain', 'hit', 'poisoned'):
            with self.subTest(fail=fail), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                os.mkfifo(root / 'sync')
                os.mkfifo(root / 'packing')
                os.mkfifo(root / 'cold')
                run = block.replace('${{ env.TC_HIT }}', str(fail == 'hit').lower()).replace(
                    '${{ env.TC_POISONED }}', str(fail == 'poisoned').lower())
                output = root / 'output'
                result = subprocess.run(['bash', '-e', '-c', stub + run], cwd=root,
                                        env=dict(os.environ, FAIL=fail, GITHUB_OUTPUT=str(output)),
                                        capture_output=True, text=True, timeout=5)
                self.assertEqual(result.returncode, {'ccache': 17, 'dl': 18, 'toolchain': 19}.get(fail, 0), result.stderr)
                self.assertEqual((root / 'admitted').exists(), not result.returncode)
                if not result.returncode:
                    self.assertEqual((root / 'toolchain').exists(), fail not in ('hit', 'poisoned'))
                    self.assertEqual((root / 'dl').exists(), fail != 'check')
                    self.assertEqual(output.read_text(), f'dl_save={str(fail != "check").lower()}\n')

    @staticmethod
    def target_gcc(root):
        gcc = root / 'staging_dir/toolchain-test/bin/aarch64-openwrt-linux-musl-gcc'
        gcc.parent.mkdir()
        gcc.write_bytes(b'fixture')
        gcc.chmod(0o755)
        return gcc

    def test_native_rust_wrappers_round_trip(self):
        root = self.root / 'rust-tree'
        for parent in ('build_dir', 'staging_dir'):
            (root / parent / 'host').mkdir(parents=True)
            (root / parent / 'toolchain-test').mkdir()
        (root / 'build_dir/toolchain-test/.built').touch()
        (root / 'build_dir/host/.built').touch()
        self.target_gcc(root)
        tools = root / 'staging_dir/host/bin'
        tools.mkdir()
        (tools / 'ccache').write_bytes(b'fixture')
        (tools / 'ccache').chmod(0o755)
        script = root / 'scripts/rust-cc-wrapper.sh'
        script.parent.mkdir(mode=0o755)
        script.write_text('#!/bin/sh\nexit 0\n')
        script.chmod(0o755)
        target = '../../../scripts/rust-cc-wrapper.sh'
        links = [tools / name for name in ('rust-cc-wrapper', 'rust-cxx-wrapper')]
        for link in links:
            link.symlink_to(target)
        out = self.root / 'rust-cache'
        cache.pack(root, out, 'toolchain', 'matched')
        self.assertTrue(cache.restore(root, out, 'matched'))
        for link in links:
            self.assertEqual(str(link.readlink()), target)
            self.assertEqual(link.resolve(strict=True), script)

        script.chmod(0o777)
        with self.assertRaisesRegex(ValueError, 'prerequisite script'):
            cache.pack(root, out, 'toolchain', 'matched')
        script.chmod(0o755)
        link = links[0]
        link.unlink()
        for name, dest in ((link.name, str(script)), (link.name, '../../../scripts/noop.sh'),
                           ('rust-other-wrapper', target), (link.name, '../../../scripts/./rust-cc-wrapper.sh')):
            with self.subTest(name=name, dest=dest):
                (tools / name).symlink_to(dest)
                with self.assertRaisesRegex(ValueError, 'archive link escapes host pair'):
                    cache.pack(root, out, 'toolchain', 'matched')
                self.assertFalse(list(out.iterdir()))
                (tools / name).unlink()

    def test_prefixes(self):
        env = dict(os.environ, DK_PROFILE='/bld/user/default')
        result = subprocess.check_output([sys.executable, 'scripts/build_profile.py'], env=env, text=True)
        prefixes = dict(line.split('=', 1) for line in result.splitlines())
        self.assertEqual(prefixes, {'TC_PREFIX': 'tc-v3-immortalwrt-',
                                    'CC_PREFIX': 'cc-v3-immortalwrt.', 'DL_PREFIX': 'dl-v3-immortalwrt.'})
        self.assertEqual(set(prefixes.values()), set(cache_helper.SLOTS))

        self.assertNotIn('images', cache_helper.PROFILE)
        self.assertIn('python3 scripts/build_profile.py >> "$GITHUB_ENV"', self.steps['Load cache namespaces'])

    def test_compressed_limits(self):
        self.assertEqual(cache.LIMITS, {'toolchain': 2_000_000_000, 'ccache': 3_000_000_000,
                                        'dl': 4_000_000_000})
        prefixes = cache_helper.PROFILE['cache_prefix']
        self.assertEqual(cache_helper.SLOTS, {prefixes['tc']: cache.LIMITS['toolchain'],
                                              prefixes['cc']: cache.LIMITS['ccache'],
                                              prefixes['dl']: cache.LIMITS['dl']})

    def test_parallel_download_hashes_preserve_snapshot(self):
        from threading import Barrier
        from scripts import dlcache

        for name in ('b', 'a'):
            (self.root / name).write_text(name)
        pair = Barrier(2, timeout=5)
        digest = dlcache.hashlib.file_digest

        def concurrent(stream, algorithm):
            pair.wait()
            return digest(stream, algorithm)

        with patch.object(dlcache.hashlib, 'file_digest', concurrent):
            snapshot = dlcache.fingerprint(self.root)
        self.assertEqual(snapshot, dlcache.fingerprint(self.root))
        with patch.object(dlcache.hashlib, 'file_digest', side_effect=OSError('read failed')):
            with self.assertRaisesRegex(OSError, 'read failed'):
                dlcache.fingerprint(self.root)

    def test_cold_download_seed_and_oversize_warning(self):
        root = self.root / 'dlcache'
        root.mkdir()
        (root / 'stale').touch()
        self.out.mkdir()
        (self.out / 'dl.tar.gz').touch()
        result = subprocess.check_output([sys.executable, 'scripts/cache_recovery.py', 'restore',
                                          'dl', root, self.out, 'unused', '--outcome', 'skipped'], text=True)
        self.assertEqual(result.splitlines(), ['hit=false', 'matched-key=', 'poisoned=false'])
        self.assertFalse(list(root.iterdir()))
        self.assertFalse(list(self.out.iterdir()))
        state = self.root / 'before.json'

        def snapshot(mode):
            return subprocess.check_output([sys.executable, 'scripts/dlcache.py', mode, root, state,
                                            '--restored', ''], text=True).strip()

        from scripts import dlcache
        self.assertEqual(dlcache.prepare(root, state, 'old'), '')
        self.assertEqual(snapshot('prepare'), 'matched-key=')
        self.assertEqual(snapshot('check'), 'save=false')
        (root / 'fresh').write_bytes(b'fixture')
        self.assertEqual(snapshot('check'), 'save=true')
        cache.pack(root, self.out, 'dl', '')
        archive = self.out / 'dl.tar.zst'
        self.assertGreater(archive.stat().st_size, 1)
        log = io.StringIO()
        with patch.dict(cache.LIMITS, dl=1), contextlib.redirect_stderr(log):
            cache.pack(root, self.out, 'dl', '')
        self.assertFalse(list(self.out.iterdir()))
        self.assertEqual((root / 'fresh').read_bytes(), b'fixture')
        self.assertRegex(log.getvalue(), r'::warning::.*bytes=\d+.*cap=1.*cold_downloads')

    def test_final_config_must_match_cache_input(self):
        source = self.steps['Prepare source and cache key']
        self.assertLess(source.index('cp .config /build-record/final.config'), source.index('cache.py key'))
        self.assertNotIn('diffconfig.sh', source)
        block = self.steps['Validate formal firmware'].replace('/build-record/final.config', 'build-record/final.config')
        record = self.root / 'build-record'
        record.mkdir()
        (record / 'final.config').write_text('CONFIG_TEST=y\n')
        blob = record / 'firmware.bin'
        blob.write_bytes(b'fixture')
        (record / 'SHA256SUMS').write_bytes(subprocess.check_output(['sha256sum', blob.name], cwd=record))
        for config in ('CONFIG_TEST=y\n', 'CONFIG_TEST=m\n', ''):
            with self.subTest(config=config):
                (self.root / '.config').write_text(config)
                output = self.root / 'output'
                output.unlink(missing_ok=True)
                result = subprocess.run(['bash', '-ec', 'docker_exec() { shift; if [ "$1" != bash ]; then "$@"; fi; }\n' + block],
                                        cwd=self.root, env=dict(os.environ, DK_OPENWRT=str(self.root),
                                        GITHUB_OUTPUT=str(output)), capture_output=True, text=True)
                self.assertEqual(result.returncode == 0, config == 'CONFIG_TEST=y\n', result.stderr)
                self.assertEqual(output.exists(), result.returncode == 0)

    def test_release_name(self):
        artifact = dict(type='sysupgrade', filesystem='squashfs', name='immortalwrt-wrong.bin')
        profile = dict(supported_devices=[image.BOARD], images=[artifact])
        info = dict(target=image.TARGET, profiles={image.PROFILE: profile})
        with patch.dict(sys.modules, external_packages=object()), \
                patch.object(Path, 'read_text', return_value=json.dumps(info)), \
                self.assertRaisesRegex(ValueError, 'Unexpected artifact name'):
            image.collect(self.out)

    def test_member_graph(self):
        path = self.root / 'toolchain.tar.gz'
        for case in ('valid', 'config.rpath', 'cycle', 'bad crc', 'truncated'):
            with self.subTest(case=case):
                script = self.root / 'scripts/config.rpath'
                script.parent.mkdir(exist_ok=True)
                script.write_text('fixture')
                script.chmod(0o755)
                with tarfile.open(path, 'w:gz') as tar:
                    for side in ('build_dir', 'staging_dir'):
                        for folder in ('host', 'toolchain-test'):
                            item = tarfile.TarInfo(f'{side}/{folder}')
                            item.type = tarfile.DIRTYPE
                            tar.addfile(item)
                    if case == 'config.rpath':
                        link = tarfile.TarInfo('build_dir/host/pkg/config.rpath')
                        link.type, link.linkname = tarfile.SYMTYPE, str(script)
                        tar.addfile(link)
                    if case == 'cycle':
                        for src, dst in [('a', 'b'), ('b', 'a')]:
                            link = tarfile.TarInfo('build_dir/host/' + src)
                            link.type, link.linkname = tarfile.SYMTYPE, dst
                            tar.addfile(link)
                if case in ('bad crc', 'truncated'):
                    data = bytearray(path.read_bytes())
                    if case == 'bad crc':
                        data[-8] ^= 1
                    else:
                        data.pop()
                    path.write_bytes(data)
                    with self.assertRaises((EOFError, OSError)):
                        toolchain_archive.validate_archive(path, self.root)
                elif case == 'cycle':
                    with self.assertRaisesRegex(ValueError, 'archive link cycle'):
                        toolchain_archive.validate_archive(path, self.root)
                else:
                    toolchain_archive.validate_archive(path, self.root)

    def test_feed_checkouts_match_configured_sources(self):
        source = self.steps['Prepare source and cache key']
        block = source[source.index('for feed in packages'):source.index('./scripts/feeds list')]
        feeds = self.root / 'feeds'
        feeds.mkdir()
        for name in ('packages', 'luci', 'routing', 'telephony'):
            (feeds / (name + '.index')).write_text('indexed')
        (self.root / 'feeds.conf').write_text('src-git-full luci https://example.org/luci.git;main')
        repo = feeds / 'luci'
        repo.mkdir()

        def check():
            return subprocess.run(['bash', '-e', '-c', block], cwd=self.root, capture_output=True, text=True)

        self.assertNotEqual(check().returncode, 0)

        def git(*args):
            subprocess.run(['git', *args], cwd=repo, check=True, capture_output=True)

        git('init', '-q')
        git('remote', 'add', 'origin', 'https://example.org/other.git')
        git('-c', 'user.name=Test', '-c', 'user.email=test@example.org', 'commit', '--allow-empty', '-m', 'fixture')
        self.assertNotEqual(check().returncode, 0)
        git('remote', 'set-url', 'origin', 'https://example.org/luci.git')
        result = check()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertRegex(result.stdout, r'Feed luci: [0-9a-f]{40}')

    def test_parallel_sources(self):
        source = self.steps['Prepare source and cache key']
        start = source.index('custom=$(mktemp -d)')
        block = source[start:source.index('for feed in packages')]
        for fail in ('', 'feeds', 'clone'):
            with self.subTest(fail=fail), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                (root / 'scripts').mkdir()
                os.mkfifo(root / 'ready')
                feeds = root / 'scripts/feeds'
                feeds.write_text('#!/bin/sh\nread -r value < ready\ntouch updated\ntest "$FAIL" != feeds\n')
                feeds.chmod(0o755)
                stub = 'git() { echo ready > ready; touch fetched; test "$FAIL" != clone; }\n'
                result = subprocess.run(['bash', '-e', '-c', stub + block + 'touch joined'], cwd=root,
                                        env=dict(os.environ, TMPDIR=tmp, FAIL=fail), timeout=5, capture_output=True)
                self.assertEqual(result.returncode == 0, not fail, result.stderr)
                self.assertTrue((root / 'updated').exists() and (root / 'fetched').exists())
                self.assertEqual((root / 'joined').exists(), not fail)
                self.assertFalse(list(root.glob('tmp.*')))

    def test_build(self):
        source = self.steps['Prepare source and cache key']
        self.assertIn('--filter=blob:none', source)
        core, = (line for line in source.splitlines() if 'git clone' in line and '$REPO_URL' in line)
        self.assertNotIn('--depth', core)
        compile_step = self.steps['Compile firmware']
        self.assertIn('GO_BUILD_CACHE_DIR=', compile_step)
        self.assertIn('python3 /cache-scripts/go_host.py prepare', source)
        self.assertNotIn('MAKEFLAGS=-j', source)
        self.assertLess(source.index('feeds update -a'), source.index('test -s "feeds/$feed.index"'))
        self.assertLess(source.index('test -s "feeds/$feed.index"'), source.index('feeds install -a'))
        self.assertIn('timings', compile_step)

    def test_go_cache_requires_exact_toolchain(self):
        block = self.steps['Compile firmware'].split('go_cache=/compiler/go-build', 1)[1].split('du -sh', 1)[0]
        root = self.root / 'go-build'
        root.mkdir()
        for marker in (b'tc\n', b'old\ntc\n', b'tc\0\n'):
            (root / 'toolchain').write_bytes(marker)
            (root / 'object').touch()
            subprocess.run(['bash', '-e', '-c', block], check=True,
                           env=dict(os.environ, TC_KEY='tc', go_cache=str(root)))
            self.assertEqual((root / 'object').exists(), marker == b'tc\n')
            self.assertEqual((root / 'toolchain').read_bytes(), b'tc\n')

    def test_compiler_cache_roundtrip(self):
        root = self.root / 'compiler'
        (root / 'go-build').mkdir(parents=True)
        (root / 'go-build/object').write_bytes(b'compiled')
        (root / 'ccache').mkdir()
        (root / 'ccache/stats').write_bytes(b'stats')
        for broken in (False, True):
            cache.pack(root, self.out, 'ccache', '')
            file = self.out / 'ccache.tar.zst'
            if broken:
                file.write_bytes(file.read_bytes()[:-1])
            result = io.StringIO()
            with contextlib.redirect_stdout(result):
                cache_recovery.restore('ccache', root, self.out, '', 'cc-test', 'success')
            self.assertIn('hit=' + str(not broken).lower(), result.getvalue())
            if broken:
                self.assertEqual(list(root.iterdir()), [])
            else:
                self.assertEqual((root / 'go-build/object').read_bytes(), b'compiled')
                self.assertEqual((root / 'ccache/stats').read_bytes(), b'stats')

    def test_mixed_compiler_cache_is_cold(self):
        root = self.root / 'compiler'
        for layout in ('ccache', 'go-build'):
            with self.subTest(layout=layout):
                (root / layout).mkdir(parents=True)
                (root / 'stats').touch()
                cache.pack(root, self.out, 'ccache', '')
                with contextlib.redirect_stdout(io.StringIO()) as result:
                    cache_recovery.restore('ccache', root, self.out, '', 'cc-test', 'success')
                self.assertIn('hit=false', result.getvalue())
                self.assertFalse(list(root.iterdir()))

    def test_compiler_cache_paths_checked_before_hit(self):
        root = self.root / 'compiler'
        for layout in ('.', 'ccache'):
            with self.subTest(layout=layout):
                bucket = root / layout / 'a'
                bucket.mkdir(parents=True)
                (bucket / 'object').write_bytes(b'warm')
                if layout == 'ccache':
                    for name in ('go-build/toolchain', 'go-host/key'):
                        marker = root / name
                        marker.parent.mkdir()
                        marker.write_text('fixture')
                cache.pack(root, self.out, 'ccache', '')
                with contextlib.redirect_stdout(io.StringIO()) as result:
                    cache_recovery.restore('ccache', root, self.out, '', 'cc-test', 'success')
                self.assertIn('hit=true', result.getvalue())
                self.assertEqual((root / 'ccache/a/object').read_bytes(), b'warm')
                cache.clear(root)

        for name, kind in [('a', 'file'), ('ccache/tmp', 'link'), ('go-host', 'link'),
                           ('go-build/toolchain', 'fifo'), ('go-build/toolchain', 'link'),
                           ('go-host/key', 'fifo'), ('go-host/key', 'link'),
                           ('ccache/ccache.conf', 'fifo'), ('ccache/ccache.conf', 'link'),
                           ('ccache/0/stats', 'fifo'), ('go-build/trim.txt', 'fifo'),
                           ('ccache/a/f/stats', 'fifo'), ('ccache/a/f', 'link')]:
            with self.subTest(name=name, kind=kind):
                cache.clear(root)
                if name.startswith('go-'):
                    (root / 'ccache').mkdir(parents=True)
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                if kind == 'fifo':
                    os.mkfifo(path)
                elif kind == 'link':
                    path.symlink_to('missing')
                else:
                    path.touch()
                cache.pack(root, self.out, 'ccache', '')
                with contextlib.redirect_stdout(io.StringIO()) as result, contextlib.redirect_stderr(io.StringIO()) as log:
                    cache_recovery.restore('ccache', root, self.out, '', 'cc-test', 'success')
                self.assertEqual(result.getvalue().splitlines(), ['hit=false', 'matched-key=', 'poisoned=false'])
                self.assertIn(name, log.getvalue())
                self.assertFalse(list(root.iterdir()))
                self.assertFalse(list(self.out.iterdir()))

    def test_bad_compiler_directory_falls_back_to_cold_build(self):
        root = self.root / 'compiler'
        (root / 'ccache').mkdir(parents=True)
        (root / 'go-build').write_bytes(b'not a directory')
        cache.pack(root, self.out, 'ccache', '')
        with contextlib.redirect_stdout(io.StringIO()) as result:
            cache_recovery.restore('ccache', root, self.out, '', 'cc-test', 'success')
        self.assertIn('hit=false', result.getvalue())
        self.assertEqual(list(root.iterdir()), [])

    def test_kconfig_ignore_batch(self):
        subprocess.run(['git', 'init', '-q'], cwd=self.root, check=True)
        (self.root / '.config').write_text('CONFIG_TARGET=y\n')
        directory = self.root / 'scripts/config'
        directory.mkdir(parents=True)
        source = directory / 'source\nname.c'
        source.write_text('one')
        with patch.object(cache, 'INPUTS', ('scripts', '.config')):
            cache.key(self.root, 'builder')  # no ignored paths (Git status 1)
            (directory / '.gitignore').write_text('/conf\n')
            binary = directory / 'conf'
            binary.write_text('generated')
            with patch.object(subprocess, 'run', wraps=subprocess.run) as git:
                expected = cache.key(self.root, 'builder')
                self.assertEqual(git.call_count, 1)
            binary.write_text('changed')
            self.assertEqual(cache.key(self.root, 'builder'), expected)
            source.write_text('two')
            self.assertNotEqual(cache.key(self.root, 'builder'), expected)
            (self.root / '.git').rename(self.root / 'not-a-repo')
            with self.assertRaises(subprocess.CalledProcessError):
                cache.key(self.root, 'builder')

    def test_toolchain_input_lock(self):
        config = self.root / '.config'
        config.write_bytes(b'CONFIG_TARGET=y\n')
        with patch.object(cache, 'INPUTS', ('tools', '.config')):
            tools = self.root / 'tools'
            tools.mkdir()
            item = tools / 'input'
            item.write_bytes(b'original')
            key = cache.key(self.root, 'builder')
            with patch('os.scandir', side_effect=OSError('scan failed')):
                with self.assertRaisesRegex(OSError, 'scan failed'):
                    cache.key(self.root, 'builder')
            config.write_bytes(b'CONFIG_TARGET=y\n# CONFIG_PACKAGE_demo is not set\n')
            self.assertEqual(key, cache.key(self.root, 'builder'))
            item.chmod(item.stat().st_mode ^ 0o100)
            changed = cache.key(self.root, 'builder')
            self.assertNotEqual(key, changed)
            item.write_bytes(b'modified')
            self.assertNotEqual(changed, cache.key(self.root, 'builder'))
            os.mkfifo(tools / 'pipe')
            with self.assertRaisesRegex(ValueError, 'special input'):
                cache.key(self.root, 'builder')

    def test_toolchain_rejection_identifies_exact_key_only(self):
        for outcome in ('success', 'failure'):
            self.out.mkdir(exist_ok=True)
            (self.out / 'toolchain.tar.zst').write_bytes(b'broken')
            (self.out / 'key').write_text('tc-broken\n')
            log = io.StringIO()
            with contextlib.redirect_stderr(log), contextlib.redirect_stdout(io.StringIO()):
                cache_recovery.restore('toolchain', self.root / 'tree', self.out, 'tc-broken', 'tc-broken', outcome)
            self.assertEqual('tc-broken' in log.getvalue(), outcome == 'success')
            self.assertEqual('remove' in log.getvalue(), outcome == 'success')

    def test_toolchain_clean_once_and_discard_partial_restore(self):
        root = self.root / 'tree'
        root.mkdir()
        marker = root / 'Makefile'
        marker.write_text('protected')
        for outcome, clears in [('skipped', 1), ('success', 2)]:
            with self.subTest(outcome=outcome):
                (root / 'build_dir').symlink_to(self.root)
                (root / 'staging_dir').mkdir()
                self.out.mkdir(exist_ok=True)
                (self.out / 'toolchain.tar.zst').touch()
                (self.out / 'key').write_text('tc\n')

                def partial(archive, tree):
                    self.assertFalse((tree / 'build_dir').exists())
                    self.assertFalse((tree / 'staging_dir').exists())
                    (tree / 'build_dir').mkdir()
                    (tree / 'build_dir/partial').touch()
                    raise subprocess.CalledProcessError(2, 'tar')

                output = io.StringIO()
                with patch.object(cache_recovery, 'clear_restored', wraps=cache_recovery.clear_restored) as clear, \
                        patch.object(toolchain_archive, 'extract', side_effect=partial) as extract, \
                        contextlib.redirect_stdout(output):
                    cache_recovery.restore('toolchain', root, self.out, 'tc', 'tc', outcome)
                self.assertEqual(extract.call_count, int(outcome == 'success'))
                self.assertEqual(clear.call_count, clears)
                self.assertEqual(list(root.iterdir()), [marker])
                self.assertEqual(marker.read_text(), 'protected')
                self.assertEqual(output.getvalue().splitlines(), ['hit=false', 'matched-key=', 'poisoned=true'])
                self.assertFalse(list(self.out.iterdir()))

    def test_toolchain_marker(self):
        archive = self.out / 'toolchain.tar.zst'
        self.out.mkdir()
        marker = self.out / 'key'
        with patch.object(toolchain_archive, 'extract') as extract:
            for data in (b'tc', b'tc\r\n', b'tc\n\n', b' tc\n', b'tc \n', b'tc\0\n', b'other\n'):
                marker.write_bytes(data)
                with self.subTest(data=data), self.assertRaisesRegex(ValueError, 'toolchain key mismatch'):
                    cache.extract_toolchain(self.root, archive, 'tc')
            extract.assert_not_called()

    def test_toolchain_requires_native_compilers(self):
        root = self.root / 'tree'
        for side in ('build_dir', 'staging_dir'):
            for name in ('host', 'toolchain-test'):
                (root / side / name).mkdir(parents=True)
                (root / side / name / 'fixture').touch()
        host = root / 'staging_dir/host/bin/ccache'
        host.parent.mkdir()
        host.write_bytes(b'fixture')
        host.chmod(0o755)
        with self.assertRaisesRegex(ValueError, 'target gcc'):
            cache.validate_artifacts(root)
        gcc = self.target_gcc(root)
        cache.validate_artifacts(root)
        gcc.chmod(0o644)
        with self.assertRaisesRegex(cache.PackRejected, 'target gcc'):
            cache.pack(root, self.out, 'toolchain', 'tc')
        self.assertFalse(list(self.out.iterdir()))

    def test_toolchain_health_at_pack_and_restore(self):
        roots = ('build_dir/host', 'build_dir/toolchain-test', 'staging_dir/host', 'staging_dir/toolchain-test')
        for bad in (None, *roots, 'missing', 'nonexecutable'):
            with self.subTest(bad=bad):
                root = self.root / (bad or 'control')
                for name in roots:
                    (root / name).mkdir(parents=True, exist_ok=True)
                    (root / name / 'fixture').touch()
                host = root / 'staging_dir/host/bin/ccache'
                host.parent.mkdir(exist_ok=True)
                host.write_bytes(b'fixture')
                host.chmod(0o755)
                gcc = self.target_gcc(root)
                if bad in roots:
                    shutil.rmtree(root / bad)
                    (root / bad).mkdir()
                elif bad == 'missing':
                    gcc.unlink()
                elif bad == 'nonexecutable':
                    gcc.chmod(0o644)
                reason = 'empty toolchain artifact' if bad in roots else 'target gcc'
                packed = subprocess.run([sys.executable, 'scripts/cache.py', 'toolchain', root, self.out, 'tc'],
                                        capture_output=True, text=True)
                with self.subTest(action='pack'):
                    self.assertEqual(packed.returncode, 42 if bad else 0, packed.stderr)
                    if bad:
                        self.assertIn(reason, packed.stderr)
                        self.assertFalse(list(self.out.iterdir()))
                if bad:
                    # Simulate an existing entry from before the pack guard.
                    (self.out / 'toolchain.tar.zst').unlink(missing_ok=True)
                    with tarfile.open(self.out / 'toolchain.tar.gz', 'w:gz') as tf:
                        for name in roots:
                            tf.add(root / name, arcname=name)
                    (self.out / 'key').write_text('tc\n')
                result = subprocess.run([sys.executable, 'scripts/cache_recovery.py', 'restore', 'toolchain',
                                         root, self.out, 'tc', '--restored', 'tc', '--outcome', 'success'],
                                        capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                if bad:
                    self.assertEqual(result.stdout, 'hit=false\nmatched-key=\npoisoned=true\n', result.stderr)
                    self.assertIn(reason, result.stderr)
                    self.assertNotIn('exact toolchain restored', result.stderr)
                    self.assertFalse(list(root.iterdir()))
                else:
                    self.assertEqual(result.stdout, 'hit=true\nmatched-key=tc\npoisoned=false\n', result.stderr)
                    self.assertEqual(gcc.read_bytes(), b'fixture')
                self.assertFalse(list(self.out.iterdir()))

    def test_exact_toolchain(self):
        root = self.root / 'tree'
        (root / 'build_dir/host').mkdir(parents=True)
        binary = root / 'staging_dir/host/bin/ccache'
        binary.parent.mkdir(parents=True)
        binary.write_bytes(b'fixture')
        binary.chmod(0o755)
        stamp = 1_700_000_000_123_456_789
        os.utime(binary, ns=(stamp, stamp))
        binary.with_name('alias').symlink_to('ccache')
        for side in ('build_dir', 'staging_dir'):
            (root / side / 'toolchain-test').mkdir()
        (root / 'build_dir/toolchain-test/.built').touch()
        self.target_gcc(root)
        (root / 'build_dir/host/toolchain').symlink_to('../toolchain-test')
        for restored, expected in [('tc', True), ('other', False)]:
            cache.pack(root, self.out, 'toolchain', 'tc')
            with toolchain_archive.headers(self.out / 'toolchain.tar.zst') as tf:
                for entry in tf:
                    self.assertTrue({'atime', 'ctime'}.isdisjoint(entry.pax_headers))
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                cache_recovery.restore('toolchain', root, self.out, 'tc', restored, 'success')
            self.assertIn('hit=' + str(expected).lower(), output.getvalue())
            self.assertEqual(binary.exists(), expected)
            if expected:
                self.assertEqual(binary.read_bytes(), b'fixture')
                self.assertEqual(binary.stat().st_mtime_ns, stamp)
            else:
                self.assertIn('poisoned=true', output.getvalue())

    def test_retention(self):
        prefix = cache_helper.PROFILE['cache_prefix']['cc']
        key = prefix + 'new'
        old = dict(id=1, key=prefix + 'old', size_in_bytes=200, ref='refs/heads/main')
        new = dict(old, id=2, key=key)
        with patch.dict(os.environ, GITHUB_REF=old['ref'], GITHUB_OUTPUT=str(self.root / 'outputs')), \
                patch.object(cache_helper, 'inv', return_value=[old]), \
                patch.object(cache_helper.time, 'sleep'), patch.object(subprocess, 'run') as mutate:
            payload = self.root / 'payload'
            payload.write_bytes(b'archive')
            with patch.object(cache_helper, 'BUDGET', 201):
                self.assertFalse(cache_helper.admit(prefix, payload, key))
            self.assertTrue(cache_helper.admit(prefix, payload, key))
            self.assertFalse(cache_helper.cleanup(prefix, key, '[1]'))
            mutate.assert_not_called()
            with patch.object(cache_helper, 'inv', side_effect=[[old, new], [new]]):
                self.assertTrue(cache_helper.cleanup(prefix, key, '[1]'))
            mutate.assert_called_once_with(['gh', 'cache', 'delete', '1'], check=True, timeout=30)
