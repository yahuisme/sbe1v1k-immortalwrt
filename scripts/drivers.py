"""Install SBE1V1K backports at their native buildroot layers before defconfig."""
from hashlib import sha256
from pathlib import Path
import subprocess
import sys


# Lock reviewed source inputs, not the rolling ImmortalWrt commit.
RPCD_RECIPE = '3476caa3d841a864fbcc07ea5ef984a7b1c5f67fd304dc66068da3a25ccd7463'
UCI_RECIPE = '1d28d69f59566ca521bf7ab5f23c5ab6ec8b338172452a4b403bbff186dfd960'
IW_RECIPE = '294749f54bd7a6e876335b26448d025b5f377051471a3a37cdd6e24391e1b12c'
IW_MULTI = '75be508c242fa2e0d1b16388f245414e092b5fe0f26864055a55eccd388ee932'
MAC_RECIPE = '48780caad5ad9177bf9824057545dfd7a61e7ed012733aa34084b82b84764b5e'
MAC_RELEASE = b'34'
MAC_CHAIN = '5d187a35bbe024d39e4d144881b43d9ddfd9c9483aeeeb233c8fd7157df8b81b'
EDMA_CHAIN = 'ea6504976523b2ce6fed8af22f680d637932d5517aa4736e16564e1012f7f514'
FAN_CHAIN = '97dedde59522484b4431160239b8d5b5d4da065c86f32e426eb2e8105234d7a3'
BOARD = 'target/linux/qualcommbe/dts/ipq9570-sbe1v1k.dts'
FAN_BOARD_DIGEST = 'cc94c58d05d160b0a9b724dfdaff1c68341d5b7a8160e8ba33ac820f97f85ac5'
FAN_INPUTS = {
    'target/linux/generic/kernel-6.18': 'f0fa6f33d604aba9fc301d3e5f48ccef5b9812bec50e8bcb933cb28789d51e42',
    BOARD: 'd99846618a392ae6c08f44ddde69a72294d75252515e5a3ebd33c7d485a573f2',
}
FAN_PATCH = 'qualcommbe/0900-hwmon-pwm-fan-sbe1v1k-cooling-profile.patch'
PHY_PATCH = 'qualcommbe/0901-net-phy-qca807x-qsgmii-reset.patch'
PAYLOAD = {
    'qualcommbe/0902-ppe-napi-state.patch':
        '5fca1e07a5c026085ce62325513b9d7aeb5564684a6c79e9dd736052764f94ab',
    'qualcommbe/0903-ppe-port-cleanup.patch':
        '2319d2b43e8dfc1f4cca96a6b8189a9aa27552775e36043f74c69a6b752774d9',
    'qualcommbe/0904-edma-tx-queues.patch':
        'b635f61bb183a72a7a9b3f6808f1cf05c6978fdda74c5cf45047c82b579fff7a',
    'iwinfo/998-fix-multi-radio-scan.patch':
        'fac4dbe995e7bf939392b0f87bf7c11be94f09740f9769454bffb4021919e121',
    'iwinfo/999-fix-txpower-list.patch':
        '70fb565a2bd4ab12566dfa42b5f7663c9b96fcc270bd156631b4c1588a1d5f96',
    'rpcd/100-iwinfo-scan.patch':
        '95b95cf230bb87e9ab7fca339365c968d3e075836c099be121a55b0cf6cec73d',
    'uci/100-check-commit-writes.patch':
        'cc0c2b3ca140726c565a4cad83e447940e52d8a083efe7303ea2a90dc6ce77de',
    'ath12k/950-sbe1v1k-wmi-phy-count.patch':
        '2efb6a12e46838c410a2dd2f1f4a5b86e1d947181b41f9ff8bc5406ec210c13b',
    'ath12k/951-sbe1v1k-early-fw-stats.patch':
        'b1b89253fe3b8e57a62fcce538f0fcfc4fc4ef43a9e96bbb7249cfef4c893ac2',
    'ath12k/952-sbe1v1k-flush-sta.patch':
        'ee33ecc6dca5927bd7626447b2252b62ab0299de8c3918b14b86472a421241a8',
    'ath12k/953-sbe1v1k-eapol-tx.patch':
        '6ced07b514a5cdb16b8e748b7d90b2d2b1119c1121e07213f5582d105cdbe9ba',
    'ath12k/954-sbe1v1k-radio-mac.patch':
        '8e08c73055ca93609a438914743c0fa4c64132c575f190de1193e8964fb7977a',
    'ath12k/955-sbe1v1k-reo-flush.patch':
        '406f8931fa0a134ea4f288ce4afffd29ae5e9613bd984069d2c2c2687f83e06c',
    'ath12k/956-sbe1v1k-reo-setup.patch':
        '125b5613448840bdaa741332a096a0c2c094201d4dee6a01f67b3de9179a02ac',
    'ath12k/957-sbe1v1k-reo-delete.patch':
        '81af710039a9343454baa27c4d920d32eabc4a8eebacdc5cb3dff067157c5c9d',
    'ath12k/958-sbe1v1k-tpe-restart.patch':
        '35a350940cea0a1bf655d75d979beaea67ec487e3ef1ca59afbad5a8de8922bb',
    'ath12k/959-sbe1v1k-qmi-mem-size.patch':
        'f9c4dbf13b051054a943ea65db007eba8323fa9ed1d1e03a6d7df43071062b31',
    'ath12k/960-sbe1v1k-tx-status.patch':
        '9e79b21e2d9ed88b285cbbcd57747f1daebb95d92ce84bcb39252fa5e0e469dc',
    'ath12k/961-sbe1v1k-vdev-count.patch':
        'eaa618bbb27f942aea26daf1d46466b3059d0a4b76da629d564127173f945d07',
    'ath12k/962-sbe1v1k-tx-dma.patch':
        'd81e0485cbf56a20f4b514cdb36571619b0268d644706a99192496bff5d18c1e',
    'ath12k/963-sbe1v1k-reoq-lut.patch':
        'f8d8ecd51ddf47e1380ae15537e5c8510ea2928650f43a960b48607e5feb5f8e',
    'ath12k/964-sbe1v1k-he-ba.patch':
        '5bc1fb032dde9accbf7e9f64198c54ecf36368e019310afa7e4c3503444f6e5b',
    'ath12k/965-sbe1v1k-cc-pages.patch':
        '554beb55b385a0d6490d02c8811aa5af9fc3f6a89ba99b48516e365fa8ea8d06',
    'ath12k/966-sbe1v1k-rxdma-cache.patch':
        '9cb5cbb9a04ecd3fdbc77bc5cbfde9918278d3f002e829d12fc6b7b3d466cfd8',
    'ath12k/967-sbe1v1k-peer-table.patch':
        '68790f71bf91b331e0f0d613717a75ee735da6ddfae40aacb760f0ed6635564a',
    'ath12k/968-sbe1v1k-key-restart.patch':
        'dd65ffc77e14595030b38e6526914cc18168650e8d1f2d5dd9bb758650bc2827',
    'ath12k/969-sbe1v1k-ap-reconnect.patch':
        'c1a357f4e0bff6a7a6d3dcca0e80872631575a4106fa9b1247ebdd0f63c2e8cd',
    'ath12k/970-sbe1v1k-dfs-state.patch':
        'a628e42986018491c789c924e61fdff9ad9b39051a898c57d12b89ba3b31b0cc',
    'ath12k/971-sbe1v1k-tx-retries.patch':
        '8dcf94720a0d1147a9c295ff050d6d20f530a89a74a17d4ffe967ad3bbf6536b',
    'ath12k/972-sbe1v1k-tx-failed.patch':
        '8f033194b0c9e10fbc0e8e3d487329187e9623ab3d067b45ecaa3e21b4ffb422',
    'ath12k/973-sbe1v1k-cac-time.patch':
        'fde1ca56d4e8f19f10447581586d5cb8de5f48e152dae916e6f1145ff876fda5',
    FAN_PATCH: '83c5c3cf2f4f96c05a743fc61b07bfbe163afcff3e98e0dc892a3fc5b22b5039',
    PHY_PATCH: '6a40c2bdabad2278133745537be43bc51e463431c5b66a7a1f74ed5e9e1033b1',
}


def chain(entries):
    return sha256(''.join(f'{name}:{entries[name]}\n' for name in sorted(entries)).encode()).hexdigest()


def kernel_patches(group):
    # Native PatchDir also honors series and compressed files, unlike a *.patch glob.
    for path in group.iterdir():
        if path.is_symlink() or not path.is_file() or path.suffix != '.patch':
            raise ValueError(f'Review kernel patch order: {path}')
        yield path


def install(root, source):
    recipe = root / 'package/kernel/mac80211'
    makefile = recipe / 'Makefile'
    wireless = recipe / 'patches/ath12k'
    target = root / 'target/linux/qualcommbe/patches-6.18'
    paths = {'ath12k': wireless, 'qualcommbe': target}
    for name, digest in [('uci', UCI_RECIPE), ('rpcd', RPCD_RECIPE)]:
        package = root / 'package/system' / name
        paths[name] = package / 'patches'
        if (sha256((package / 'Makefile').read_bytes()).hexdigest() != digest
                or any(f'{name}/{p.name}' not in PAYLOAD for p in paths[name].glob('*'))):
            raise ValueError(f"Review {'UCI' if name == 'uci' else name} recipe and patches")
    iw = root / 'package/network/utils/iwinfo'
    iw_patches = iw / 'patches'
    if (sha256((iw / 'Makefile').read_bytes()).hexdigest() != IW_RECIPE
            or {p.name: sha256(p.read_bytes()).hexdigest() for p in iw_patches.iterdir()
                if 'iwinfo/' + p.name not in PAYLOAD} != {'100-multi_radio.patch': IW_MULTI}):
        raise ValueError('Review iwinfo recipe and multi-radio support')
    paths['iwinfo'] = iw_patches
    pending = []
    for relative, expected in PAYLOAD.items():
        patch = source / relative
        data = patch.read_bytes()
        if sha256(data).hexdigest() != expected:
            raise ValueError(f'Unexpected patch contents: {patch}')
        dest = paths[patch.parent.name] / patch.name
        if dest.is_symlink() or (dest.exists() and dest.read_bytes() != data):
            raise ValueError(f'Conflicting upstream patch: {dest}')
        if not dest.exists():
            pending.append((dest, data))

    fresh = any(p.parent == wireless for p, _ in pending)
    text = makefile.read_bytes()
    local_release = b'PKG_RELEASE:=' + MAC_RELEASE + b'\n'
    native = text if fresh else text.replace(local_release, b'PKG_RELEASE:=24\n')
    if sha256(native).hexdigest() != MAC_RECIPE or (not fresh and native == text):
        raise ValueError('Review mac80211 recipe, backports version and local release')
    entries = {}
    for group in ('build', 'subsys', 'ath', 'ath5k', 'ath9k', 'ath10k', 'ath11k', 'ath12k'):
        for path in (recipe / 'patches' / group).iterdir():
            name = f'{group}/{path.name}'
            if not fresh and name in PAYLOAD:
                continue
            entries[name] = sha256(path.read_bytes()).hexdigest()
    if chain(entries) != MAC_CHAIN:
        raise ValueError('Review native mac80211 predecessors and ath12k fixes')

    for name, expected in FAN_INPUTS.items():
        if name == BOARD and not fresh:
            expected = FAN_BOARD_DIGEST
        if sha256((root / name).read_bytes()).hexdigest() != expected:
            raise ValueError(f'Review native fan input: {name}')
    entries = {}
    ppe = {}
    tokens = (b'drivers/hwmon/pwm-fan.c', b'drivers/thermal/', b'ipq9574.dtsi',
              b'ipq9570-sbe1v1k.dts', b'drivers/pwm/pwm-ipq.c', b'drivers/pwm/core.c')
    generic = root / 'target/linux/generic'
    for group in (generic / 'backport-6.18', generic / 'pending-6.18',
                  generic / 'hack-6.18', target):
        for path in kernel_patches(group):
            if group == target and 'qualcommbe/' + path.name in PAYLOAD:
                continue
            data = path.read_bytes()
            if b'/ethernet/qualcomm/ppe/' in data:
                ppe[path.relative_to(root).as_posix()] = sha256(data).hexdigest()
            if b'drivers/net/phy/qcom/qca807x.c' in data:
                raise ValueError(f'Review native QCA807x changes: {path}')
            if any(token in data for token in tokens):
                entries[path.relative_to(root).as_posix()] = sha256(data).hexdigest()
    if chain(ppe) != EDMA_CHAIN:
        raise ValueError('Review native PPE/EDMA predecessors')
    if chain(entries) != FAN_CHAIN:
        raise ValueError('Review native PWM, thermal and board predecessors')

    # wifi-scripts installs its files directly. Check the installed side on repeats.
    scripts = Path(__file__).resolve().parent
    args = [] if fresh else ['--reverse', '--check']
    subprocess.run(['git', 'apply', *args, scripts / 'ath12k-recovery.patch',
                    scripts / 'iwinfo-scan.patch', scripts / 'sbe1v1k-fan.patch'], cwd=root, check=True)
    if sha256((root / BOARD).read_bytes()).hexdigest() != FAN_BOARD_DIGEST:
        raise ValueError('Review installed fan curve')

    for name in ('uci', 'rpcd'):
        paths[name].mkdir(exist_ok=True)
    for path, data in pending:
        with path.open('xb') as out:
            out.write(data)
        print('Installed', path.name)
    if fresh:
        makefile.write_bytes(text.replace(b'PKG_RELEASE:=24\n', local_release))


if __name__ == '__main__':
    install(Path.cwd(), Path(sys.argv[1]))
