"""Add the YYH layout hint before native tar creation, fwtool metadata and signing."""
from pathlib import Path


board_line = 'echo "BOARD=${board}" > "${tmpdir}/sysupgrade-${board}/CONTROL"'
layout = """if [ "$board" = askey_sbe1v1k ]; then
    echo 'SBE1V1K_LAYOUT=mainline' >> "${tmpdir}/sysupgrade-${board}/CONTROL" || exit 1
fi"""


def apply(script):
    text = script.read_text()
    anchor = '\n' + board_line + '\n'
    if text.count(anchor) != 1 or 'SBE1V1K_LAYOUT' in text:
        raise ValueError('Review upstream sysupgrade CONTROL generation')
    script.write_text(text.replace(anchor, anchor + layout + '\n'))


if __name__ == '__main__':
    apply(Path('scripts/sysupgrade-tar.sh'))
