import subprocess
import tempfile
import unittest
from pathlib import Path
from scripts.pin_layout import apply


class LayoutTests(unittest.TestCase):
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
                extra = 'SBE1V1K_LAYOUT=mainline\n' if board == 'askey_sbe1v1k' else ''
                self.assertEqual((out / 'CONTROL').read_text(), f'BOARD={board}\n' + extra)
            for source in (script.read_text(), '# new upstream\n'):
                script.write_text(source)
                with self.assertRaises(ValueError):
                    apply(script)
                self.assertEqual(script.read_text(), source)
