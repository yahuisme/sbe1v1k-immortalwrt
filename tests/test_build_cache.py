import contextlib
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import yaml
from scripts import bootstrap_cache, cache, cache_helper, cache_recovery, image, toolchain_archive


class BuildCache(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.out = self.root / 'archive'
        job = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())['jobs']['firmware']
        self.steps = {s['name']: s.get('run', '') for s in job['steps']}

    def test_prefixes(self):
        env = dict(os.environ, DK_PROFILE='/bld/user/default')
        result = subprocess.check_output([sys.executable, 'scripts/build_profile.py'], env=env, text=True)
        prefixes = dict(line.split('=', 1) for line in result.splitlines())
        self.assertEqual(prefixes, {'TC_PREFIX': 'tc-v3-immortalwrt-', 'TB_PREFIX': 'tb-v1-immortalwrt-',
                                    'CC_PREFIX': 'cc-v3-immortalwrt.', 'DL_PREFIX': 'dl-v3-immortalwrt.'})
        self.assertEqual(set(prefixes.values()), set(cache_helper.SLOTS))

        self.assertNotIn('images', cache_helper.PROFILE)
        self.assertIn('python3 scripts/build_profile.py >> "$GITHUB_ENV"', self.steps['Load cache namespaces'])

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

    def test_build(self):
        source = self.steps['Prepare source and cache key']
        self.assertIn('--filter=blob:none', source)
        self.assertNotIn('--depth', source)
        compile_step = self.steps['Compile firmware']
        self.assertIn('GO_BUILD_CACHE_DIR=', compile_step)
        self.assertIn('python3 /cache-scripts/go_host.py prepare', source)
        self.assertIn('MAKEFLAGS=-j', source)
        self.assertIn('test_layout', self.steps['Check firmware contracts'])
        self.assertIn('timings', compile_step)

    def test_compiler_cache_roundtrip(self):
        root = self.root / 'compiler'
        (root / 'go-build').mkdir(parents=True)
        (root / 'go-build/object').write_bytes(b'compiled')
        (root / 'stats').write_bytes(b'stats')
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
                self.assertEqual((root / 'stats').read_bytes(), b'stats')

    def test_exact_tiers(self):
        root = self.root / 'tree'
        for tool in ('ccache', 'cmake'):
            for rel in (f'build_dir/host/{tool}-1/.built', f'staging_dir/host/stamp/.{tool}_installed'):
                p = root / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.touch()
        binary = root / 'staging_dir/host/bin/ccache'
        binary.parent.mkdir()
        binary.write_bytes(b'fixture')
        binary.chmod(0o755)
        binary.with_name('alias').symlink_to('ccache')
        for side in ('build_dir', 'staging_dir'):
            (root / side / 'toolchain-test').mkdir()
        bootstrap_cache.pack(root, self.out, 'tb')
        self.assertTrue(bootstrap_cache.restore(root, self.out, 'tb'))
        self.assertEqual(binary.read_bytes(), b'fixture')
        scripts = root / 'scripts'
        scripts.mkdir()
        script = scripts / 'config.rpath'
        script.write_bytes(b'fixture')
        script.chmod(0o755)
        (root / 'build_dir/host/ccache-1/config.rpath').symlink_to(script)
        with self.assertRaisesRegex(ValueError, 'escapes host pair'):
            bootstrap_cache.pack(root, self.out, 'tb')
        (root / 'build_dir/host/ccache-1/config.rpath').unlink()
        (root / 'build_dir/host/toolchain').symlink_to('../toolchain-test')
        with self.assertRaisesRegex(ValueError, 'escapes host pair'):
            bootstrap_cache.pack(root, self.out, 'tb')
        cache.pack(root, self.out, 'toolchain', 'tc')
        self.assertTrue(cache.restore(root, self.out, 'tc'))
        cache.validate_artifacts(root)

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
            mutate.assert_called_once_with(['gh', 'cache', 'delete', '1'], check=True)
