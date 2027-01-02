import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
PROFILE = ROOT / 'user/default'
APPS = ('wifi7', 'easymesh', 'sbe1v1k-fancontrol', 'easyproxy', 'ttyd', 'wol')
RECIPES = ('luci-app-wifi7', 'luci-app-sbe1v1k-fancontrol',
           'luci-app-easymesh', 'prplmesh-easymesh', 'luci-app-easyproxy', 'sing-box-tiny')
REQUIRED = {item for a in APPS for item in (f'luci-app-{a}', f'luci-i18n-{a}-zh-cn')} | {
    'ttyd', 'etherwake', 'prplmesh-easymesh', 'sing-box-tiny', 'ip-full', 'kmod-nft-tproxy', 'kmod-tun',
    'kmod-inet-diag', 'hostapd-utils', 'curl', 'kmod-hwmon-pwmfan', 'kmod-ath12k',
    'ipq-wifi-askey_sbe1v1k', 'kmod-qcom-ppe', 'luci-base', 'luci-i18n-base-zh-cn',
    'luci-app-package-manager', 'luci-theme-bootstrap'}


class Integration(unittest.TestCase):
    def test_slow_mirror_policy_only_reaches_kernel_archives(self):
        flow = (ROOT / '.github/workflows/SBE1V1K.yaml').read_text()
        step = flow.split('    - name: Download sources\n', 1)[1].split('    - name:', 1)[0]
        block = step.split('      run: |\n', 1)[1]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'Makefile').write_text('download:\n\t@$(MAKE) -f child.mk download\n')
            (root / 'child.mk').write_text(
                'LINUX_SOURCE := linux-6.18.68.tar.xz\n'
                'download: $(CURDIR)/dl/$(LINUX_SOURCE) $(CURDIR)/dl/linux-firmware-20261124.tar.xz\n'
                '$(CURDIR)/dl/%:\n\t@echo "$$CURL_OPTIONS" > $(@F).opts\n')
            env = dict(os.environ, DK_OPENWRT=tmp, GITHUB_OUTPUT=str(root / 'output'),
                       RESTORED_DL_KEY='', CURL_OPTIONS='--silent')
            stubs = 'docker_exec() { shift; "$@"; }; git() { :; }; export -f git\n'
            result = subprocess.run(['bash', '-e', '-c', stubs + block], cwd=root, env=env,
                                    capture_output=True, text=True, timeout=15)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual((root / 'linux-firmware-20261124.tar.xz.opts').read_text().strip(), '--silent')
            self.assertEqual((root / 'linux-6.18.68.tar.xz.opts').read_text().split(),
                             '--silent --speed-limit 262144 --speed-time 30 --retry-max-time 25'.split())

    def test_active_profile(self):
        profile = (PROFILE / 'config.diff').read_text().splitlines()
        for name in APPS:
            for pkg in ('luci-app-' + name, 'luci-i18n-' + name + '-zh-cn'):
                self.assertEqual(profile.count(f'CONFIG_PACKAGE_{pkg}=y'), 1, pkg)
        self.assertEqual(profile.count('CONFIG_PACKAGE_prplmesh-easymesh=y'), 1)
        self.assertIn('CONFIG_ATH12K_THERMAL=y', profile)
        self.assertIn('CONFIG_PACKAGE_sing-box=n', profile)
        self.assertNotIn('airoha', '\n'.join(profile))
        menu = json.loads((PROFILE / 'files/usr/share/luci/menu.d/luci-app-ttyd.json').read_text())
        self.assertEqual(menu['admin/services/ttyd']['order'], 11)
        self.assertEqual(menu['admin/services/ttyd/ttyd']['action']['path'], 'ttyd/term')
        flow = (ROOT / '.github/workflows/SBE1V1K.yaml').read_text()
        sequence = ['feeds install -a', '/cache-scripts/packages.sh', '/cache-scripts/drivers.py',
                    'make defconfig', '/cache-scripts/image.py --check-config', 'make download']
        positions = [flow.index(key) for key in sequence]
        self.assertEqual(positions, sorted(positions))

    def test_config_and_image(self):
        from scripts.image import check_config, check_packages
        installed = dict.fromkeys(REQUIRED, '1.0-r1')
        check_packages(installed)
        config = {p: f'CONFIG_PACKAGE_{p}=y' for p in REQUIRED | {'luci'}}
        for symbol in ('TARGET_qualcommbe_ipq95xx_DEVICE_askey_sbe1v1k', 'JSON_OVERVIEW_IMAGE_INFO',
                       'USE_APK', 'LUCI_LANG_zh_Hans', 'CCACHE', 'ATH12K_THERMAL'):
            config[symbol] = f'CONFIG_{symbol}=y'
        check_config('\n'.join(config.values()))
        request = 'CONFIG_PACKAGE_example=y\nCONFIG_OTHER=n\n'
        valid = '\n'.join(config.values()) + '\n'
        check_config(valid + 'CONFIG_PACKAGE_example=y', request)
        for change in ('', 'CONFIG_PACKAGE_example=m', 'CONFIG_PACKAGE_example=y\nCONFIG_OTHER=y',
                       'CONFIG_PACKAGE_example=y\n# CONFIG_PACKAGE_example is not set'):
            with self.assertRaisesRegex(ValueError, 'PACKAGE_example|OTHER'):
                check_config(valid + change, request)
        for pkg, line in config.items():
            with self.subTest(pkg=pkg):
                if pkg in installed:
                    with self.assertRaises(ValueError):
                        check_packages({k: v for k, v in installed.items() if k != pkg})
                for bad in ['', line[:-1]+'m', line[:-1]+'n', line+'\n'+line, '# ' + line,
                            line + '\n# ' + line[:-2] + ' is not set']:
                    with self.assertRaises(ValueError):
                        check_config('\n'.join((config | {pkg: bad}).values()))
        with self.assertRaises(ValueError):
            check_config('\n'.join(config.values()) + '\nCONFIG_PACKAGE_sing-box=y')
        with self.assertRaisesRegex(ValueError, 'LLVM'):
            check_config('\n'.join(config.values()) + '\nCONFIG_USE_LLVM_HOST=y')
        with self.assertRaises(ValueError):
            check_packages(installed | {'sing-box': '1'})

    def test_source_import(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            feed = root / 'feed'
            official = root / 'package/feeds/official'
            official.mkdir(parents=True)
            curl = root / 'feeds/packages/net/curl/Makefile'
            curl.parent.mkdir(parents=True)
            original = '''define Package/libcurl-gnutls
  $(call Package/curl/Default)
  SECTION:=libs
  CATEGORY:=Libraries
  DEPENDS:=+libgnutls +libidn2 +zlib
  TITLE+= library (GnuTLS)
  ABI_VERSION:=$(PKG_ABI_VERSION)
  VARIANT:=gnutls
endef
'''
            curl.write_text(original)
            for name in (*RECIPES, 'sing-box', 'ttyd'):
                (official / name).symlink_to(root / 'original' / name)
            for name in (*RECIPES, 'luci-app-airoha-npu'):
                (feed / name).mkdir(parents=True)
                (feed / name / 'Makefile').write_text('PKG_NAME:=' + name + '\n')
            env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL='/dev/null',
                       GIT_ALLOW_PROTOCOL='file', GIT_CONFIG_COUNT='1',
                       GIT_CONFIG_KEY_0='url.' + feed.as_uri() + '.insteadOf',
                       GIT_CONFIG_VALUE_0='https://github.com/yahuisme/packages.git')

            def git(*args):
                return subprocess.check_output(['git', '-c', 'user.name=Test', '-c',
                                                'user.email=test@example.invalid', *args],
                                               cwd=feed, env=env, text=True).strip()

            # Count full feed traversals separately from git's own work.
            scans = root / 'feed-scans'
            env['SCANS'] = str(scans)
            runner = 'find() { if [[ $1 == package/feeds ]]; then echo scan >> "$SCANS"; fi; command find "$@"; }; source "$0"'

            def install(ok):
                scans.write_text('')
                with tempfile.TemporaryDirectory() as custom:
                    if feed.exists():
                        subprocess.run(['git', 'clone', '-q', '--depth=1', '--branch', 'main',
                                        env['GIT_CONFIG_VALUE_0'], custom], env=env, check=True)
                    run = subprocess.run(['bash', '-c', runner, ROOT / 'scripts/packages.sh', root, custom],
                                         env=env, capture_output=True, text=True)
                self.assertEqual(run.returncode == 0, ok, run.stderr)
                self.assertEqual(record.exists(), ok)

            record = root / '.custom-revisions.tsv'
            record.write_text('stale')
            git('init', '-q', '-b', 'main')
            git('add', '.')
            git('commit', '-qm', 'fixture')
            for _ in range(2):
                stale = root / 'tmp/info/.packageinfo'
                stale.parent.mkdir(parents=True, exist_ok=True)
                stale.touch()
                target = stale.with_name('.targetinfo-qualcommbe')
                target.touch()
                nested = root / 'package/feeds/custom/net'
                nested.mkdir(parents=True, exist_ok=True)
                (nested / 'sing-box').symlink_to(root / 'original/sing-box')
                regular = nested / RECIPES[0]
                regular.write_text('local recipe')
                install(True)
                self.assertEqual(scans.read_text().splitlines(), ['scan'])
                self.assertFalse((nested / 'sing-box').is_symlink())
                self.assertEqual(regular.read_text(), 'local recipe')
                self.assertTrue(target.exists())
                gated = ' '.join('+PACKAGE_libcurl-gnutls:' + dep for dep in ('libgnutls', 'libidn2', 'zlib'))
                self.assertEqual(curl.read_text(), original.replace('+libgnutls +libidn2 +zlib', gated))
                self.assertFalse(stale.exists())
                self.assertEqual(record.read_text().strip().split('\t')[-1], git('rev-parse', 'HEAD'))
                self.assertEqual(list(official.iterdir()), [official / 'ttyd'])
                self.assertEqual({p.name for p in (root / 'package').iterdir()}, {'feeds', *RECIPES})
                for name in RECIPES:
                    self.assertEqual((root / 'package' / name / 'Makefile').read_bytes(),
                                     (feed / name / 'Makefile').read_bytes())
            changed = original.replace('+zlib', '+other')
            curl.write_text(changed)
            install(False)
            self.assertEqual(curl.read_text(), changed)
            curl.write_text(original)
            (feed / RECIPES[0] / 'Makefile').write_text('bad')
            (feed / RECIPES[-1] / 'Makefile').unlink()
            git('commit', '-qam', 'incomplete')
            install(False)
            self.assertNotEqual((root / 'package' / RECIPES[0] / 'Makefile').read_text(), 'bad')
            shutil.rmtree(feed)
            install(False)
