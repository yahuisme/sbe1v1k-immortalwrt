"""Recipe and payload checks; set SBE_SOURCE to a pristine core for full replay."""
import os
from pathlib import Path
import shutil
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
PAYLOAD = ROOT / 'user/sbe1v1k-patches'
UCI = Path('package/system/uci')
MAC = Path('package/kernel/mac80211')
WIFI = MAC / 'patches/ath12k'
ETH = Path('target/linux/qualcommbe/patches-6.18')


class Drivers(unittest.TestCase):
    def test_payload(self):
        from scripts.drivers import PAYLOAD as expected
        self.assertEqual({p.relative_to(PAYLOAD).as_posix() for p in PAYLOAD.rglob('*.patch')}, set(expected))
        patches = sorted((PAYLOAD / 'ath12k').glob('*.patch'))
        self.assertEqual(len(patches), 5)
        for p, token in zip(patches, ['htc->wmi_ep_count = min_t', 'ath12k_fw_stats_init(ar);',
                                      'ahvif->link[link_id]', 'ath12k_wifi7_dp_tx_encap_eapol',
                                      'kfree(wiphy->addresses);']):
            added = [line for line in p.read_text().splitlines() if line.startswith('+')]
            self.assertTrue(any(token in line for line in added), p.name)
        self.assertIn('HAL_DESC_REO_NON_QOS_TID', patches[2].read_text())
        self.assertNotIn('arsta->arvif', patches[2].read_text())
        fan, = (PAYLOAD / 'qualcommbe').glob('0900-*.patch')
        code = fan.read_text()
        self.assertIn('DEVICE_ATTR_RW(cooling_profile)', code)
        self.assertIn('devm_device_add_group(dev, &pwm_fan_profile_group)', code)
        self.assertIn('profile == 1 && state == 1', code)
        self.assertIn('pwm = 54;', code)
        self.assertIn('max(state, profile)', code)
        self.assertIn('kfree(addresses);', patches[4].read_text())

    @unittest.skipUnless(os.getenv('SBE_SOURCE'), 'set SBE_SOURCE to unmodified ImmortalWrt')
    def test_production(self):
        from scripts.drivers import install
        with tempfile.TemporaryDirectory() as tmp:
            tree = Path(tmp)
            for path in [UCI, MAC, ETH, Path('target/linux/generic'), Path('target/linux/qualcommbe/dts')]:
                shutil.copytree(Path(os.environ['SBE_SOURCE']) / path, tree / path)
            k = tree / ETH
            d = tree / WIFI
            first, second = sorted(k.glob('037[12]-*.patch'))
            def native_state():
                return [(p.read_bytes(), p.stat().st_mtime_ns) for p in (first, second)]

            for path in (first, second):
                original = path.read_bytes()
                path.write_bytes(b'different')
                with self.assertRaisesRegex(ValueError, 'EDMA'):
                    install(tree, PAYLOAD)
                self.assertFalse(list(d.glob('95*.patch')))
                path.unlink()
                with self.assertRaisesRegex(ValueError, 'EDMA'):
                    install(tree, PAYLOAD)
                self.assertFalse(path.exists())
                path.write_bytes(original)
            before = native_state()
            bad = d / '101-extra.patch.gz'
            bad.touch()
            with self.assertRaisesRegex(ValueError, 'native mac80211'):
                install(tree, PAYLOAD)
            bad.unlink()
            board = tree / 'target/linux/qualcommbe/dts/ipq9570-sbe1v1k.dts'
            original = board.read_bytes()
            board.write_bytes(original + b'\n')
            with self.assertRaises(ValueError):
                install(tree, PAYLOAD)
            self.assertFalse(list(d.glob('95*.patch')))
            board.write_bytes(original)
            recipe = tree / UCI / 'Makefile'
            original = recipe.read_bytes()
            recipe.write_bytes(original + b'\n')
            with self.assertRaisesRegex(ValueError, 'UCI'):
                install(tree, PAYLOAD)
            self.assertEqual(native_state(), before)
            recipe.write_bytes(original)
            series = tree / UCI / 'patches/series'
            series.parent.mkdir()
            series.touch()
            with self.assertRaisesRegex(ValueError, 'UCI'):
                install(tree, PAYLOAD)
            self.assertEqual(list(series.parent.iterdir()), [series])
            series.unlink()
            series.parent.rmdir()
            mac = tree / MAC / 'Makefile'
            native = mac.read_bytes()
            self.assertIn(b'PKG_RELEASE:=24\n', native)
            mac.write_bytes(native.replace(b'PKG_RELEASE:=24\n', b'PKG_RELEASE:=26\n'))
            with self.assertRaisesRegex(ValueError, 'mac80211 recipe'):
                install(tree, PAYLOAD)
            self.assertFalse(list(d.glob('95*.patch')))
            mac.write_bytes(native)
            for _ in range(2):
                install(tree, PAYLOAD)
                self.assertEqual(mac.read_bytes(), native.replace(b'PKG_RELEASE:=24\n', b'PKG_RELEASE:=25\n'))
            self.assertEqual(native_state(), before)
            for group, target in [('ath12k', d), ('qualcommbe', k), ('uci', series.parent)]:
                for p in (PAYLOAD / group).glob('*.patch'):
                    self.assertEqual(p.read_bytes(), (target / p.name).read_bytes())
            (d / next((PAYLOAD / 'ath12k').iterdir()).name).unlink()
            with self.assertRaises(ValueError):
                install(tree, PAYLOAD)
