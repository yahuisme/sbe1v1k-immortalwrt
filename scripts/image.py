"""Gate the actual sysupgrade, not just its filename or build directory."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile

TARGET = 'qualcommbe/ipq95xx'
PROFILE = 'askey_sbe1v1k'
BOARD = 'askey,sbe1v1k'
PREFIX = f'sysupgrade-{PROFILE}'


def check_sizes(kernel, root):
    if not (0 < kernel <= 7 << 20 and 0 < root <= 122 << 20):
        raise ValueError(f'Outside Mainline partition limits: {kernel=}, {root=}')


def check_metadata(data):
    if (data.get('compat_version', '1.0') != '1.0' or 'new_supported_devices' in data
            or data.get('supported_devices') != [BOARD]
            or data.get('version', {}).get('target') != TARGET):
        raise ValueError('Unexpected sysupgrade metadata')


def inspect_archive(stream, dest=None):
    files = {}
    with tarfile.open(fileobj=stream, mode='r:') as tar:
        for entry in tar:
            if entry.name == PREFIX and entry.isdir():
                continue
            parent, _, part = entry.name.rpartition('/')
            if (parent != PREFIX or part not in ('CONTROL', 'kernel', 'root')
                    or part in files or not entry.isfile() or entry.issparse()):
                raise ValueError(f'Unexpected member: {entry.name}')
            files[part] = entry
        if set(files) != {'CONTROL', 'kernel', 'root'}:
            raise ValueError('Incomplete sysupgrade')
        sizes = files['kernel'].size, files['root'].size
        check_sizes(*sizes)
        expected = f'BOARD={PROFILE}\nSBE1V1K_LAYOUT=mainline\n'.encode()
        if (list(files) != ['CONTROL', 'kernel', 'root'] or
                tar.extractfile(files['CONTROL']).read(256) != expected):
            raise ValueError('Wrong CONTROL board, layout or member order')
        for part, magic in [('kernel', b'\xd0\x0d\xfe\xed'), ('root', b'hsqs')]:
            with tar.extractfile(files[part]) as src:
                if src.read(4) != magic:
                    raise ValueError(f'Invalid {part} format')
                if dest is not None:
                    with (dest / part).open('xb') as out:
                        out.write(magic)
                        shutil.copyfileobj(src, out)
        return sizes


def collect(output):
    import external_packages
    folder = Path('bin/targets') / TARGET
    info = json.loads((folder / 'profiles.json').read_text())
    profile = info['profiles'][PROFILE]
    if info['target'] != TARGET or profile['supported_devices'] != [BOARD]:
        raise ValueError('Unexpected profile')
    image, = [item for item in profile['images'] if item['type'] == 'sysupgrade'
              and item['filesystem'] == 'squashfs']
    name = image['name']
    if name != f'immortalwrt-qualcommbe-ipq95xx-{PROFILE}-squashfs-sysupgrade.bin':
        raise ValueError('Unexpected artifact name')
    path = folder / name
    digest = external_packages.digest(path)
    if digest != image['sha256']:
        raise ValueError('profiles.json hash mismatch')
    with tempfile.TemporaryDirectory() as tmp, path.open('rb') as stream:
        work = Path(tmp)
        metadata = work / 'metadata.json'
        subprocess.run(['staging_dir/host/bin/fwtool', '-i', metadata, path], check=True)
        check_metadata(json.loads(metadata.read_text()))
        sizes = inspect_archive(stream, work)
        subprocess.run(['dumpimage', '-l', work / 'kernel'], check=True)
        root = work / 'rootfs'
        subprocess.run(['unsquashfs', '-no-progress', '-d', root, work / 'root'], check=True)
        source = Path('.external-packages/provenance.json')
        installed = external_packages.verify_root(root, source)
        required = {'luci-base', 'luci-i18n-base-zh-cn', 'kmod-hwmon-pwmfan', 'kmod-ath12k',
                    'ipq-wifi-askey_sbe1v1k', 'kmod-qcom-ppe'}
        if not required <= installed.keys():
            raise ValueError(f'Missing packages: {required - installed.keys()}')
        for script in ('99-sbe1v1k-defaults', '99-sbe1v1k-aurora'):
            rel = Path('etc/uci-defaults') / script
            if (root / rel).read_bytes() != (Path('/bld/user/default/files') / rel).read_bytes():
                raise ValueError(f'Incorrect overlay: {script}')
        shutil.copyfile(source, output / 'aurora.json')
        shutil.copyfile(metadata, output / 'metadata.json')
        (output / 'packages.json').write_text(json.dumps(installed, sort_keys=True, indent=2) + '\n')
    shutil.copyfile(path, output / name)
    (output / 'SHA256SUMS').write_text(f'{digest}  {name}\n')
    print(f"{info['version_code']}: {name} kernel/root bytes: {sizes}")


if __name__ == '__main__':
    collect(Path(sys.argv[1]))
