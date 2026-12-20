import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from zipfile import ZipFile

import yaml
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

    def test_staging(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            image = root / 'firmware' / IMAGE
            archive = root / 'installer' / ASSISTANT
            image.parent.mkdir()
            archive.parent.mkdir()
            image.write_bytes(b'firmware')
            with ZipFile(archive, 'w') as z:
                for member in ('install.md', 'SBE1V1K.exe', 'SBE1V1K.dll', 'PresentationFramework.dll', 'coreclr.dll'):
                    z.writestr(member, b'fixture')
            def digest(path):
                return hashlib.sha256(path.read_bytes()).hexdigest()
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
            with ZipFile(archive, 'a') as z:
                z.writestr('boot.img', b'forbidden')
            with self.assertRaises(ValueError):
                stage(root, root / 'bad', digest(image), digest(archive))
