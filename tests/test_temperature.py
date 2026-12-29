"""Run the patched LuCI temperature method against a private sysfs tree."""
import json
from pathlib import Path
import subprocess
import tempfile
import unittest


class TemperatureTest(unittest.TestCase):
    def test_wan_phy(self):
        patch = (Path(__file__).resolve().parents[1] / 'scripts/luci-temperature.patch').read_text()
        hunk = patch.split('getTempInfo: {', 1)[1].split('\n \t},', 1)[0]
        method = '\n'.join(line[1:] for line in hunk.splitlines() if not line.startswith('-'))
        self.assertIn("'/sys/class/'", method)
        program = "import { glob, readfile, realpath } from 'fs'; let rpc = {" + method.replace(
            "'/sys/class/'", "'class/'") + '}; print(rpc.call());'
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)

            def sample():
                return json.loads(subprocess.check_output(['ucode', '-e', program], cwd=root))

            def phy(bus, addr, index, raw):
                device = root / 'devices' / bus / 'mdio_bus' / 'test' / ('test:' + addr)
                hw = device / 'hwmon' / ('hwmon' + str(index))
                hw.mkdir(parents=True)
                (hw / 'temp1_input').write_text(raw)
                (hw / 'device').symlink_to(device)
                (root / 'class/hwmon' / hw.name).symlink_to(hw)
                return device

            (root / 'class/hwmon').mkdir(parents=True)
            (root / 'class/net/wan').mkdir(parents=True)
            phy('90000.mdio', '12', 1, '77000')
            phy('other.mdio', '00', 2, '88000')
            wifi = root / 'class/hwmon/hwmon3'
            wifi.mkdir()
            (wifi / 'name').write_text('ath12k_hwmon\n')
            (wifi / 'temp1_input').write_text('48000')
            cpu = root / 'class/thermal/thermal_zone0'
            cpu.mkdir(parents=True)
            (cpu / 'type').write_text('cpu0-thermal')
            (cpu / 'temp').write_text('51000')
            initial = sample()
            self.assertEqual((initial['cpu'], initial['wifi'], initial['wan']), (51000, 48000, None))
            wan = phy('90000.mdio', '00', 7, '36500\n')
            link = root / 'class/net/wan/phydev'
            link.symlink_to(wan)
            self.assertEqual(sample()['wan'], 36500)
            link.unlink()
            self.assertEqual(sample()['wan'], 36500)
            sensor = root / 'class/hwmon/hwmon7/temp1_input'
            for raw, expected in [('error', None), ('150001', None), ('0', 0), ('38200', 38200)]:
                sensor.write_text(raw)
                self.assertEqual(sample()['wan'], expected)
