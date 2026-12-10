"""Cut the marble bust out of its dark background and build icon PNGs.
usage: python assets/make-icons.py <source.png> <out_dir> [threshold]
"""
import sys, os
import numpy as np
from PIL import Image, ImageDraw, ImageFilter

src, out = sys.argv[1], sys.argv[2]
thr = int(sys.argv[3]) if len(sys.argv) > 3 else 110
os.makedirs(out, exist_ok=True)

im = Image.open(src).convert("RGB")
w, h = im.size
L = np.asarray(im.convert("L")).astype(np.float32)

# 1. bright pixels are candidate marble
core = Image.fromarray(((L > thr) * 255).astype(np.uint8)).copy()

# 2. keep only the component connected to the bust's centre
seed = (int(w * 0.52), int(h * 0.55))
assert core.getpixel(seed) == 255, "seed not on bust; adjust"
ImageDraw.floodfill(core, seed, 128)
comp = (np.asarray(core) == 128)
print("component frac", comp.mean())

# 3. fill interior holes (shadowed crevices): flood the outside from a corner
m = Image.fromarray((comp * 255).astype(np.uint8)).copy()
ImageDraw.floodfill(m, (0, 0), 77)
solid = np.asarray(m) != 77

# 4. soft edge: slight blur of the solid mask, plus a brightness ramp at the rim
# opening removes thin slivers (e.g. the stand's ring) without touching the bust
opened = Image.fromarray((solid * 255).astype(np.uint8)).filter(ImageFilter.MinFilter(7)).filter(ImageFilter.MaxFilter(7))
solid = (np.asarray(opened) > 127) & solid
mask = Image.fromarray((solid * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(1.2))
alpha = np.asarray(mask).astype(np.float32) / 255.0
ramp = np.clip((L - (thr - 40)) / 40.0, 0, 1)
edge = (alpha > 0) & (alpha < 1)
alpha = np.where(edge, np.minimum(alpha, np.maximum(ramp, alpha * 0.6)), alpha)

rgba = np.dstack([np.asarray(im), (alpha * 255).astype(np.uint8)])
cut = Image.fromarray(rgba, "RGBA")
bbox = cut.getbbox()
cut = cut.crop(bbox)
cut.save(os.path.join(out, "bust-cutout.png"))
print("bbox", bbox, "size", cut.size)

def square(img, pad=0.06, anchor_bottom=False):
    cw, ch = img.size
    side = int(max(cw, ch) * (1 + 2 * pad))
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    x = (side - cw) // 2
    y = side - ch - int(side * pad * 0.5) if anchor_bottom else (side - ch) // 2
    canvas.paste(img, (x, y), img)
    return canvas

def shrink(img, size):
    # step down for cleaner small icons, then a light sharpen
    s = img
    while s.size[0] > size * 2:
        s = s.resize((s.size[0] // 2, s.size[1] // 2), Image.LANCZOS)
    s = s.resize((size, size), Image.LANCZOS)
    return s.filter(ImageFilter.UnsharpMask(radius=0.6, percent=60, threshold=1))

full = square(cut, pad=0.05, anchor_bottom=True)
full.save(os.path.join(out, "bust-square.png"))
shrink(full, 80).save(os.path.join(out, "big-80.png"))
shrink(full, 32).save(os.path.join(out, "small-32-full.png"))

# head-only crop for the 32px icon: top ~58% of the cutout
cw, ch = cut.size
head = cut.crop((0, 0, cw, int(ch * 0.62)))
head = head.crop(head.getbbox())
hsq = square(head, pad=0.03)
hsq.save(os.path.join(out, "head-square.png"))
shrink(hsq, 32).save(os.path.join(out, "small-32-head.png"))
shrink(hsq, 80).save(os.path.join(out, "big-80-head.png"))
print("done")

# dark outline so white marble stays visible on light UI at 32px (the chosen small icon)
def outlined(img, color=(60, 50, 45)):
    a = img.split()[3]
    ring = a.filter(ImageFilter.MaxFilter(3))
    base = Image.new("RGBA", img.size, color + (0,))
    base.putalpha(ring.point(lambda v: int(v * 0.85)))
    base.alpha_composite(img)
    return base

outlined(Image.open(os.path.join(out, "small-32-head.png")).convert("RGBA")).save(os.path.join(out, "small-32-head-outline.png"))
# chosen: big-80.png -> assets/icon-big-80.png, small-32-head-outline.png -> assets/icon-small-32.png; tile #7A2E1C
