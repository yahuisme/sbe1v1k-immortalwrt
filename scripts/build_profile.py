#!/usr/bin/env python3
"""Load the checked-in build contract shared by CI helpers."""
import json
import os
from pathlib import Path
import re


def load(profile=None):
    # Runner helpers use the checked-out profile, even when DK_PROFILE names
    # a container-only mount. In /cache-scripts that checkout is absent, so
    # container helpers use the explicitly mounted DK_PROFILE instead.
    profile = Path(profile or os.environ.get('DK_PROFILE') or Path(__file__).resolve().parents[1] / 'user/default')
    if not (profile / 'build.json').is_file() and os.environ.get('DK_PROFILE'):
        profile = Path(os.environ['DK_PROFILE'])
    data = json.loads((profile / 'build.json').read_text())
    if (data['system'], data['device']) != ('immortalwrt', 'SBE1V1K'):
        raise ValueError('unsupported build system/device')
    if not re.fullmatch(r'[a-z0-9_]+/[a-z0-9_]+', data['target']):
        raise ValueError('invalid target')
    prefixes = data['cache_prefix']
    if (set(prefixes) != {'tb', 'tc', 'cc', 'dl'} or len(set(prefixes.values())) != len(prefixes)
            or any(not re.fullmatch(kind + r'-v[0-9]+-immortalwrt[.-]', prefix)
                   for kind, prefix in prefixes.items())):
        raise ValueError('incomplete cache namespaces')
    return data


if __name__ == '__main__':
    for kind, prefix in load(Path(__file__).resolve().parents[1] / 'user/default')['cache_prefix'].items():
        print(f'{kind.upper()}_PREFIX={prefix}')
