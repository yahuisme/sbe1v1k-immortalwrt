#!/usr/bin/env bash
# Run from a Linux build host. Only the two raw FITs go in boot/.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?Usage: bash build.sh NEW_OUTPUT_DIRECTORY}
mkdir "$out"
out=$(cd "$out" && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$out/boot" "$out/licenses" "$work/src"
licenses=$out/licenses
first=$out/boot/rtq7300t_boot_auto_upgrade_fw.img
second=$out/boot/sbe1v1k-chainloader.itb
rev=2e22419e8f7e52fed4103543c659ed2947851448
archive=$licenses/http-uboot-source.tar.gz
cp "$here"/{build.sh,README.md,launcher-MIT.txt,boot.cmd,auto.its,upstream.sha256} "$licenses/"
if [[ -f $here/http-uboot-source.tar.gz ]]; then
    cp "$here/http-uboot-source.tar.gz" "$archive"
else
    curl -q -fsSL --retry 2 --max-time 180 --proto '=https' --proto-redir '=https' \
        --max-filesize 47566597 "https://codeload.github.com/YYH2913/http-uboot/tar.gz/$rev" -o "$archive"
fi
printf '%s  %s\n' de4f17b488e35461f6220b09f92e61268f721c5d867a68472daf5dff1531e6e9 "$archive" | sha256sum -c -
cd "$work/src"
tar -xzf "$archive" --strip-components=1 --no-same-owner
cp Licenses/gpl-2.0.txt "$licenses/http-uboot-GPL-2.0.txt"
# Refuse upstream drift before replacing any file. Ship the same inputs for offline builds.
sha256sum --strict --check "$licenses/upstream.sha256"
while read -r _ file || [[ -n $file ]]; do
    src=$here/files/$file
    [[ -s $src && -f $src && ! -L $src ]] || { echo "Invalid overlay: $file" >&2; exit 1; }
    install -Dm644 "$src" "$licenses/files/$file"
    cp "$licenses/files/$file" "$file"
done < "$licenses/upstream.sha256"
# Content-Length may be the last header. Include its CRLF, not the body.
patch -s -f -F0 lib/lwip/lwip/src/apps/http/httpd.c <<'PATCH'
@@ -1866,3 +1866,3 @@
       char *scontent_len_end = lwip_strnstr(content_len_num, CRLF,
-                                            LWIP_MIN((size_t)(crlfcrlf - content_len_num),
+                                            LWIP_MIN((size_t)(crlfcrlf - content_len_num + 2),
                                                      (size_t)(HTTP_HDR_CONTENT_LEN_DIGIT_MAX_LEN + 8)));
PATCH
python3 lib/lwip/httpd/makefsdata.py
export CROSS_COMPILE=aarch64-linux-gnu-
make sbe1v1k_chainloader_defconfig
make -j"$(nproc)"
bash board/qualcomm/sbe1v1k-chainloader-fit/build-chainloader-fit.sh --payload u-boot.bin --outdir fit
cp fit/sbe1v1k-chainloader.itb "$second"
# A format identifier for in-place updates, not a signature. Tag once before sealing.
fdtput -t s "$second" / sbe1v1k,update yahuisme,sbe1v1k-web-uboot-v1
fdtput -t s "$second" / sbe1v1k,layout expanded-v1
(cd "$licenses" && mkimage -f auto.its "$first")

# Validate the FITs that will actually be served, including the compiled HTML.
python3 - "$first" "$second" "$licenses" <<'PY'
import hashlib
from pathlib import Path
import subprocess
import sys

first, second, src = map(Path, sys.argv[1:])


def expect(ok, label):
    if not ok:
        raise ValueError('Invalid boot asset: ' + label)


def prop(path, node, key, fmt='s'):
    return subprocess.check_output(['fdtget', '-t', fmt, path, node, key], text=True).strip()


def check(path, names, algo, arch):
    nodes = subprocess.check_output(['fdtget', '-l', path, '/images'], text=True).split()
    expect(nodes == list(names), 'image order')
    for i, (name, (kind, data)) in enumerate(names.items()):
        node = '/images/' + name
        expect(prop(path, node, 'type') == kind and prop(path, node, 'arch') == arch and
               prop(path, node, 'compression') == 'none', name)
        tmp = Path(name + '.extracted')
        subprocess.run(['dumpimage', '-T', 'flat_dt', '-p', str(i), '-o', tmp, path], check=True)
        expect(data and tmp.read_bytes() == data, name + ' data')
        h = node + '/hash-1'
        stored = bytes(int(v, 16) for v in prop(path, h, 'value', 'bx').split())
        expect(prop(path, h, 'algo') == algo and stored == hashlib.new(algo, data).digest(), name + ' hash')


cmd = (src / 'boot.cmd').read_bytes()
expect(cmd == b'setenv serverip 172.16.252.252\ntftpboot 0x80000000 initramfs.itb && bootm 0x80000000\n', 'RAM boot')
check(first, {'RTQ7300T': ('firmware', b'\0'), 'script': ('script', cmd)}, 'sha256', 'arm')
payload = Path('u-boot.bin').read_bytes()
html = (src / 'files/lib/lwip/httpd/htdocs/index.html').read_bytes()
# Verify the compiled network settings independently of the HTML address.
code = payload.replace(html, b'')
for marker in (b'Reset: hold during green blink (5s)', b'bootdelay=3\0',
               b'button_cmd_0_name=reset\0', b'button_cmd_0=http_recovery\0'):
    expect(marker in code, 'Reset window: ' + marker.decode())
for address in (b'172.16.252.1', b'255.255.0.0', b'172.16.252.252', b'172.16.255.255'):
    expect(address + b'\0' in code, 'recovery network: ' + address.decode())
expect('SBE1V1K 恢复中心'.encode() in html and b'172.16.252.1' in html and html in payload, 'recovery page')
expect(second.stat().st_size <= 4 << 20, 'rsvd_2 capacity')
expect(prop(second, '/', 'sbe1v1k,update') == 'yahuisme,sbe1v1k-web-uboot-v1' and
       b'yahuisme,sbe1v1k-web-uboot-v1\0' in second.read_bytes()[:4096], 'web update format')
expect(prop(second, '/', 'sbe1v1k,layout') == 'expanded-v1' and
       b'expanded-v1\0' in second.read_bytes()[:4096], 'expanded layout support')
check(second, {
    'fdt-1': ('flat_dt', Path('fit/sbe1v1k-chainloader-control.dtb').read_bytes()),
    'kernel-1': ('kernel', Path('fit/sbe1v1k-chainloader-shim.bin').read_bytes()),
    'uboot-1': ('firmware', payload),
}, 'sha1', 'arm64')
for node, address in [('kernel-1', '4a188000'), ('uboot-1', '4a240000')]:
    for key in ('load', 'entry'):
        expect(prop(second, '/images/' + node, key, 'x') == address, node + ' ' + key)
expect(prop(second, '/', 'description') == 'SBE1V1K stock-bootm compatible chainloader FIT' and
       prop(second, '/images/kernel-1', 'os') == 'linux' and
       prop(second, '/configurations', 'default') == 'conf-1' and
       prop(second, '/configurations/conf-1', 'kernel') == 'kernel-1' and
       prop(second, '/configurations/conf-1', 'fdt') == 'fdt-1', 'FIT configuration')
PY
