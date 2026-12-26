"""Cache API faults must not turn an uncertain save into permission to prune."""
import contextlib
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from scripts import cache_helper as helper


class CacheApiTests(unittest.TestCase):
    def setUp(self):
        self.prefix = helper.PROFILE['cache_prefix']['cc']
        self.key = self.prefix + 'new'
        self.old = dict(id=1, key=self.prefix + 'old', ref='refs/heads/main', size_in_bytes=100)
        self.new = dict(self.old, id=2, key=self.key)
        self.enterContext(patch.dict(os.environ, GITHUB_REF=self.old['ref']))
        self.log = self.enterContext(contextlib.redirect_stdout(io.StringIO()))
        self.api = self.enterContext(patch.object(subprocess, 'check_output'))
        self.delete = self.enterContext(patch.object(subprocess, 'run'))

    def cleanup(self, *entries):
        self.api.return_value = json.dumps([dict(total_count=len(entries), actions_caches=entries)])
        return helper.cleanup(self.prefix, self.key, '[1,4]')

    def test_download_admission_boundaries(self):
        prefix = helper.PROFILE['cache_prefix']['dl']
        old = dict(self.old, key=prefix + 'old', size_in_bytes=3_000_000_000)
        peer = dict(old, id=2, ref='refs/heads/other')
        folder = Path(self.enterContext(tempfile.TemporaryDirectory()))
        payload = folder / 'dl.tar.zst'
        output = folder / 'output'
        self.enterContext(patch.dict(os.environ, GITHUB_OUTPUT=str(output)))

        def admit(size):
            with payload.open('wb') as stream:
                stream.truncate(size)
            return helper.admit(prefix, payload, prefix + 'new', replace=True)

        self.assertFalse(admit(4_000_000_001))
        self.api.assert_not_called()
        self.delete.assert_not_called()
        self.assertEqual(output.read_text(), 'save=false\n')
        self.assertIn('oversized', self.log.getvalue())

        def page(*rows):
            return json.dumps([dict(total_count=len(rows), actions_caches=rows)])

        # Even deleting our seed could not free enough room. Peer is protected.
        self.api.return_value = page(old, dict(peer, size_in_bytes=6_000_000_000))
        self.assertFalse(admit(4_000_000_000))
        self.assertIn('cannot fit', self.log.getvalue())
        self.delete.assert_not_called()
        # At the inclusive cap, only the approved same-branch seed may go.
        self.api.side_effect = [page(old, peer), page(peer)]
        self.assertTrue(admit(4_000_000_000))
        self.delete.assert_called_once_with(['gh', 'cache', 'delete', '1'], check=True, timeout=30)
        self.assertTrue(output.read_text().endswith('before-ids=[1,2]\nsave=true\n'))

    def test_ambiguous_upload_preserves_old_generation(self):
        for size in (0, 100):
            with self.subTest(size=size):
                self.assertFalse(self.cleanup(self.old, self.new, dict(self.new, id=3, size_in_bytes=size)))
                self.delete.assert_not_called()

    @patch.object(helper.time, 'sleep')
    def test_partial_save_inventory_retries_reads_only(self, sleep):
        def page(*entries):
            return json.dumps([dict(total_count=len(entries), actions_caches=entries)])

        partial = json.dumps([dict(total_count=2, actions_caches=[self.new])])
        self.api.side_effect = [partial, page(self.old), page(self.old, self.new), page(self.new)]
        self.assertTrue(self.cleanup())
        self.assertEqual(sleep.call_count, 2)
        self.delete.assert_called_once_with(['gh', 'cache', 'delete', '1'], check=True, timeout=30)

    def test_inventory_timeout_does_not_delete(self):
        self.api.side_effect = subprocess.TimeoutExpired('gh', 30)
        self.assertFalse(self.cleanup(self.old, self.new))
        self.api.assert_called_once()
        self.assertEqual(self.api.call_args.kwargs.get('timeout'), 30)
        self.delete.assert_not_called()

    def test_delete_timeout_stops_without_claiming_retention(self):
        self.delete.side_effect = subprocess.TimeoutExpired('gh', 30)
        self.assertFalse(self.cleanup(self.old, self.new, dict(self.old, id=4)))
        self.delete.assert_called_once_with(['gh', 'cache', 'delete', '1'], check=True, timeout=30)
        self.assertIn('unconfirmed deletion of cache 1', self.log.getvalue())
        self.assertNotIn('retaining old caches', self.log.getvalue())
