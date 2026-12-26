"""FIT semantics require the builder's python3-libfdt, not the Actions host."""
import hashlib
import unittest
import zlib

import libfdt
from scripts.image import check_fit


class Fit(unittest.TestCase):
    def test_default_fit(self):
        def tree(props):
            f = libfdt.FdtSw()
            f.finish_reservemap()
            with f.add_node(''):
                for name, value in props.items():
                    f.property(name, value)
            return f.as_fdt().as_bytearray()

        def sample(arch='arm64', board='askey,sbe1v1k', default='config@1'):
            dtb = tree({'compatible': (board + '\0qcom,ipq9570\0').encode()})
            fit = libfdt.FdtSw()
            fit.finish_reservemap()
            with fit.add_node(''):
                with fit.add_node('configurations'):
                    fit.property_string('default', default)
                    with fit.add_node('config@1'):
                        fit.property_string('kernel', 'k')
                        fit.property_string('fdt', 'd')
                with fit.add_node('images'):
                    with fit.add_node('k'):
                        fit.property_string('arch', arch)
                        fit.property_string('type', 'kernel')
                        fit.property_string('os', 'linux')
                        fit.property('data', b'kernel-data')
                        with fit.add_node('hash-1'):
                            fit.property_string('algo', 'crc32')
                            fit.property_u32('value', zlib.crc32(b'kernel-data'))
                    with fit.add_node('d'):
                        fit.property('data', bytes(dtb))
                        with fit.add_node('hash-1'):
                            fit.property_string('algo', 'sha1')
                            fit.property('value', hashlib.sha1(dtb).digest())
            return fit.as_fdt().as_bytearray()

        check_fit(sample())
        for payload in (b'kernel-data', b'qcom,ipq9570'):
            damaged = sample()
            damaged[damaged.index(payload) + 1] ^= 1
            with self.subTest(payload=payload), self.assertRaisesRegex(ValueError, 'FIT hash'):
                check_fit(damaged)
        for bad in (sample(arch='arm'), sample(board='askey,sbe1v1k-other'), sample(default='other')):
            with self.assertRaises((ValueError, libfdt.FdtException)):
                check_fit(bad)
