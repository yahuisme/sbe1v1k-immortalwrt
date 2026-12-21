"""Build-time only: pin boot files, notices and corresponding source together."""
import hashlib
from pathlib import Path
import subprocess
import sys

GUIDE = 'https://raw.githubusercontent.com/hhaa12321/SBE1V1K-OpenWrt-Flash-Guide/7563171dfa72aa139944b875805859467862d21c'
UBOOT = '2e22419e8f7e52fed4103543c659ed2947851448'
FIRST = 'rtq7300t_boot_auto_upgrade_fw.img'
SECOND = 'sbe1v1k-chainloader.itb'
# Paths relative to the unpacked assistant, never user-provided download locations.
FILES = {
    'boot/' + FIRST: (f'{GUIDE}/tftp-root/{FIRST}', 859,
                      '498bc402dc720bd7cd93ffc400fbbd308d64785e950a8a5bc54ae72896a09bba'),
    'boot/' + SECOND: (f'https://github.com/YYH2913/http-uboot/releases/download/sbe1v1k_261116/{SECOND}',
                       804036, '52bc76d14fd2e24d1b22565cec950309785cd4d8049e9e23292b007649480d0a'),
    'licenses/launcher-MIT.txt': (f'{GUIDE}/LICENSE', 1066,
                                  'df430749170f8674cde8e186b69534d393076bd025167d48cc899ddc7eef747b'),
    'licenses/http-uboot-GPL-2.0.txt': (
        f'https://raw.githubusercontent.com/YYH2913/http-uboot/{UBOOT}/Licenses/gpl-2.0.txt',
        18092, '8177f97513213526df2cf6184d8ff986c675afb514d4e68a404010521b880643'),
    'licenses/http-uboot-source.tar.gz': (f'https://codeload.github.com/YYH2913/http-uboot/tar.gz/{UBOOT}',
                                          47566597, 'de4f17b488e35461f6220b09f92e61268f721c5d867a68472daf5dff1531e6e9'),
}


def check(name, size, stream):
    _, length, digest = FILES[name]
    if size != length or hashlib.file_digest(stream, 'sha256').hexdigest() != digest:
        raise ValueError('Invalid boot bundle member: ' + name)


def prepare(root):
    for name, (url, length, _) in FILES.items():
        dest = root / name
        dest.parent.mkdir(exist_ok=True)
        with dest.open('xb') as output:
            subprocess.run(['curl', '-q', '-fsSL', '--proto', '=https', '--proto-redir', '=https',
                            '--max-time', '120', '--max-filesize', str(length), url], stdout=output, check=True)
        with dest.open('rb') as stream:
            check(name, dest.stat().st_size, stream)


if __name__ == '__main__':
    prepare(Path(sys.argv[1]))
