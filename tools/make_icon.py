#!/usr/bin/env python3
"""Generate src/Queqiao.ico (the application icon).

    python tools/make_icon.py            # writes src/Queqiao.ico next to the sources
    python tools/make_icon.py <out.ico>  # writes elsewhere

The mark is a bridge arc joining two ends on a dark rounded square: the two
machines (A and B) and the tunnel between them. Everything is drawn at 4x and
downscaled, so the small sizes stay smooth. Needs only Pillow.
"""
import os
import sys

from PIL import Image, ImageDraw

BG = (27, 37, 54, 255)        # sidebar navy
ARC = (91, 141, 240, 255)     # bridge
LEFT = (245, 185, 64, 255)    # A machine (isolated side): amber
RIGHT = (61, 220, 151, 255)   # B machine (exit side): green
SIZES = [16, 24, 32, 48, 64, 128, 256]
SCALE = 4                     # supersampling factor


def draw(size):
    """Render the icon at `size` x `size` logical pixels (returned at 4x)."""
    s = size * SCALE
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = s * 0.22
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    # geometry in fractions of the side
    base_y = 0.70
    left_x, right_x = 0.25, 0.75
    stroke = max(1, int(s * 0.085))
    dot = max(1, int(s * 0.085))

    # bridge: a wide arc between the two ends
    box = [s * left_x, s * 0.20, s * right_x, s * (2 * base_y - 0.20)]
    d.arc(box, start=180, end=360, fill=ARC, width=stroke)
    # short verticals dropping from the arc to the ends, so it reads as a bridge
    for x in (s * left_x, s * right_x):
        d.line([(x, s * base_y - s * 0.10), (x, s * base_y)], fill=ARC, width=stroke)

    for x, color in ((s * left_x, LEFT), (s * right_x, RIGHT)):
        d.ellipse([x - dot, s * base_y - dot, x + dot, s * base_y + dot], fill=color)

    return img.resize((size, size), Image.LANCZOS)


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    out = sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, "..", "src", "Queqiao.ico")
    frames = [draw(n) for n in SIZES]
    frames[-1].save(out, format="ICO", sizes=[(n, n) for n in SIZES], append_images=frames[:-1])
    print("wrote", os.path.normpath(out))


if __name__ == "__main__":
    main()
