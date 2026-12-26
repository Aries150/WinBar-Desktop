"""Draws WinBar's app icon (WinBar.ico + a 512 px preview PNG).

A sky-blue squircle with WinBar's two bars: the slim top bar and the frosted
bottom dock with a few app tiles and running dots. Small sizes get a simpler
drawing so they stay readable.

    python tools/make_icon.py
"""
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parent.parent
SS = 4  # supersampling factor


def gradient(size, top, bottom):
    """Vertical gradient from `top` to `bottom` (RGB tuples)."""
    g = Image.linear_gradient("L").resize((size, size))
    a = Image.new("RGB", (size, size), top)
    b = Image.new("RGB", (size, size), bottom)
    return Image.composite(b, a, g)


def draw(px):
    s = px * SS
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    simple = px <= 32
    m = round(s * (0.04 if simple else 0.06))          # outer margin
    box = (m, m, s - m, s - m)
    w = s - 2 * m
    r = round(w * 0.225)

    # Squircle with a sky gradient and a soft light rim.
    mask = Image.new("L", (s, s), 0)
    ImageDraw.Draw(mask).rounded_rectangle(box, r, fill=255)
    bg = gradient(s, (0x62, 0xB4, 0xFF), (0x35, 0x48, 0xD6)).convert("RGBA")
    # A faint glow low in the middle, like light on the horizon.
    glow = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    ImageDraw.Draw(glow).ellipse((m - w * 0.2, m + w * 0.35, s - m + w * 0.2, s + w * 0.4), fill=(0xB8, 0xC8, 0xFF, 55))
    glow = glow.filter(ImageFilter.GaussianBlur(w * 0.12))
    bg = Image.alpha_composite(bg, glow)
    img.paste(bg, (0, 0), mask)
    if not simple:
        rim = Image.new("RGBA", (s, s), (0, 0, 0, 0))
        ImageDraw.Draw(rim).rounded_rectangle(box, r, outline=(255, 255, 255, 70), width=max(1, round(w * 0.012)))
        img = Image.alpha_composite(img, rim)

    def layer(paint, blur=0):
        """Draws on a separate layer and blends it in (drawing RGBA straight onto the image replaces pixels)."""
        nonlocal img
        lay = Image.new("RGBA", (s, s), (0, 0, 0, 0))
        paint(ImageDraw.Draw(lay))
        if blur:
            lay = lay.filter(ImageFilter.GaussianBlur(blur))
        img = Image.alpha_composite(img, lay)

    def frac(x, y):
        return m + w * x, m + w * y

    # Top bar: a slim frosted pill.
    tb = (*frac(0.2, 0.14), *frac(0.8, 0.14 + (0.09 if simple else 0.07)))
    layer(lambda d: d.rounded_rectangle(tb, radius=(tb[3] - tb[1]) / 2, fill=(255, 255, 255, 240 if simple else 225)))
    d = ImageDraw.Draw(img)
    if not simple:
        # Status bits on the top bar: a clock-ish dash and two dots.
        cy = (tb[1] + tb[3]) / 2
        hh = (tb[3] - tb[1]) * 0.22
        d.rounded_rectangle((frac(0.27, 0)[0], cy - hh, frac(0.42, 0)[0], cy + hh), radius=hh, fill=(0x3A, 0x3D, 0xC8, 200))
        for x in (0.66, 0.72):
            cx = frac(x, 0)[0]
            d.ellipse((cx - hh * 1.3, cy - hh * 1.3, cx + hh * 1.3, cy + hh * 1.3), fill=(0x3A, 0x3D, 0xC8, 200))

    # Bottom dock: frosted glass pill.
    if simple:
        dk = (*frac(0.12, 0.62), *frac(0.88, 0.86))
        layer(lambda d: d.rounded_rectangle(dk, radius=(dk[3] - dk[1]) * 0.32, fill=(255, 255, 255, 240)))
        return img.resize((px, px), Image.LANCZOS)

    dk = (*frac(0.1, 0.6), *frac(0.9, 0.86))
    dh = dk[3] - dk[1]
    layer(lambda d: d.rounded_rectangle((dk[0], dk[1] + dh * 0.08, dk[2], dk[3] + dh * 0.08), radius=dh * 0.32, fill=(10, 10, 60, 90)), blur=dh * 0.12)
    layer(lambda d: d.rounded_rectangle(dk, radius=dh * 0.32, fill=(255, 255, 255, 80), outline=(255, 255, 255, 200), width=max(1, round(w * 0.012))))
    d = ImageDraw.Draw(img)

    # App tiles in the dock, with running dots under some of them.
    colors = [(0xFF, 0x6B, 0x5B), (0xFF, 0xC1, 0x3D), (0x3D, 0xD6, 0x8C), (0x4C, 0xC2, 0xFF)]
    n = len(colors)
    tile = dh * 0.56
    gap = (dk[2] - dk[0] - n * tile) / (n + 1)
    ty = dk[1] + dh * 0.14
    for i, c in enumerate(colors):
        tx = dk[0] + gap + i * (tile + gap)
        d.rounded_rectangle((tx, ty, tx + tile, ty + tile), radius=tile * 0.26, fill=(*c, 255))
        if i in (0, 2, 3):
            cx, cy, rr = tx + tile / 2, ty + tile + dh * 0.12, dh * 0.045
            d.ellipse((cx - rr, cy - rr, cx + rr, cy + rr), fill=(255, 255, 255, 240))
    return img.resize((px, px), Image.LANCZOS)


def main():
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    frames = [draw(p) for p in sizes]
    ico = ROOT / "WinBar.ico"
    frames[-1].save(ico, format="ICO", sizes=[(p, p) for p in sizes], append_images=frames[:-1])
    preview = ROOT / "screenshots"
    preview.mkdir(exist_ok=True)
    draw(512).save(preview / "icon-preview.png")
    print("wrote", ico)


if __name__ == "__main__":
    main()
