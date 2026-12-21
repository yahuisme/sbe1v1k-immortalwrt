#!/bin/bash
# SPDX-License-Identifier: MIT
# Adapted from yahuisme/mx4200-immortalwrt scripts/packages.sh.
set -euo pipefail

cd "$1"
test -d package
url=https://github.com/yahuisme/packages.git
rm -f .custom-revisions.tsv
stage=$(mktemp -d -t sbe1v1k-packages.XXXXXXXX)
trap 'rm -rf -- "$stage"' EXIT
git clone --depth=1 --single-branch --branch main "$url" "$stage/packages"
revision=$(git -C "$stage/packages" rev-parse --verify HEAD)
[[ "$revision" =~ ^[0-9a-f]{40}$ ]]

recipes=(luci-app-homeproxy sing-box-tiny luci-app-sbe1v1k-fancontrol luci-app-wifi7)
for name in "${recipes[@]}"; do
    test -s "$stage/packages/$name/Makefile" || { echo "ERROR: missing $name/Makefile" >&2; exit 1; }
done
# The official sing-box recipe defines both providers. Keep the backing feeds intact.
if [[ -e package/sing-box || -L package/sing-box ]]; then
    echo "Unexpected package/sing-box recipe" >&2
    exit 1
fi
if [ -d package/feeds ]; then
    for name in sing-box "${recipes[@]}"; do
        find package/feeds -type l -name "$name" -delete
    done
fi
for name in "${recipes[@]}"; do
    rm -rf -- "package/$name"
    cp -a -- "$stage/packages/$name" "package/$name"
done
# Force the native metadata scan to see the imported providers.
rm -rf tmp/info
rm -f tmp/.packageinfo
printf 'yahuisme/packages\t%s\t%s\n' "$url" "$revision" > .custom-revisions.tsv
printf 'Custom packages source: %s\n' "$revision"
