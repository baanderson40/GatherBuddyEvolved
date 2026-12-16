#!/usr/bin/env python3
"""Bakes the white glyph and logo PNGs used by the native Navigation window.

Usage: Bake-NavIcons.py <FontAwesomeFreeSolid.otf> [output directory]

The font is Dalamud's UiBuilder.IconFont (Font Awesome Free Solid, SIL OFL 1.1; icons CC BY 4.0).
Glyphs are white on transparent so native nodes can tint them with the Material scheme colours.
Add a codepoint below when a navigation page starts using a new FontAwesomeIcon.
"""
import sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

GLYPHS = {
    "f4d8": "Seedling", "f578": "Fish", "f6c4": "CloudSun", "f5a0": "MapMarkedAlt", "f544": "Robot",
    "f0f3": "Bell", "f5fd": "LayerGroup", "f0ca": "ListUl", "f02d": "Book", "f080": "ChartBar",
    "f53f": "Palette", "f1de": "SlidersH", "f188": "Bug", "f2d0": "WindowMaximize", "f14e": "Compass",
}
CANVAS = 48
GLYPH_SIZE = 36
LOGO_SIZE = 80
LOGO_CORNER_FRACTION = 0.047


def main() -> None:
    font_path = Path(sys.argv[1])
    out = Path(sys.argv[2] if len(sys.argv) > 2 else Path(__file__).parent.parent / "GatherBuddy/RebornUI/Images/Nav")
    out.mkdir(parents=True, exist_ok=True)
    font = ImageFont.truetype(str(font_path), GLYPH_SIZE)
    for code, name in GLYPHS.items():
        image = Image.new("RGBA", (CANVAS, CANVAS), (255, 255, 255, 0))
        draw = ImageDraw.Draw(image)
        text = chr(int(code, 16))
        if font.getmask(text).getbbox() is None:
            raise SystemExit(f"{name} (U+{code}) is missing from the font")
        draw.text((CANVAS / 2, CANVAS / 2), text, font=font, fill=(255, 255, 255, 255), anchor="mm")
        image.save(out / f"icon_{code}.png")
    scale = 4
    logo = Image.open(Path(__file__).parent.parent / "images/icon.png").convert("RGBA").resize((LOGO_SIZE * scale,) * 2, Image.LANCZOS)
    mask = Image.new("L", logo.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, logo.width - 1, logo.height - 1), LOGO_SIZE * LOGO_CORNER_FRACTION * scale, fill=255)
    logo.putalpha(Image.composite(logo.getchannel("A"), Image.new("L", logo.size, 0), mask))
    logo.resize((LOGO_SIZE, LOGO_SIZE), Image.LANCZOS).save(out / "logo.png")


if __name__ == "__main__":
    main()
