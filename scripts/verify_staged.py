#!/usr/bin/env python3
"""Bind staged bytes to native acceptance independently of best-effort records."""
import hashlib
import json
from pathlib import Path
import re
import sys

IMAGE = 'immortalwrt-qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade.bin'
ASSISTANT = 'SBE1V1K-Flash-Assistant-win-x64.zip'
WEB_UBOOT = 'SBE1V1K-Web-U-Boot.itb'
ASSETS = (IMAGE, ASSISTANT, WEB_UBOOT, 'SHA256SUMS')


def load_acceptance(accepted, binding):
    path = Path(accepted)
    if path.is_symlink() or not path.is_file():
        raise ValueError('invalid native acceptance binding')
    return acceptance_rows(path.read_bytes(), binding)


def acceptance_rows(raw, binding):
    if not re.fullmatch(r'[0-9a-f]{64}', binding):
        raise ValueError('invalid native acceptance binding')
    if hashlib.sha256(raw).hexdigest() != binding:
        raise ValueError('native acceptance record changed')
    record = json.loads(raw)
    entries = record.get('images') if isinstance(record, dict) else None
    if (not isinstance(entries, list) or type(record.get('version')) is not int or record['version'] != 1
            or len(entries) != len(ASSETS)
            or any(not isinstance(e, dict) or set(e) != {'name', 'size', 'digest'}
                   or not isinstance(e['name'], str) for e in entries)
            or {e.get('name') for e in entries} != set(ASSETS)):
        raise ValueError('invalid native acceptance inventory')
    for entry in entries:
        if (type(entry.get('size')) is not int or entry['size'] <= 0
                or not isinstance(entry['digest'], str)
                or not re.fullmatch(r'sha256:[0-9a-f]{64}', entry['digest'])):
            raise ValueError('invalid native acceptance digest/size')
    return sorted(entries, key=lambda e: e['name'])


def collect(directory):
    assets = {p.name for p in directory.iterdir() if p.suffix in ('.bin', '.zip', '.itb') or p.name == 'SHA256SUMS'}
    if assets != set(ASSETS):
        raise ValueError('unexpected staged assets')
    result = []
    for path in sorted((directory / name for name in ASSETS), key=lambda p: p.name):
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError("missing, empty or symlink release image: " + path.name)
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        result.append({"name": path.name, "size": path.stat().st_size,
                       "digest": "sha256:" + digest})
    return result


def verify(directory, accepted, binding):
    directory = Path(directory)
    expected = load_acceptance(accepted, binding)
    actual = collect(directory)
    if expected != actual:
        raise ValueError('staged image differs from native acceptance')
    return [directory / entry['name'] for entry in actual]


if __name__ == '__main__':
    print(*verify(*sys.argv[1:]), sep='\n')
