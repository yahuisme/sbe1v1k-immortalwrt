#!/bin/bash
# SPDX-License-Identifier: MIT
# Adapted from yahuisme/mx4200-immortalwrt scripts/packages.sh.
set -euo pipefail

curl_patch=$(realpath "$(dirname "$0")/curl-variant-deps.patch")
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
# As on W1700K, don't build the fixed GnuTLS dependencies for OpenSSL curl.
if ! git apply --reverse --check --quiet "$curl_patch"; then
    git apply "$curl_patch"
fi
# Remove only the links for the recipes replaced below.
if [[ -e package/sing-box || -L package/sing-box ]]; then
    echo "Unexpected package/sing-box recipe" >&2
    exit 1
fi
if [ -d package/feeds ]; then
    matches=(-name sing-box)
    for name in "${recipes[@]}"; do
        matches+=(-o -name "$name")
    done
    find package/feeds -type l \( "${matches[@]}" \) -delete
fi
for name in "${recipes[@]}"; do
    rm -rf -- "package/$name"
    cp -a -- "$stage/packages/$name" "package/$name"
done
# Force the native metadata scan to see the imported providers.
rm -f tmp/info/.*packageinfo* tmp/.packageinfo
printf 'yahuisme/packages\t%s\t%s\n' "$url" "$revision" > .custom-revisions.tsv
printf 'Custom packages source: %s\n' "$revision"
