"""Bind both offline boot images and their source to the Linux job's digest."""
import hashlib
import os
from pathlib import Path
import shutil
import sys

if __package__:
    from .verify_staged import IMAGE
else:
    from verify_staged import IMAGE

PAGE = 'licenses/files/lib/lwip/httpd/htdocs/index.html'
FIRST = 'rtq7300t_boot_auto_upgrade_fw.img'
SECOND = 'sbe1v1k-chainloader.itb'
FILES = {'boot/' + FIRST, 'boot/' + SECOND,
         'licenses/http-uboot-source.tar.gz', 'licenses/http-uboot-GPL-2.0.txt',
         'licenses/launcher-MIT.txt', 'licenses/auto.its', 'licenses/boot.cmd',
         'licenses/upstream.sha256', 'licenses/build.sh', 'licenses/README.md', PAGE,
         'licenses/files/board/qualcomm/sbe1v1k-chainloader/sbe1v1k-chainloader.env',
         'licenses/files/board/qualcomm/sbe1v1k-chainloader/sbe1v1k-chainloader.c',
         'licenses/files/cmd/http_recovery.c',
         'licenses/files/common/button_cmd.c',
         'licenses/files/configs/sbe1v1k_chainloader_defconfig',
         'licenses/files/net/lwip/httpd_recovery.c'}


def digest(stream):
    return hashlib.file_digest(stream, 'sha256').hexdigest()


def seal(hashes):
    if hashes.keys() != FILES:
        raise ValueError('Missing boot bundle member')
    rows = ''.join(f'{hashes[name]}  {name}\n' for name in sorted(FILES))
    return hashlib.sha256(rows.encode()).hexdigest()


def inventory(root):
    hashes = {}
    for name in FILES:
        path = root / name
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError('Missing boot bundle member: ' + name)
        with path.open('rb') as stream:
            hashes[name] = digest(stream)
    return hashes


def binding(root):
    return seal(inventory(root))


def prepare(root, output, pins, expected):
    hashes = inventory(root)
    if seal(hashes) != expected:
        raise ValueError('Invalid boot bundle')
    fields = [f'    public const string FirmwareName = "{IMAGE}";',
              f'    public const string Page = "{PAGE}";']
    for key, file in [('First', FIRST), ('Second', SECOND)]:
        name = 'boot/' + file
        size = (root / name).stat().st_size
        if size > (65536 if key == 'First' else 4 << 20):
            raise ValueError('Oversized boot image: ' + file)
        fields.append(f'    public const int {key}Size = {size};')
        fields.append(f'    public const string {key}Sha = "{hashes[name]}";')
    for name in FILES:
        dest = output / name
        dest.parent.mkdir(parents=True, exist_ok=True)
        with (root / name).open('rb') as src, dest.open('xb') as out:
            shutil.copyfileobj(src, out)
    pins.write_text('namespace Assistant;\ninternal static class BootPins\n{\n' +
                    '\n'.join(fields) + '\n}\n', encoding='ascii')


if __name__ == '__main__':
    if sys.argv[1:] == ['seal']:
        print('binding=' + binding(Path('bundle')))
    elif sys.argv[1:] == ['prepare']:
        prepare(Path('bundle'), Path('output'), Path('installer/Assistant/BootPins.g.cs'), os.environ['BOOT_SHA'])
    else:
        raise SystemExit('Expected seal or prepare')
