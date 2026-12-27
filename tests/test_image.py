import io
import tarfile
import tempfile
import unittest
from scripts.image import inspect_archive, check_metadata, check_sizes


# Header-only samples shared by the build gate and the device upgrade tests.
FIT = bytes.fromhex('d00dfeed00000028') + bytes(504)
ROOTFS = b'hsqs' + bytes(24) + b'\x04' + bytes(11) + (96).to_bytes(8, 'little') + bytes(48)
INVALID = [dict(kernel=b'junk' + FIT[4:]), dict(kernel=FIT[:16]),
           dict(kernel=FIT[:-1]), dict(kernel=FIT[:4] + bytes(508)),
           dict(kernel=FIT[:4] + (513).to_bytes(4, 'big') + FIT[8:]),
           dict(root=b'junk' + ROOTFS[4:]), dict(root=ROOTFS[:4]),
           dict(root=ROOTFS[:28] + b'\x03' + ROOTFS[29:])]
INVALID += [dict(root=ROOTFS[:40] + n.to_bytes(8, 'little') + ROOTFS[48:])
            for n in (0, 1, 97, (1 << 32) + 96)]


class Image(unittest.TestCase):
    def archive(self, board='askey_sbe1v1k', layout='mainline,large', extra=None, dirs=1, kernel=FIT, root=ROOTFS):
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
        self.assertEqual(inspect_archive(self.archive()), (512, 96))
        check_sizes(7 << 20, 122 << 20)
        for k, r in [(511, 96), (512, 95), ((7 << 20)+1, 96), (512, (122 << 20)+1)]:
            with self.assertRaises(ValueError):
                check_sizes(k, r)

    def test_invalid(self):
        for kwargs in [dict(dirs=0), dict(dirs=2), dict(board='other'), dict(layout='large'), dict(layout='mainline'), dict(layout=''),
                       dict(layout='mainline\nSBE1V1K_LAYOUT=mainline'), dict(extra=('kernel', b'bad')),
                       dict(extra=('../root', b'bad')), *INVALID]:
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                inspect_archive(self.archive(**kwargs))

    def test_mainline_upload_limit(self):
        # Even matching partitions need room for the tar headers and fwtool.
        with tempfile.TemporaryFile() as stream:
            stream.write(self.archive().getvalue())
            stream.truncate(129 << 20)
            stream.seek(0)
            self.assertEqual(inspect_archive(stream), (512, 96))
            stream.truncate((129 << 20) + 1)
            stream.seek(0)
            with self.assertRaisesRegex(ValueError, 'upload limit'):
                inspect_archive(stream)

    def test_tar_end(self):
        data = self.archive().getvalue()
        with tarfile.open(fileobj=io.BytesIO(data)) as tar:
            tar.getmembers()
            end = tar.offset
        for tail in (b'', bytes(512), bytes(512) + b'x' * 512):
            with self.subTest(length=len(tail)), self.assertRaisesRegex(ValueError, 'tar end'):
                inspect_archive(io.BytesIO(data[:end] + tail))

    def test_board(self):
        data = dict(supported_devices=['askey,sbe1v1k'], version=dict(target='qualcommbe/ipq95xx'))
        check_metadata(data)
        for change in [dict(supported_devices=['askey,sbe1v1k-other']), dict(compat_version='2.0'),
                       dict(supported_devices='askey,sbe1v1k'), dict(version=dict(target='other'))]:
            with self.assertRaises(ValueError):
                check_metadata(data | change)
