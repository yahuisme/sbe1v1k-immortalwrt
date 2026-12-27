"""Replay the patched generator with a minimal matching firmware runtime in chroot.

SBE_SOURCE: pristine ImmortalWrt; SBE_WIFI_ROOT: trusted extracted ucode, uci,
their libraries/modules and wifi.utils. SBE_WIFI_TOOLS: matching BusyBox applets,
flock, functions.sh and jshn.sh. No devices, services or host networking.
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
WIFI = Path('package/network/config/wifi-scripts')


@unittest.skipUnless(os.getenv('SBE_SOURCE') and os.getenv('SBE_WIFI_ROOT'),
                     'set SBE_SOURCE and SBE_WIFI_ROOT for native wireless replay')
class WifiDefaults(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        base = Path(tmp.name)
        shutil.copytree(Path(os.environ['SBE_SOURCE']) / WIFI, base / WIFI)
        subprocess.run(['git', 'apply', ROOT / 'scripts/ath12k-recovery.patch'], cwd=base, check=True)
        self.root = base / 'root'
        shutil.copytree(os.environ['SBE_WIFI_ROOT'], self.root, symlinks=True)
        shutil.copy2(base / WIFI / 'files/lib/wifi/mac80211.uc', self.root / 'detect.uc')
        for directory in ['etc/config', 'tmp/.uci', 'var/run/uci', 'sys/class/ieee80211/wl0']:
            (self.root / directory).mkdir(parents=True, exist_ok=True)
        (self.root / 'sys/class/ieee80211/wl0/macaddress').write_text('02:00:00:00:00:01')
        self.wireless = self.root / 'etc/config/wireless'
        self.wireless.write_text('')

    def run_in_root(self, *args, data=None):
        return subprocess.run(['/usr/sbin/chroot', self.root, *args], text=True,
                              input=data, stdout=subprocess.PIPE, check=True).stdout

    def board(self, bands):
        info = dict(bands={b: dict(eht=True, max_width=320) for b in bands},
                    radios=[dict(index=i, bands={b: dict(default_channel=1)})
                            for i, b in enumerate(bands)])
        board = dict(wlan=dict(wl0=dict(path=['pci1', 'pci3', 'pci2'], info=info)))
        (self.root / 'etc/board.json').write_text(json.dumps(board))

    def detect(self, bands):
        self.board(bands)
        batch = self.run_in_root('/usr/bin/ucode', '/detect.uc')
        if batch:
            self.run_in_root('/sbin/uci', 'batch', data=batch + 'commit wireless\n')
        return batch

    def test_shared_phy(self):
        for bands in [('6G', '5G', '2G'), ('2G', '6G', '5G')]:
            self.wireless.write_text('')
            self.assertTrue(self.detect(bands))
            config = json.loads(self.run_in_root('/usr/bin/ucode', '-e',
                'import * as uci from "uci"; print(sprintf("%J", uci.cursor().get_all("wireless")));'))
            self.assertEqual(len(config), 6)
            for i, band in enumerate(bands):
                name = f'radio{i}'
                device = config[name]
                ap, = [v for v in config.values() if v.get('device') == name]
                channel, mode = {'2G': ('1', 'EHT20'), '5G': ('36', 'EHT160'),
                                 '6G': ('37', 'EHT320')}[band]
                for key, value in dict(country='US', band=band.lower(), phy='wl0', radio=str(i),
                                       channel=channel, htmode=mode, txpower='25',
                                       disabled='1' if band == '6G' else '0').items():
                    self.assertEqual(device[key], value, (band, key))
                for key, value in dict(ssid='SBE1V1K-6G' if band == '6G' else 'SBE1V1K',
                                       encryption='sae+ccmp' if band == '6G' else 'psk2+ccmp',
                                       key='12345678', mode='ap', network='lan', disabled='0').items():
                    self.assertEqual(ap[key], value, (band, key))
            self.run_in_root('/sbin/uci', 'batch', data="set wireless.radio0.country='DE'\n"
                             "set wireless.radio0.txpower='17'\ncommit wireless\n")
            before = self.wireless.read_bytes()
            self.assertFalse(self.detect(bands))
            self.assertEqual(self.wireless.read_bytes(), before)

    def test_late_radios(self):
        for bands in [(), ('6G',), ('2G', '5G'), ('6G', '5G', '5G')]:
            self.assertFalse(self.detect(bands))
            self.assertEqual(self.wireless.read_bytes(), b'')
        self.assertTrue(self.detect(('6G', '5G', '2G')))
        self.assertEqual(self.wireless.read_text().count("option country 'US'"), 3)

    def test_preserve(self):
        for path in ['sysupgrade.tgz', 'tmp/sysupgrade.tar']:
            marker = self.root / path
            marker.touch()
            self.assertFalse(self.detect(('6G', '5G', '2G')))
            marker.unlink()
        original = "config wifi-iface 'custom'\n option ssid 'private'\n"
        self.wireless.write_text(original)
        self.assertFalse(self.detect(('6G', '5G', '2G')))
        self.assertEqual(self.wireless.read_text(), original)

    @unittest.skipUnless(os.getenv('SBE_WIFI_TOOLS'), 'set SBE_WIFI_TOOLS for hotplug')
    def test_hotplug(self):
        root = self.root
        files = root.parent / WIFI / 'files'
        shutil.copytree(os.environ['SBE_WIFI_TOOLS'], root, dirs_exist_ok=True, symlinks=True)
        shutil.copy2(files / 'sbin/wifi', root / 'sbin/wifi')
        (root / 'sbin/wifi').chmod(0o755)
        (root / 'lib/wifi').mkdir(exist_ok=True)
        shutil.copy2(root / 'detect.uc', root / 'lib/wifi/mac80211.uc')
        shutil.copy2(files / 'etc/hotplug.d/ieee80211/10-wifi-detect', root / 'hotplug')
        (root / 'usr/share/hostap').mkdir(exist_ok=True)
        # Like wifi-detect.uc, create board metadata with the caller's umask.
        (root / 'usr/share/hostap/wifi-detect.uc').write_text(
            'import * as fs from "fs"; fs.open("/etc/board-probe", "w").close();')
        (root / 'dev').mkdir(exist_ok=True)
        (root / 'dev/null').touch()
        (root / 'var/lock').mkdir(exist_ok=True)
        def script(name, body):
            path = root / ('bin/' + name)
            path.write_text('#!/bin/sh\n' + body)
            path.chmod(0o755)
        script('ubus', 'echo "$*" >> /events')
        script('uci', r'''
case " $* " in
  *" batch "*)
    # Force the boot script's delta directory swap after the first set.
    if [ -e /swap ]; then
        read -r op arg || exit 0
        /sbin/uci "$@" <<EOF || exit 1
$op $arg
EOF
        mv /tmp/.uci /previous && mkdir /tmp/.uci || exit 1
    fi;;
esac
exec /sbin/uci "$@"
''')
        def hotplug():
            (root / 'events').write_text('')
            self.run_in_root('/bin/sh', '-c', 'umask 022; PATH=/bin:/sbin:/usr/bin; ACTION=add; . /hotplug')
            return (root / 'events').read_text().splitlines()
        retry = ['call network.wireless retry']
        self.board(('6G',))
        self.assertEqual(hotplug(), retry)
        self.assertEqual((root / 'etc/board-probe').stat().st_mode & 0o777, 0o644)
        self.assertFalse(self.wireless.read_bytes())
        self.board(('6G', '5G', '2G'))
        events = hotplug()
        self.assertEqual(self.wireless.read_text().count('config wifi-device'), 3)
        with self.subTest('new devices are reloaded before retry'):
            self.assertEqual(events, ['call network reload', *retry])
        before = self.wireless.read_bytes()
        self.assertEqual(hotplug(), retry)
        self.assertEqual(before, self.wireless.read_bytes())
        self.wireless.write_bytes(b'')
        (root / 'swap').touch()
        events = hotplug()
        self.assertTrue((root / 'previous').is_dir())
        self.assertTrue(self.wireless.read_bytes() == before)
        self.assertEqual(events, ['call network reload', *retry])
