#!/bin/bash
set -euo pipefail

# Refresh the ImmortalWrt FullCone patch for firewall4 3722eadc.
# Native context now applies; retain the guarded probe and restricted-zone fallback.
FW4_RECIPE=$DK_OPENWRT/package/network/config/firewall4
FW4_TARGET="$FW4_RECIPE/patches/001-firewall4-add-support-for-fullcone-nat.patch"
FW4_PATCH="$DK_PROFILE/firewall4-fullcone.patch"
if [[ ! -f $FW4_PATCH || ! -s $FW4_PATCH || -L $FW4_PATCH ]]; then
    echo 'ERROR: missing, empty or linked FullCone refresh' >&2
    exit 1
fi
if [[ ! -f $FW4_TARGET || -L $FW4_TARGET ]] ||
   ! grep -Fxq 'PKG_SOURCE_VERSION:=3722eadc088c3ab81389596ca9796112b436583a' "$FW4_RECIPE/Makefile" ||
   ! grep -Fxq 'PKG_MIRROR_HASH:=a95c6cfe419c7d4e22bda5608aa6e46c67dadc9c7096879702d614cc498759d0' "$FW4_RECIPE/Makefile" ||
   [[ $(sha256sum "$FW4_TARGET") != "ce720c5a15bcbf200b8706307c268157a550144d33424acf3680cd092aeb0111  $FW4_TARGET" ]]; then
    echo 'ERROR: unreviewed firewall4 source; check FullCone refresh and upstream absorption' >&2
    exit 1
fi
cp -f "$FW4_PATCH" "$FW4_TARGET"
# End firewall4 patch refresh.
