#!/usr/bin/env python3
r"""Generates CidIcons.ttf.

The page of the plugin in Meerkat shows its icons as glyphs of a font of its own: the icon font of
Meerkat holds only the glyphs Meerkat uses itself, and a plugin brings any other as an
AvaloniaResource. This script builds that font from the MIT licensed Fluent UI System Icons, from
the same package and version, scaled the same way, as the generator of Meerkat's own font, so that
the icons of the page look like those of Meerkat. Each icon gets a code point of the private use
area from U+E000 upward; src/ConsiderItDone.Meerkat/ViewModels/Icons.cs names them for the views.

Usage (from the root of the repository), on Windows in cmd:
    python -m venv %TEMP%\iconfont && %TEMP%\iconfont\Scripts\pip install fonttools==4.69.1
    %TEMP%\iconfont\Scripts\python tools\IconFont\generate.py            # downloads the icons
    %TEMP%\iconfont\Scripts\python tools\IconFont\generate.py --tarball svg-icons-1.1.347.tgz
on Linux and macOS:
    python3 -m venv /tmp/iconfont && /tmp/iconfont/bin/pip install fonttools==4.69.1
    /tmp/iconfont/bin/python tools/IconFont/generate.py            # downloads the icons
    /tmp/iconfont/bin/python tools/IconFont/generate.py --tarball svg-icons-1.1.347.tgz

fonttools 4.69.1 needs Python 3.10 or later. On Python 3.9, fonttools==4.60.2, the last release
for it, writes the same file.

To add an icon, add a line to ICONS and a constant to Icons.cs, run the script and commit what it
wrote.
"""

import argparse
import base64
import hashlib
import io
import pathlib
import tarfile
import urllib.request
import xml.etree.ElementTree as ElementTree

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.boundsPen import BoundsPen
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.svgLib.path import parse_path

PACKAGE_VERSION = "1.1.347"
PACKAGE_URL = f"https://registry.npmjs.org/@fluentui/svg-icons/-/svg-icons-{PACKAGE_VERSION}.tgz"
PACKAGE_INTEGRITY = "PnSrUSMa46PUIYtGoKLRrsWvfe5NtDRb4plCoAdggVGyimT36rqOiNWSa3tsAtWY2rS+Z2XD43sjqAZYgMREJg=="

# code point: (name in Icons.cs, SVG in Fluent UI System Icons)
ICONS = {
    0xE000: ("Check", "checkmark_16_regular"),
    0xE001: ("Cross", "dismiss_16_regular"),
    0xE002: ("Dash", "subtract_16_regular"),
    0xE003: ("Wait", "more_horizontal_16_regular"),
    0xE004: ("Flask", "beaker_16_regular"),
    0xE005: ("Review", "chat_16_regular"),
    0xE006: ("PullRequest", "branch_request_16_regular"),
    0xE007: ("Branch", "branch_16_regular"),
    0xE008: ("Back", "arrow_left_16_regular"),
    0xE009: ("Send", "send_16_filled"),
    0xE00A: ("History", "history_16_regular"),
    0xE00B: ("CheckCircle", "checkmark_circle_16_regular"),
    0xE00C: ("Search", "search_16_regular"),
    0xE00D: ("Code", "code_16_regular"),
    0xE00E: ("Doc", "document_text_16_regular"),
    0xE00F: ("Question", "question_circle_16_regular"),
    0xE010: ("Alert", "important_16_regular"),
    0xE011: ("Stop", "stop_16_regular"),
    0xE012: ("Folder", "folder_16_regular"),
    0xE013: ("ChevronRight", "chevron_right_16_regular"),
    0xE014: ("ChevronDown", "chevron_down_16_regular"),
    0xE015: ("Spinner", "spinner_ios_16_regular"),
    0xE016: ("Dot", "circle_16_filled"),
    0xE017: ("Ring", "circle_16_regular"),
    0xE018: ("RadioOn", "radio_button_16_filled"),
    # The package has no double check mark.
    0xE019: ("DoubleCheck", "checkmark_16_regular"),
    0xE01A: ("Warning", "warning_16_regular"),
    0xE01B: ("Attach", "attach_16_regular"),
}

FAMILY = "Consider It Done Icons"
UNITS_PER_EM = 2048
# As in the font of Meerkat: Fluent's icons keep a margin inside their view box. Each icon is
# enlarged around the middle of its view box until its longer side takes FILL of the em, but by no
# more than MAX_SCALE, so that the strokes of all icons stay about equally heavy.
FILL = 0.94
MAX_SCALE = 1.3

HERE = pathlib.Path(__file__).resolve().parent
OUTPUT = HERE.parent.parent / "src" / "ConsiderItDone.Meerkat" / "Assets" / "Fonts"

LICENSE_TEXT = f"""CidIcons.ttf is built from Fluent UI System Icons (npm @fluentui/svg-icons {PACKAGE_VERSION}),
https://github.com/microsoft/fluentui-system-icons, by tools/IconFont/generate.py.
The icons are scaled and mapped to other code points; they are otherwise unchanged.

MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
"""


def load_package(tarball):
    if tarball:
        data = pathlib.Path(tarball).read_bytes()
    else:
        with urllib.request.urlopen(PACKAGE_URL, timeout=120) as response:
            data = response.read()
    if base64.b64encode(hashlib.sha512(data).digest()).decode() != PACKAGE_INTEGRITY:
        raise SystemExit("The icon package does not have the expected checksum.")
    # Members are read into memory; nothing of the archive is unpacked to disk.
    return tarfile.open(fileobj=io.BytesIO(data), mode="r:gz")


def read_icon(package, name):
    """Returns the size of the view box and the path data of an icon."""
    root = ElementTree.fromstring(package.extractfile(f"package/icons/{name}.svg").read())
    left, top, width, height = (float(value) for value in root.get("viewBox").split())
    if left or top or width != height:
        raise SystemExit(f"{name}: unexpected view box")
    paths = []
    for element in root.iter():
        tag = element.tag.rsplit("}", 1)[-1]
        if tag == "path":
            if element.get("fill-rule") == "evenodd" or element.get("transform"):
                raise SystemExit(f"{name}: uses a feature this script does not handle")
            paths.append(element.get("d"))
        elif tag != "svg":
            raise SystemExit(f"{name}: unexpected element {tag}")
    return width, paths


def draw(paths, pen):
    for data in paths:
        parse_path(data, pen)


def build_glyph(size, paths):
    bounds = BoundsPen(None)
    draw(paths, bounds)
    x_min, y_min, x_max, y_max = bounds.bounds
    longer_side = max(x_max - x_min, y_max - y_min)
    # Never enlarge so far that the drawing, which need not be centred, would leave the em square.
    reach = max(size / 2 - x_min, x_max - size / 2, size / 2 - y_min, y_max - size / 2)
    scale = max(1.0, min(MAX_SCALE, FILL * size / longer_side, size / 2 / reach))
    unit = UNITS_PER_EM / size * scale
    middle = UNITS_PER_EM / 2
    # SVG counts y downwards, fonts upwards; the middle of the view box lands in the middle of the em.
    transform = (unit, 0, 0, -unit, middle - unit * size / 2, middle + unit * size / 2)
    glyph = TTGlyphPen(None)
    draw(paths, TransformPen(Cu2QuPen(glyph, max_err=1.0, reverse_direction=True), transform))
    return glyph.glyph()


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--tarball", help=f"a local copy of {PACKAGE_URL}")
    arguments = parser.parse_args()

    package = load_package(arguments.tarball)
    names = [".notdef", "space"] + [f"uni{code:04X}" for code in ICONS]
    glyphs = {".notdef": TTGlyphPen(None).glyph(), "space": TTGlyphPen(None).glyph()}
    for code, (_, icon) in ICONS.items():
        glyphs[f"uni{code:04X}"] = build_glyph(*read_icon(package, icon))

    font = FontBuilder(UNITS_PER_EM, isTTF=True)
    font.setupGlyphOrder(names)
    font.setupCharacterMap({0x20: "space", **{code: f"uni{code:04X}" for code in ICONS}})
    font.setupGlyf(glyphs)
    glyf = font.font["glyf"]
    font.setupHorizontalMetrics({name: (UNITS_PER_EM, getattr(glyf[name], "xMin", 0)) for name in names})
    # As in the font of Meerkat: the line is exactly as high as the font size and sits on the
    # baseline, so an icon in a box as wide and as high as its font size fills it, centred.
    font.setupHorizontalHeader(ascent=UNITS_PER_EM, descent=0, lineGap=0)
    font.setupNameTable({"familyName": FAMILY, "styleName": "Regular", "psName": "CidIcons-Regular",
                         "licenseDescription": "MIT, see CidIcons.LICENSE.txt"})
    font.setupOS2(version=4, sTypoAscender=UNITS_PER_EM, sTypoDescender=0, sTypoLineGap=0,
                  usWinAscent=UNITS_PER_EM, usWinDescent=0, fsSelection=(1 << 6) | (1 << 7))
    font.setupPost()
    # Fixed dates, so that the same input gives the same file.
    font.updateHead(created=3_800_000_000, modified=3_800_000_000)
    font.font.recalcTimestamp = False

    OUTPUT.mkdir(parents=True, exist_ok=True)
    font.save(OUTPUT / "CidIcons.ttf")
    (OUTPUT / "CidIcons.LICENSE.txt").write_text(LICENSE_TEXT, encoding="utf-8")
    # The table of the font, for people: which code point is which icon.
    table = "".join(f"{code:04X}\t{name}\t{icon}\n" for code, (name, icon) in ICONS.items())
    (OUTPUT / "CidIcons.codepoints.txt").write_text(table, encoding="utf-8")
    print(f"{OUTPUT / 'CidIcons.ttf'}: {len(ICONS)} icons")


if __name__ == "__main__":
    main()
