"""Bind the two native outputs to the same release without executing either."""
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import shutil
from zipfile import ZipFile

if __package__:
    from . import boot_bundle
    from .verify_staged import ASSISTANT, IMAGE, collect
else:
    import boot_bundle
    from verify_staged import ASSISTANT, IMAGE, collect


def stage(inputs, output, image_sha, zip_sha, boot_sha):
    image = inputs / 'firmware' / IMAGE
    archive = inputs / 'installer' / ASSISTANT
    for path, expected in ((image, image_sha), (archive, zip_sha)):
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError('Missing native output: ' + path.name)
        with path.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != expected:
                raise ValueError('Native output changed: ' + path.name)
    with ZipFile(archive) as z:
        seen = set()
        hashes = {}
        for entry in z.infolist():
            name = entry.filename
            p = PurePosixPath(name)
            if (name.casefold() in seen or p.is_absolute() or '..' in p.parts or ':' in name or '\\' in name
                    or name != p.as_posix() or entry.orig_filename != name
                    or any(part.endswith((' ', '.')) for part in p.parts)
                    or (entry.external_attr >> 16) & 0o170000 == 0o120000):
                raise ValueError('Unexpected assistant member')
            seen.add(name.casefold())
            if name not in boot_bundle.FILES and (p.parts[0].casefold() in ('boot', 'licenses')
                    or p.suffix.lower() in ('.img', '.itb', '.tar', '.bin', '.gz')):
                raise ValueError('Unexpected assistant member')
            # Reading to EOF also checks the CRC. Don't inflate the boot bundle twice.
            with z.open(entry) as stream:
                if name in boot_bundle.FILES:
                    hashes[name] = boot_bundle.digest(stream)
                else:
                    while stream.read(1024 * 1024):
                        pass
        if boot_bundle.seal(hashes) != boot_sha:
            raise ValueError('Invalid boot bundle')
        for member in ('install.md', 'SBE1V1K.exe', 'SBE1V1K.dll', 'coreclr.dll', 'PresentationFramework.dll'):
            if z.getinfo(member).file_size <= 0:
                raise ValueError('Empty assistant member: ' + member)
    output.mkdir()
    for path in (image, archive):
        shutil.copyfile(path, output / path.name)
    (output / 'SHA256SUMS').write_text(f'{image_sha}  {IMAGE}\n{zip_sha}  {ASSISTANT}\n')
    entries = collect(output)
    digests = {e['name']: e['digest'] for e in entries}
    if digests[IMAGE] != 'sha256:' + image_sha or digests[ASSISTANT] != 'sha256:' + zip_sha:
        raise ValueError('Staging copy differs from native outputs')
    proof = dict(version=1, images=entries)
    (output / 'accepted-images.json').write_text(json.dumps(proof, sort_keys=True) + '\n')


if __name__ == '__main__':
    stage(Path('inputs'), Path('firmware'), os.environ['IMAGE_SHA'], os.environ['ZIP_SHA'], os.environ['BOOT_SHA'])
