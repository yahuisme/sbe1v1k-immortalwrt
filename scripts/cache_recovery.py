#!/usr/bin/env python3
"""Fail-clean restoration for SBE1V1K cache archives."""
import argparse
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tarfile
import gzip
import zlib
from contextlib import redirect_stdout

if __package__:
    from . import cache as toolchain
else:
    import cache as toolchain


def clear(path):
    try:
        mode = path.lstat().st_mode
    except FileNotFoundError:
        return
    if stat.S_ISDIR(mode):
        shutil.rmtree(path)
    else:
        path.unlink()


def clear_restored(kind, root):
    if kind == 'toolchain':
        for name in ('build_dir', 'staging_dir'):
            clear(root / name)
    else:
        clear(root)
        root.mkdir(parents=True, exist_ok=True)


def extract_rolling(candidate, root):
    # tar can stop at its end marker before the decoder checks the trailer.
    # Drain the same pipe, without extracting a second tar or decoding twice.
    codec = 'zstd' if candidate.suffix == '.zst' else 'gzip'
    with subprocess.Popen([codec, '-dc', '--', str(candidate)], stdout=subprocess.PIPE) as decoder:
        subprocess.run(['tar', '-xf', '-', '-C', str(root)], stdin=decoder.stdout, check=True)
        while decoder.stdout.read(1024 * 1024):
            pass
        if decoder.wait():
            raise ValueError(f'{codec} decoding failed')


def restore(kind, root, archive, expected, restored, outcome):
    exact = kind == 'toolchain'
    candidate = archive / (kind + '.tar.gz')
    clear_restored(kind, root)
    hit = False
    try:
        if outcome == 'success' and restored and (not exact or restored == expected):
            if exact:
                candidate = toolchain.toolchain_archive.candidate(archive)
            else:
                current = archive / (kind + '.tar.zst')
                if current.exists() or current.is_symlink():
                    if candidate.exists() or candidate.is_symlink():
                        raise ValueError(f'ambiguous {kind} cache archives')
                    candidate = current
            if candidate is None or candidate.is_symlink() or not candidate.is_file():
                raise ValueError('missing/linked cache archive')
            if exact:
                keyfile = archive / 'key'
                if keyfile.is_symlink() or not keyfile.is_file():
                    raise ValueError('missing/linked exact cache metadata')
                try:
                    with redirect_stdout(sys.stderr):
                        restored_ok = toolchain.restore(root, archive, expected)
                except FileNotFoundError as exc:
                    # Missing archive inputs are recoverable, not cleanup failures.
                    if exc.filename not in (str(candidate), str(keyfile)):
                        raise
                    raise ValueError(f'exact cache input disappeared: {exc.filename}') from exc
                if not restored_ok:
                    raise ValueError(f'{kind} archive disappeared before restore')
                toolchain.validate_artifacts(root)
            else:
                extract_rolling(candidate, root)
            hit = True
    except (ValueError, EOFError, tarfile.TarError, gzip.BadGzipFile, zlib.error,
            subprocess.CalledProcessError) as exc:
        print(f'::warning::Cache restore rejected; cold {kind}: {exc}', file=sys.stderr)
        if exact:
            print(f'::warning::Inspect toolchain cache {expected}; if corrupt, remove this key '
                  'in Actions > Caches before rebuilding.', file=sys.stderr)
    if not hit:
        clear_restored(kind, root)
    # Only extracted data survives restore. Empty the upload bind mount before
    # compilation so old archives neither consume disk nor join a later save.
    archive.mkdir(parents=True, exist_ok=True)
    for path in archive.iterdir():
        clear(path)
    print('hit=' + str(hit).lower())
    print('matched-key=' + (restored if hit else ''))
    print('poisoned=' + str(exact and not hit and bool(restored or outcome != 'success')).lower())


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='mode', required=True)
    unpack = commands.add_parser('restore')
    unpack.add_argument('kind', choices=['ccache', 'dl', 'toolchain'])
    unpack.add_argument('root', type=Path)
    unpack.add_argument('archive', type=Path)
    unpack.add_argument('expected')
    unpack.add_argument('--restored', default='')
    unpack.add_argument('--outcome', default='success')
    args = parser.parse_args()
    restore(args.kind, args.root, args.archive, args.expected, args.restored, args.outcome)
