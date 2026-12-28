"""Bind the two native outputs to the same release without executing either."""
import hashlib
import json
import os
from pathlib import Path
import shutil
from zipfile import ZipFile

if __package__:
    from . import boot_bundle
    from .verify_staged import ASSISTANT, IMAGE, WEB_UBOOT, collect
else:
    import boot_bundle
    from verify_staged import ASSISTANT, IMAGE, WEB_UBOOT, collect


def stage(inputs, output, image_sha, zip_sha, boot_sha):
    image = inputs / 'firmware' / IMAGE
    archive = inputs / 'installer' / ASSISTANT
    for path, expected in ((image, image_sha), (archive, zip_sha)):
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError('Missing native output: ' + path.name)
        with path.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != expected:
                raise ValueError('Native output changed: ' + path.name)
    guides = {'sbe1v1k-first-flash.md', 'sbe1v1k-first-flash.en.md'}
    required = guides | {'SBE1V1K-Flash-Assistant.exe'}
    allowed = boot_bundle.FILES | required
    with ZipFile(archive) as z:
        seen = set()
        hashes = {}
        for entry in z.infolist():
            name = entry.filename
            if (name not in allowed
                    or name in seen or entry.orig_filename != name
                    or (entry.external_attr >> 16) & 0o170000 == 0o120000):
                raise ValueError('Unexpected assistant member')
            seen.add(name)
            if not entry.file_size:
                raise ValueError('Empty assistant member: ' + name)
            # Reading to EOF also checks the CRC. Don't inflate the boot bundle twice.
            with z.open(entry) as stream:
                if name in boot_bundle.FILES:
                    hashes[name] = boot_bundle.digest(stream)
                elif name in guides:
                    # Windows checkout may use CRLF; the instructions must otherwise match.
                    expected = Path(name).read_text(encoding='utf-8').encode()
                    if stream.read(2 * len(expected) + 1).replace(b'\r\n', b'\n') != expected:
                        raise ValueError('Incorrect assistant guide')
                else:
                    while stream.read(1024 * 1024):
                        pass
        if boot_bundle.seal(hashes) != boot_sha:
            raise ValueError('Invalid boot bundle')
        if not required <= seen:
            raise ValueError('Missing assistant program or guide')
        output.mkdir()
        (output / 'recovery.html').write_bytes(z.read(boot_bundle.PAGE))
        loader = 'boot/' + boot_bundle.SECOND
        with z.open(loader) as src, (output / WEB_UBOOT).open('xb') as dest:
            shutil.copyfileobj(src, dest)
    for path in (image, archive):
        shutil.copyfile(path, output / path.name)
    # Keep the two native builds parallel. Pin the validated image inside the
    # release ZIP only after checking the original Windows artifact and seal.
    final = output / ASSISTANT
    with final.open('rb') as stream:
        if boot_bundle.digest(stream) != zip_sha:
            raise ValueError('Assistant staging copy changed')
    pin = (image_sha + '\n').encode('ascii')
    with ZipFile(final, 'a') as z:
        z.writestr('boot/firmware.sha256', pin)
    with ZipFile(final) as z:
        if z.read('boot/firmware.sha256') != pin or z.testzip() is not None:
            raise ValueError('Invalid release assistant')
    with final.open('rb') as stream:
        zip_sha = boot_bundle.digest(stream)
    # Bind the standalone copy to the sealed member, not a new hash of the copy.
    expected = {IMAGE: image_sha, ASSISTANT: zip_sha, WEB_UBOOT: hashes[loader]}
    (output / 'SHA256SUMS').write_text(''.join(f'{sha}  {name}\n' for name, sha in expected.items()))
    entries = collect(output)
    digests = {e['name']: e['digest'] for e in entries}
    if any(digests[name] != 'sha256:' + sha for name, sha in expected.items()):
        raise ValueError('Staging copy differs from native outputs')
    proof = dict(version=1, images=entries)
    (output / 'accepted-images.json').write_text(json.dumps(proof, sort_keys=True) + '\n')


if __name__ == '__main__':
    stage(Path('inputs'), Path('firmware'), os.environ['IMAGE_SHA'], os.environ['ZIP_SHA'], os.environ['BOOT_SHA'])