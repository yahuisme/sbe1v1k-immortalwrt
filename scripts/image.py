"""Gate the actual sysupgrade, not just its filename or build directory."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zlib

TARGET = 'qualcommbe/ipq95xx'
PROFILE = 'askey_sbe1v1k'
BOARD = 'askey,sbe1v1k'
PREFIX = f'sysupgrade-{PROFILE}'
APPS = ('sbe1v1k-fancontrol', 'wifi7', 'easymesh', 'easyproxy', 'ttyd', 'wol')
REQUIRED = {pkg for app in APPS for pkg in (f'luci-app-{app}', f'luci-i18n-{app}-zh-cn')} | {
    'luci-app-package-manager', 'luci-theme-bootstrap',
    'luci-base', 'luci-i18n-base-zh-cn', 'kmod-hwmon-pwmfan', 'kmod-ath12k',
    'ipq-wifi-askey_sbe1v1k', 'kmod-qcom-ppe', 'hostapd-utils', 'ttyd', 'etherwake',
    'prplmesh-easymesh', 'sing-box-tiny', 'ip-full', 'kmod-inet-diag', 'kmod-nft-tproxy', 'kmod-tun', 'curl',
}

CONFIG = {f'PACKAGE_{name}' for name in REQUIRED} | {
    f'TARGET_qualcommbe_ipq95xx_DEVICE_{PROFILE}', 'JSON_OVERVIEW_IMAGE_INFO', 'USE_APK',
    'PACKAGE_luci', 'LUCI_LANG_zh_Hans', 'CCACHE', 'ATH12K_THERMAL',
}


def config_values(text):
    values = {}
    for line in text.splitlines():
        if line.startswith('CONFIG_') and '=' in line:
            name, value = line[7:].split('=', 1)
            values.setdefault(name, []).append(value)
        elif line.startswith('# CONFIG_') and line.endswith(' is not set'):
            name = line.removeprefix('# CONFIG_').removesuffix(' is not set')
            values.setdefault(name, []).append('n')
    return values


def check_config(text, requested=''):
    values = config_values(text)
    for name, wanted in config_values(requested).items():
        actual = values.get(name, ['n'])
        if len(wanted) != 1 or actual != wanted:
            raise ValueError(f'{name} wanted {wanted}, got {actual}')
    invalid = sorted(name for name in CONFIG if values.get(name) != ['y'])
    full = values.get('PACKAGE_sing-box', ['n'])
    if invalid or full != ['n']:
        raise ValueError(f'Invalid built-in selection: {invalid}, full sing-box: {full}')
    if 'y' in values.get('USE_LLVM_HOST', []):
        raise ValueError('Host LLVM selected but unavailable in the builder; review include/bpf.mk')


def check_packages(installed):
    missing = REQUIRED - installed.keys()
    if missing or 'sing-box' in installed:
        raise ValueError(f'Missing packages: {missing}, full sing-box: {"sing-box" in installed}')


def check_sizes(kernel, root):
    if not (512 <= kernel <= 7 << 20 and 96 <= root <= 122 << 20):
        raise ValueError(f'Outside Mainline partition limits: {kernel=}, {root=}')


def check_metadata(data):
    if (data.get('compat_version', '1.0') != '1.0' or 'new_supported_devices' in data
            or data.get('supported_devices') != [BOARD]
            or data.get('version', {}).get('target') != TARGET):
        raise ValueError('Unexpected sysupgrade metadata')


def inspect_archive(stream, dest=None):
    # The Mainline upload includes tar padding, metadata and signatures.
    if stream.seek(0, 2) > 129 << 20:
        raise ValueError('Exceeds Mainline upload limit')
    stream.seek(0)
    files = {}
    with tarfile.open(fileobj=stream, mode='r:') as tar:
        entries = iter(tar)
        directory = next(entries, None)
        if not directory or directory.name != PREFIX or not directory.isdir() or directory.size:
            raise ValueError('Missing sysupgrade directory')
        for part in ('CONTROL', 'kernel', 'root'):
            entry = next(entries, None)
            if (not entry or entry.name != f'{PREFIX}/{part}' or not entry.isfile() or entry.issparse()):
                raise ValueError(f'Expected sysupgrade member: {part}')
            files[part] = entry
        if next(entries, None):
            raise ValueError('Unexpected trailing member')
        # tarfile accepts EOF or one zero block; Web U-Boot requires both.
        stream.seek(tar.offset)
        if stream.read(1024) != bytes(1024):
            raise ValueError('Invalid sysupgrade tar end')
        sizes = files['kernel'].size, files['root'].size
        check_sizes(*sizes)
        expected = f'BOARD={PROFILE}\nSBE1V1K_LAYOUTS=mainline,large\n'.encode()
        if tar.extractfile(files['CONTROL']).read(256) != expected:
            raise ValueError('Wrong CONTROL board, layout or member order')
        for part in ('kernel', 'root'):
            with tar.extractfile(files[part]) as src:
                header = src.read(40 if part == 'kernel' else 96)
                if part == 'kernel':
                    valid = (header[:4] == b'\xd0\x0d\xfe\xed' and
                             40 <= int.from_bytes(header[4:8], 'big') <= files[part].size)
                else:
                    valid = (header[:4] == b'hsqs' and header[28:30] == b'\x04\x00' and
                             96 <= int.from_bytes(header[40:48], 'little') <= files[part].size)
                if not valid:
                    raise ValueError(f'Invalid {part} format or length')
                if dest is not None:
                    with (dest / part).open('xb') as out:
                        out.write(header)
                        shutil.copyfileobj(src, out)
        return sizes


def check_fit(data):
    # Follow the configuration bootm will use, not just the first image.
    import libfdt
    fit = libfdt.Fdt(data)
    configs = fit.path_offset('/configurations')
    default = fit.subnode_offset(configs, fit.getprop(configs, 'default').as_str())
    images = fit.path_offset('/images')

    def children(parent):
        node = fit.first_subnode(parent, quiet=(libfdt.NOTFOUND,))
        while node >= 0:
            yield node
            node = fit.next_subnode(node, quiet=(libfdt.NOTFOUND,))

    # Web U-Boot verifies all images, not just the default kernel and DTB.
    for image in children(images):
        payload = fit.getprop(image, 'data')
        hashes = [n for n in children(image) if fit.get_name(n).startswith('hash')]
        if not payload or not hashes:
            raise ValueError(f'Missing FIT hash or data: {fit.get_name(image)}')
        for node in hashes:
            algo = fit.getprop(node, 'algo').as_str()
            if algo == 'crc32':
                actual = zlib.crc32(payload).to_bytes(4, 'big')
            elif algo in ('sha1', 'sha256'):
                actual = hashlib.new(algo, payload).digest()
            else:
                raise ValueError(f'Unsupported FIT hash: {algo}')
            if actual != fit.getprop(node, 'value'):
                raise ValueError(f'FIT hash mismatch: {fit.get_name(image)} ({algo})')

    kernel = fit.subnode_offset(images, fit.getprop(default, 'kernel').as_str())
    if [fit.getprop(kernel, key).as_str() for key in ('type', 'os', 'arch')] != ['kernel', 'linux', 'arm64']:
        raise ValueError('Default FIT kernel must be ARM64 Linux')
    fdt = fit.subnode_offset(images, fit.getprop(default, 'fdt').as_str())
    blob = fit.getprop(fdt, 'data')
    dtb = libfdt.Fdt(blob)
    if dtb.totalsize() > len(blob) or BOARD not in dtb.getprop(0, 'compatible').as_stringlist():
        raise ValueError('Wrong default FIT device tree')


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
        check_fit((work / 'kernel').read_bytes())
        root = work / 'rootfs'
        subprocess.run(['unsquashfs', '-no-progress', '-d', root, work / 'root'], check=True)
        platform = Path('target/linux/qualcommbe/ipq95xx/base-files/lib/upgrade/platform.sh')
        if (root / 'lib/upgrade/platform.sh').read_bytes() != platform.read_bytes():
            raise ValueError('Incorrect SBE1V1K upgrade routing')
        wifi = Path('package/network/config/wifi-scripts/files')
        for rel in ('sbin/wifi', 'lib/wifi/mac80211.uc'):
            if (root / rel).read_bytes() != (wifi / rel).read_bytes():
                raise ValueError(f'Incorrect SBE1V1K wireless defaults: {rel}')
        source = Path('.external-packages/provenance.json')
        installed = external_packages.verify_root(root, source)
        check_packages(installed)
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
    if sys.argv[1] == '--check-config':
        check_config(Path('.config').read_text(), Path(sys.argv[2]).read_text())
    else:
        collect(Path(sys.argv[1]))
