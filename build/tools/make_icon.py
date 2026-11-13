"""Generates TeleSimple's app icon: a charcoal squircle with a geometric 't' monogram
whose foot sweeps into a speech-bubble tail, plus a restrained green status dot."""
import sys
from PIL import Image, ImageDraw

BG = (22, 24, 27, 255)
FG = (244, 243, 239, 255)
GREEN = (46, 175, 111, 255)

def cap(d, x, y, r, fill):
    d.ellipse([x - r, y - r, x + r, y + r], fill=fill)

def render(size):
    S = 1024
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([40, 40, S - 40, S - 40], radius=230, fill=BG)
    w, r = 124, 62
    sx, top, bend = 470, 280, 610       # stem x, top, start of curve
    cx, cy, rad = sx + 140, bend, 140   # curve centre and radius
    d.line([(sx, top), (sx, bend)], fill=FG, width=w)
    cap(d, sx, top, r, FG)
    outer = rad + w / 2
    d.arc([cx - outer, cy - outer, cx + outer, cy + outer], start=90, end=180, fill=FG, width=w)
    foot_y = cy + rad
    d.line([(cx, foot_y), (cx + 90, foot_y)], fill=FG, width=w)
    cap(d, cx + 90, foot_y, r, FG)
    d.line([(320, 430), (700, 430)], fill=FG, width=118)
    cap(d, 320, 430, 59, FG)
    cap(d, 700, 430, 59, FG)
    cap(d, 768, 262, 66, GREEN)
    return img.resize((size, size), Image.LANCZOS)

out_ico, out_png = sys.argv[1], sys.argv[2]
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
render(256).save(out_ico, format="ICO", sizes=[(s, s) for s in sizes])
render(512).save(out_png)
