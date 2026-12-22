import io
import tarfile
import unittest
from scripts.image import inspect_archive, check_metadata, check_sizes


class Image(unittest.TestCase):
    def archive(self, board='askey_sbe1v1k', layout='mainline,large', extra=None, dirs=1, kernel=b'\xd0\x0d\xfe\xed', root=b'hsqs'):
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode='w', format=tarfile.USTAR_FORMAT) as tar:
            for _ in range(dirs):
                directory = tarfile.TarInfo('sysupgrade-askey_sbe1v1k/')
                directory.type = tarfile.DIRTYPE
                tar.addfile(directory)
            for name, data in [('CONTROL', f'BOARD={board}\nSBE1V1K_LAYOUTS={layout}\n'.encode()), ('kernel', kernel),
                               ('root', root)] + ([extra] if extra else []):
                info = tarfile.TarInfo('sysupgrade-askey_sbe1v1k/' + name)
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))
        out.seek(0)
        return out

    def test_mainline(self):
        self.assertEqual(inspect_archive(self.archive()), (4, 4))
        check_sizes(7 << 20, 122 << 20)
        for k, r in [(0, 1), (1, 0), ((7 << 20)+1, 1), (1, (122 << 20)+1)]:
            with self.assertRaises(ValueError):
                check_sizes(k, r)

    def test_invalid(self):
        for kwargs in [dict(dirs=0), dict(dirs=2), dict(board='other'), dict(layout='large'), dict(layout='mainline'), dict(layout=''),
                       dict(layout='mainline\nSBE1V1K_LAYOUT=mainline'), dict(extra=('kernel', b'bad')),
                       dict(extra=('../root', b'bad')), dict(root=b'bad'), dict(kernel=b'bad')]:
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                inspect_archive(self.archive(**kwargs))

    def test_board(self):
        data = dict(supported_devices=['askey,sbe1v1k'], version=dict(target='qualcommbe/ipq95xx'))
        check_metadata(data)
        for change in [dict(supported_devices=['askey,sbe1v1k-other']), dict(compat_version='2.0'),
                       dict(supported_devices='askey,sbe1v1k'), dict(version=dict(target='other'))]:
            with self.assertRaises(ValueError):
                check_metadata(data | change)
