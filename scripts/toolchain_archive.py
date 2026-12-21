"""Toolchain archive transports and paired host/toolchain root policy."""
from contextlib import contextmanager
import subprocess
import tarfile
import time

if __package__:
    from . import archive_members
else:
    import archive_members

PACKED = 'toolchain.tar.zst'
LEGACY = 'toolchain.tar.gz'


def candidate(directory):
    paths = [p for p in (directory / PACKED, directory / LEGACY) if p.exists() or p.is_symlink()]
    if len(paths) > 1 or paths and (paths[0].is_symlink() or not paths[0].is_file()):
        raise ValueError('ambiguous or nonregular toolchain archive')
    return paths[0] if paths else None


@contextmanager
def headers(archive):
    # tarfile stops at the tar end marker, before codec integrity checks may run.
    if archive.name == LEGACY:
        with archive_members.gzip_headers(archive) as tf:
            yield tf
        return
    with archive.open('rb') as stream:
        if stream.read(4) != b'\x28\xb5\x2f\xfd':
            raise ValueError('invalid toolchain zstd frame')
    with subprocess.Popen(['zstd', '-dc', '--', str(archive)], stdout=subprocess.PIPE) as proc:
        stream = proc.stdout
        assert stream is not None  # stdout=PIPE
        try:
            # tarfile slices its unread buffer on every header; keep the native record size.
            with tarfile.open(fileobj=stream, mode='r|') as tf:
                yield tf
            while stream.read(1024 * 1024):
                pass
            if proc.wait():
                raise ValueError('toolchain zstd decoding failed')
        finally:
            if proc.poll() is None:
                proc.kill()


def extract(archive, root):
    start = time.monotonic()
    validate_archive(archive, root)
    validated = time.monotonic()
    legacy = archive.name == LEGACY
    subprocess.run(['tar', '--gzip' if legacy else '--zstd', '--no-same-owner',
                    '-xf', str(archive), '-C', str(root)], check=True)
    print(f'Toolchain archive timing: format={"gzip" if legacy else "zstd"} '
          f'validate={validated - start:.3f}s extract={time.monotonic() - validated:.3f}s')


def allowed(path):
    parts = path.split('/')
    return (len(parts) >= 2 and parts[0] in ('build_dir', 'staging_dir')
            and (parts[1] == 'host' or parts[1].startswith('toolchain-')
                 and len(parts[1]) > len('toolchain-')))


def validate_roots(roots):
    build = roots['build_dir']
    staging = roots['staging_dir']
    if any(not side.get('host') or len(side) < 2 or not all(side.values())
           for side in (build, staging)):
        raise ValueError('incomplete toolchain artifact set')
    # Both native rules.mk files use TOOLCHAIN_DIR_NAME for BUILD_DIR_TOOLCHAIN
    # and TOOLCHAIN_DIR. Compare every basename, including extra generations.
    if build.keys() != staging.keys():
        raise ValueError('mismatched toolchain artifact roots: '
                         f'build_dir={sorted(build.keys() - {"host"})}, '
                         f'staging_dir={sorted(staging.keys() - {"host"})}')


def validate_archive(archive, root):
    members = archive_members.validate(headers(archive), root, allowed, config_rpath=True)
    roots = {'build_dir': {}, 'staging_dir': {}}
    for name in members:
        base, basename, *_ = name.split('/', 2)
        top = members.get(base + '/' + basename)
        roots[base][basename] = top is not None and top.isdir()
    validate_roots(roots)
