import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from zipfile import BadZipFile, ZipFile

import yaml
from scripts import boot_bundle
from scripts.stage import stage
from scripts.verify_staged import ASSETS, ASSISTANT, IMAGE, verify


class PublishTests(unittest.TestCase):
    def test_workflow(self):
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        jobs = spec['jobs']
        self.assertEqual(set(jobs), {'firmware', 'uboot', 'installer', 'release'})
        self.assertEqual(set(jobs['release']['needs']), {'firmware', 'uboot', 'installer'})
        self.assertEqual(set(jobs['installer']['needs']), {'firmware', 'uboot'})
        for name in ('installer', 'release'):
            self.assertIn("needs.uboot.result == 'success'", jobs[name]['if'])
            self.assertIn("needs.firmware.outputs.validated == 'success'", jobs[name]['if'])
            self.assertIn('!cancelled()', jobs[name]['if'])
        self.assertIn('bash uboot/build.sh', str(jobs['uboot']['steps']))
        install, = (line for step in jobs['uboot']['steps'] for line in step.get('run', '').splitlines()
                    if line.startswith('sudo apt-get install '))
        self.assertIn('libc6-dev-arm64-cross', install.split())
        upload, = (s for s in jobs['firmware']['steps'] if s.get('id') == 'artifact')
        self.assertEqual(upload.get('if'), "${{ !cancelled() && steps.formal.outcome == 'success' }}")
        self.assertEqual(jobs['firmware']['outputs']['artifact'],
                         "${{ steps.artifact.outcome == 'success' && steps.artifact.outputs.artifact-id || '' }}")
        self.assertEqual(jobs['firmware']['outputs']['validated'], '${{ steps.formal.outcome }}')
        self.assertEqual(jobs['release']['if'].strip(),
                         "${{ !cancelled() && github.ref == 'refs/heads/main' && "
                         "needs.uboot.result == 'success' && needs.installer.result == 'success' && "
                         "needs.firmware.outputs.validated == 'success' && "
                         "needs.firmware.outputs.artifact != '' && needs.installer.outputs.artifact != '' }}")
        self.assertFalse(spec['concurrency']['cancel-in-progress'])
        for name in ('firmware', 'installer'):
            self.assertEqual(jobs[name].get('permissions', spec['permissions'])['contents'], 'read')
            self.assertIn('${{ needs.' + name + '.outputs.artifact }}',
                          [s.get('with', {}).get('artifact-ids') for s in jobs['release']['steps']])

    def test_offline_assistant(self):
        assistant = Path('installer/Assistant')
        for file in ('Images.cs', 'Wizard.xaml', 'Wizard.xaml.cs'):
            self.assertNotRegex((assistant / file).read_text(),
                                r'PrepareAsync|HttpClient|https://|下载引导文件|PickImages|Inputs\.Text')
        self.assertIn('Images.Load(AppContext.BaseDirectory)', (assistant / 'Wizard.xaml.cs').read_text())
        images = (assistant / 'Images.cs').read_text()
        for file in (boot_bundle.FIRST, boot_bundle.SECOND):
            self.assertIn(file, images)
        for key in ('FirstSha', 'SecondSha', 'FirstSize', 'SecondSize'):
            self.assertIn('BootPins.' + key, images)
        link = (assistant / 'Link.cs').read_text()
        self.assertIn('172.16.252.252', link)
        self.assertIn('172.16.252.10', link)
        self.assertIn('PrefixLength != 16', link)
        self.assertNotRegex(link, 'HoldAlias|AddIPAddress|runas|WithWebAsync')
        self.assertIn('172.16.252.1', (assistant / 'Recovery.cs').read_text())
        self.assertIn('1, 4, 255, 255, 0, 0,', (assistant / 'Dhcp.cs').read_text())
        self.assertEqual(Path('uboot/boot.cmd').read_text().splitlines(), [
            'setenv serverip 172.16.252.252', 'tftpboot 0x80000000 initramfs.itb && bootm 0x80000000'])
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        runs = [step.get('run', '') for step in spec['jobs']['installer']['steps']]
        prepare = runs.index('python scripts/boot_bundle.py prepare')
        self.assertIn('dotnet publish', runs[prepare + 1])
        self.assertTrue(any('node tests/recovery.test.js' in v for v in runs))
        self.assertIn('python3 /cache-scripts/pin_layout.py', str(spec['jobs']['firmware']['steps']))
        prepare += 1
        self.assertIn('dotnet run --project installer/SelfTest', runs[prepare + 1])
        self.assertIn('$env:GITHUB_WORKSPACE/output', runs[prepare + 1])
        self.assertIn('CreateFromDirectory', runs[prepare + 2])

    def test_stock_recovery_network(self):
        # Stock Reset checks the /16 lease and requests the first image at a fixed IP.
        guide = Path('docs/install.md').read_text()
        self.assertIn('172.16.252.252/16', Path('installer/Assistant/Wizard.xaml').read_text())
        for value in ('172.16.252.252', '255.255.0.0', 'http://172.16.252.1/', 'http://192.168.6.1/'):
            self.assertIn(value, guide)
        additions = [line[1:] for line in Path('uboot/recovery.patch').read_text().splitlines()
                     if line.startswith('+')]
        for key, value in [('STATIC_IPADDR', '172.16.252.1'), ('STATIC_NETMASK', '255.255.0.0'),
                           ('DHCP_CLIENT_IPADDR', '172.16.252.252'), ('DHCP_BROADCAST_IPADDR', '172.16.255.255')]:
            self.assertIn(['#define', 'RECOVERY_' + key, f'"{value}"'], [line.split() for line in additions])

    def test_staging(self):
        payload = {name: b'payload:' + name.encode() for name in boot_bundle.FILES}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            image = root / 'firmware' / IMAGE
            archive = root / 'installer' / ASSISTANT
            image.parent.mkdir()
            archive.parent.mkdir()
            image.write_bytes(b'firmware')

            def package(bundle):
                with ZipFile(archive, 'w') as z:
                    for name in ('install.md', 'SBE1V1K.exe', 'SBE1V1K.dll', 'PresentationFramework.dll', 'coreclr.dll'):
                        z.writestr(name, b'fixture')
                    for name, data in bundle.items():
                        z.writestr(name, data)

            def digest(path):
                return hashlib.sha256(path.read_bytes()).hexdigest()

            output = root / 'output'
            bundle = root / 'bundle'
            for name, data in payload.items():
                (bundle / name).parent.mkdir(exist_ok=True, parents=True)
                (bundle / name).write_bytes(data)
            binding = boot_bundle.binding(bundle)
            pins = root / 'BootPins.g.cs'
            with self.assertRaisesRegex(ValueError, 'Invalid boot'):
                boot_bundle.prepare(bundle, root / 'output', pins, '0' * 64)
            self.assertFalse(pins.exists())
            boot_bundle.prepare(bundle, root / 'prepared', pins, binding)
            for name in (boot_bundle.FIRST, boot_bundle.SECOND):
                self.assertIn(digest(bundle / 'boot' / name), pins.read_text())
            package(payload)
            with self.assertRaisesRegex(ValueError, 'Invalid boot'):
                stage(root, output, digest(image), digest(archive), '0' * 64)
            for a, b in [('1'*64, digest(archive)), (digest(image), '1'*64)]:
                with self.assertRaises(ValueError):
                    stage(root, output, a, b, binding)
            stage(root, output, digest(image), digest(archive), binding)
            proof = output / 'accepted-images.json'
            self.assertEqual({p.name for p in verify(output, proof, digest(proof))}, set(ASSETS))
            self.assertEqual(len(json.loads(proof.read_text())['images']), 3)
            self.assertEqual((output / 'SHA256SUMS').read_text(),
                             f'{digest(image)}  {IMAGE}\n{digest(archive)}  {ASSISTANT}\n')
            (output / IMAGE).write_bytes(b'changed')
            with self.assertRaises(ValueError):
                verify(output, proof, digest(proof))
            def reject(bundle, reason):
                package(bundle)
                with self.assertRaisesRegex(ValueError, reason):
                    stage(root, root / 'bad', digest(image), digest(archive), binding)
                self.assertFalse((root / 'bad').exists())

            # A correct outer hash does not excuse a broken member CRC.
            for sample in (b'fixture', payload['licenses/index.html']):
                package(payload)
                archive.write_bytes(archive.read_bytes().replace(sample, b'!' * len(sample), 1))
                with self.assertRaisesRegex(BadZipFile, 'CRC'):
                    stage(root, root / 'bad', digest(image), digest(archive), binding)
                self.assertFalse((root / 'bad').exists())

            reject({}, 'Missing boot')
            for name, data in payload.items():
                with self.subTest(name=name):
                    reject({k: v for k, v in payload.items() if k != name}, 'Missing boot')
                    reject({**payload, name: b'x' * len(data)}, 'Invalid boot')
            for extra in ('boot.img', 'boot/initramfs.itb', 'backup.bin', 'boot/../x',
                          'boot/' + boot_bundle.FIRST.upper(), 'licenses/extra', 'boot//x'):
                with self.subTest(extra=extra):
                    reject({**payload, extra: b'forbidden'}, 'Unexpected assistant member')
