"""Validate toolchain member graphs before extraction."""
from contextlib import contextmanager
import gzip
import os
from pathlib import Path
import stat
import tarfile


@contextmanager
def gzip_headers(archive):
    with gzip.GzipFile(archive, 'rb') as stream:
        with tarfile.open(fileobj=stream, mode='r:') as tf:
            yield tf
        # Tar may stop before the gzip trailer; finish verifying CRC and length.
        while stream.read(1024 * 1024):
            pass


def _check_script(root, target, name):
    if any(p.is_symlink() for p in (target, *target.parents)):
        raise ValueError('linked prerequisite script/ancestor: ' + name)
    if any(not p.is_dir() or stat.S_IMODE(p.stat().st_mode) & 0o7022
           for p in (root, root / 'scripts')):
        raise ValueError('unsafe prerequisite script ancestor: ' + name)
    if (not target.is_file() or not target.stat().st_size
            or not os.access(target, os.X_OK) or target.stat().st_mode & 0o7022):
        raise ValueError('unsafe/empty/nonexecutable prerequisite script: ' + name)


def _link_target(name, entry, root, allowed):
    target = Path(entry.linkname)
    if entry.islnk():
        resolved = Path(os.path.normpath(root / target))
        if not resolved.is_relative_to(root) or not allowed(resolved.relative_to(root).as_posix()):
            raise ValueError('archive hardlink escapes host pair: ' + name)
        return resolved
    # tools/rust installs both names as relative links to one keyed script.
    if (name in ('staging_dir/host/bin/rust-cc-wrapper', 'staging_dir/host/bin/rust-cxx-wrapper')
            and entry.linkname == '../../../scripts/rust-cc-wrapper.sh'):
        target = root / 'scripts/rust-cc-wrapper.sh'
        _check_script(root, target, name)
        return target
    if target.is_absolute():
        target = Path(os.path.normpath(target))
        if target.is_relative_to(root):
            if not allowed(target.relative_to(root).as_posix()):
                # Official prereq links only: scripts/ is already hashed with its
                # permissions by the toolchain key. Never admit arbitrary TOPDIR links.
                script = {'staging_dir/host/bin/xxd': 'scripts/xxdi.pl',
                          'staging_dir/host/bin/ldconfig': 'scripts/noop.sh'}.get(name)
                # Native autoreconf supplies this input to host build trees.
                if (name.startswith('build_dir/host/')
                        and len(Path(name).parts) >= 4
                        and Path(name).name == 'config.rpath'):
                    script = 'scripts/config.rpath'
                if script is None or entry.linkname != str(root / script):
                    raise ValueError('archive link escapes host pair: ' + name)
                _check_script(root, target, name)
            return target
        # Prerequisite compiler/tools links may intentionally reference builder OS files.
        # They are never dereferenced into the archive and are accepted only in the
        # audited system locations; the complete builder fingerprint remains in key().
        if not any(target == Path(prefix) or target.is_relative_to(prefix)
                   for prefix in (Path('/usr/bin'), Path('/bin'), Path('/usr/lib'))):
            raise ValueError('archive system link escapes builder locations: ' + name)
        if not target.exists():
            raise ValueError('archive system link target missing: ' + name)
        resolved = target.resolve(strict=True)
        if not any(resolved == Path(prefix) or resolved.is_relative_to(prefix)
                   for prefix in (Path('/usr/bin'), Path('/bin'), Path('/usr/lib'), Path('/lib'))):
            raise ValueError('archive system link chain escapes builder locations: ' + name)
        if '/bin/' in ('/' + name) and (not resolved.is_file() or not os.access(resolved, os.X_OK)):
            raise ValueError('archive system tool link is not executable: ' + name)
        return target
    resolved = Path(os.path.normpath(root / Path(name).parent / target))
    if not resolved.is_relative_to(root) or not allowed(resolved.relative_to(root).as_posix()):
        raise ValueError('archive link escapes host pair: ' + name)
    return resolved


def _link_chain(target, members, root, seen, allowed):
    while target.is_relative_to(root):
        relative = target.relative_to(root).as_posix()
        item = members.get(relative)
        if not item or not (item.issym() or item.islnk()):
            return
        if relative in seen:
            raise ValueError('archive link cycle')
        seen.add(relative)
        target = _link_target(relative, item, root, allowed)


def validate(headers, root, allowed):
    members = {}
    with headers as tf:
        for entry in tf:
            name = entry.name.rstrip('/')
            if (not allowed(name)
                    or any(part in ('', '.', '..') for part in name.split('/'))
                    or name in members):
                raise ValueError('unsafe/duplicate archive path: ' + name)
            if not (entry.isdir() or entry.isfile() or entry.issym() or entry.islnk()):
                raise ValueError('special archive member: ' + name)
            if entry.mode & 0o7000:
                raise ValueError('privileged archive mode: ' + name)
            members[name] = entry
    for name, entry in members.items():
        # Header validation already requires canonical slash-separated paths.
        parent = name.rpartition('/')[0]
        while parent:
            existing = members.get(parent)
            if existing and not existing.isdir():
                raise ValueError('archive writes through a link/non-directory')
            parent = parent.rpartition('/')[0]
        if entry.issym() or entry.islnk():
            # Do not collapse '..' over an archive symlink: lexical normalization
            # alone can conceal an OS-resolved escape through an intermediate link.
            raw_target = Path(entry.linkname)
            if raw_target.is_absolute() and raw_target.is_relative_to(root):
                raw_target = raw_target.relative_to(root)
            elif not raw_target.is_absolute():
                raw_target = (Path(name).parent if entry.issym() else Path('.')) / raw_target
            if not raw_target.is_absolute():
                prefix = Path('.')
                for part in raw_target.parts[:-1]:
                    prefix = Path(os.path.normpath(prefix / part))
                    linked = members.get(prefix.as_posix())
                    if linked and (linked.issym() or linked.islnk()):
                        raise ValueError('archive link target traverses another link')
            target = _link_target(name, entry, root, allowed)
            _link_chain(target, members, root, {name}, allowed)
            if entry.islnk() and (target.relative_to(root).as_posix() not in members
                                  or not members[target.relative_to(root).as_posix()].isfile()):
                raise ValueError('invalid archive hardlink')
    return members
