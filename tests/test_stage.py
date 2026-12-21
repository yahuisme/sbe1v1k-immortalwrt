import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import yaml
from scripts import boot_bundle
from scripts.stage import stage
from scripts.verify_staged import ASSETS, ASSISTANT, IMAGE, verify


class PublishTests(unittest.TestCase):
    def test_workflow(self):
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        jobs = spec['jobs']
        self.assertEqual(set(jobs), {'firmware', 'installer', 'release'})
        self.assertEqual(set(jobs['release']['needs']), {'firmware', 'installer'})
        upload, = (s for s in jobs['firmware']['steps'] if s.get('id') == 'artifact')
        self.assertEqual(upload.get('if'), "${{ !cancelled() && steps.formal.outcome == 'success' }}")
        self.assertEqual(jobs['firmware']['outputs']['artifact'],
                         "${{ steps.artifact.outcome == 'success' && steps.artifact.outputs.artifact-id || '' }}")
        self.assertEqual(jobs['firmware']['outputs']['validated'], '${{ steps.formal.outcome }}')
        self.assertEqual(jobs['release']['if'].strip(),
                         "${{ !cancelled() && github.ref == 'refs/heads/main' && "
                         "needs.installer.result == 'success' && needs.firmware.outputs.validated == 'success' && "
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
            self.assertIn(boot_bundle.FILES['boot/' + file][2], images)
        spec = yaml.safe_load(Path('.github/workflows/SBE1V1K.yaml').read_text())
        runs = [step.get('run', '') for step in spec['jobs']['installer']['steps']]
        prepare = runs.index('python scripts/boot_bundle.py output')
        self.assertIn('dotnet run --project installer/SelfTest', runs[prepare + 1])
        self.assertIn('$env:GITHUB_WORKSPACE/output', runs[prepare + 1])
        self.assertIn('CreateFromDirectory', runs[prepare + 2])

    def test_staging(self):
        payload = {name: name.encode() for name in boot_bundle.FILES}
        pins = {name: ('fixture', len(data), hashlib.sha256(data).hexdigest()) for name, data in payload.items()}
        with tempfile.TemporaryDirectory() as tmp, patch.object(boot_bundle, 'FILES', pins):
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

            package(payload)
            output = root / 'output'
            for a, b in [('1'*64, digest(archive)), (digest(image), '1'*64)]:
                with self.assertRaises(ValueError):
                    stage(root, output, a, b)
            stage(root, output, digest(image), digest(archive))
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
                    stage(root, root / 'bad', digest(image), digest(archive))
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
