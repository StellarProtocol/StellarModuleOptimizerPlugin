"""Draws the Module Optimizer's flat white UI glyphs, one pixel-hinted PNG per size (house icon rule: never one master
scaled down, thin strokes go soft grey). Output: Resources/glyphs/<name>-<px>.png, embedded by the csproj.

  modopt   the header glyph: the launcher icon's drawing (Resources/modopt-icon.png, 128 px) re-drawn on the 24-unit
           grid: a pointy-top hexagon outline (r 9.5, stroke 1.6) around two stacked up-chevrons (stroke 1.7). Shown at
           24 units in the 40-unit accent tile, so it is drawn at 18 / 24 / 36 / 48 px (UI scale 0.75 / 1 / 1.5 / 2)
           plus 16 / 32 / 64 for other scales. The 128 px launcher icon is NOT regenerated.
  check    the "Equipped" / DONE check mark: drawn at the FULL size of the 14-unit green dot it sits on (ink in the
           middle, M6.5 12.5 L10.2 16 L17.5 8.5 on 24 units, stroke 3.0). White; the plugin tints it dark with
           ImageElement.Tint so it reads on the theme's Success green. 11 / 14 / 21 / 28 px (UI scale 0.75 / 1 / 1.5 /
           2) plus 16.

Hinting: every coordinate is scaled to the target size and snapped so stroke EDGES land on whole pixels (even stroke
widths centre on pixel corners, odd ones on pixel centres), then drawn 8x supersampled and box-reduced, which gives
exact per-pixel coverage (anti-aliased curves and diagonals, no crispEdges). Adapted from
StellarAccountSwitcherPlugin tools/make-glyphs.py. Run from anywhere (Python from conda):
    python tools/make-glyphs.py
"""
import math
import os

from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "Resources", "glyphs")
SS = 8  # supersample factor
WHITE = (255, 255, 255, 255)

MODOPT_SIZES = [16, 18, 24, 32, 36, 48, 64]
CHECK_SIZES = [11, 14, 16, 21, 28]


def stroke_px(size, units):
    """Stroke width in whole target pixels for `units` on the 24-unit grid (never below 2 at <=32 px: a 1 px white
    stroke reads grey). math.floor(v + 0.5), not round(): Python's round() is banker's rounding (KB SDL)."""
    w = math.floor(units * size / 24.0 + 0.5)
    return max(2 if size <= 32 else 1, w)


class Pen:
    def __init__(self, size, stroke):
        self.size = size
        self.k = size / 24.0
        self.stroke = stroke
        self.img = Image.new("RGBA", (size * SS, size * SS), (255, 255, 255, 0))
        self.d = ImageDraw.Draw(self.img)

    def snap(self, v):
        """Unit coordinate -> target px, snapped so an even stroke centres on a pixel corner, odd on a centre."""
        px = v * self.k
        if self.stroke % 2 == 0:
            return math.floor(px + 0.5)
        return math.floor(px) + 0.5

    def line(self, pts, closed=False):
        p = [(self.snap(x) * SS, self.snap(y) * SS) for x, y in pts]
        if closed:
            p = p + [p[0]]
        w = self.stroke * SS
        self.d.line(p, fill=WHITE, width=w, joint="curve")
        r = w / 2.0
        for x, y in p:   # round caps + joins
            self.d.ellipse([x - r, y - r, x + r, y + r], fill=WHITE)

    def save(self, path):
        self.img.resize((self.size, self.size), Image.BOX).save(path)


def modopt(size):
    pen = Pen(size, stroke_px(size, 1.6))
    r = 9.5
    hexagon = [(12 + r * math.cos(math.radians(a)), 12 + r * math.sin(math.radians(a)))
               for a in (-90, -30, 30, 90, 150, 210)]
    pen.line(hexagon, closed=True)
    chev = Pen(size, stroke_px(size, 1.7))
    chev.img = pen.img
    chev.d = pen.d
    if size < 24:
        # Simplified small size: the two chevrons are only ~2.5 px apart below 24 px and merge into a blob, so draw
        # one centred chevron instead (house rule: small sizes simplified).
        chev.line([(8.2, 14.4), (12, 10.6), (15.8, 14.4)])
    else:
        chev.line([(8.2, 12.9), (12, 9.1), (15.8, 12.9)])
        chev.line([(8.2, 16.4), (12, 12.6), (15.8, 16.4)])
    return pen


def check(size):
    pen = Pen(size, stroke_px(size, 3.0))
    pen.line([(6.5, 12.5), (10.2, 16), (17.5, 8.5)])
    return pen


def main():
    os.makedirs(OUT, exist_ok=True)
    for s in MODOPT_SIZES:
        modopt(s).save(os.path.join(OUT, f"modopt-{s}.png"))
    for s in CHECK_SIZES:
        check(s).save(os.path.join(OUT, f"check-{s}.png"))
    print("wrote", len(MODOPT_SIZES) + len(CHECK_SIZES), "glyphs to", os.path.normpath(OUT))


if __name__ == "__main__":
    main()
