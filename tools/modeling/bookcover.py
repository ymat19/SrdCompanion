"""読書で持つ本の表紙と中のページのテクスチャ。本のメッシュ（ページをめくる骨がある）は 3D箱のものを使い、
絵だけを、本棚の本（shelf.py）と同じ 7 色の布張りに描く。面の位置は、メッシュの UV から読んだ値（左上が原点）。
UV は、どの面も上下と左右が逆（180 度）なので、小枝と行は逆向きに描く。"""
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
from pictures import noise, paint, soft

SIZE = 1024
CLOTHS = {"Navy": "#33394a", "Slate": "#6b7a90", "Cream": "#ddd3bd", "Rust": "#8d5842", "Sage": "#5f6f5c", "Tan": "#a98d6a", "Gray": "#a9a69e"}
COVER = (0.312, 0.520)
PANELS = [(0.347, 0.564, 0.569, 0.967), (0.758, 0.564, 0.983, 0.967)]
SPINE = (0.617, 0.712)
TEXTS = [(0.330, 0.060, 0.600, 0.440), (0.690, 0.065, 0.965, 0.445), (0.040, 0.600, 0.295, 0.960)]
GUTTERS = [(0.630, 0.025, 0.475), (0.666, 0.030, 0.480), (0.319, 0.577, 0.980)]

directory = sys.argv[-1]
os.makedirs(directory, exist_ok=True)
rng = np.random.default_rng(8)
y, x = (np.mgrid[0:SIZE, 0:SIZE] + 0.5) / SIZE
grain = noise((SIZE, SIZE), 120, rng) * 2 - 1
wash = noise((SIZE, SIZE), 9, rng) * 2 - 1
is_cover = (x > COVER[0]) & (y > COVER[1])
flat = grain * 0


def frame(x0, y0, x1, y1, half):
    """四角い線。"""
    d = np.maximum(np.maximum(x0 - x, x - x1), np.maximum(y0 - y, y - y1))
    return soft(np.abs(d) - half, 0.0012)


def sprig(cx, cy, height):
    """表紙の中央の、葉を対に付けた小枝。"""
    mask = soft(np.abs(x - cx) - 0.0011, 0.0012) * (np.abs(y - cy) < height / 2)
    for k in range(6):
        t = k / 5
        at, length = cy - height * (0.32 - 0.72 * t), height * (0.30 - 0.12 * t)
        for side in ((-1, 1) if k < 5 else (0,)):
            angle = np.radians(90 + side * 48)
            u = (x - cx) * np.cos(angle) + (y - at) * np.sin(angle)
            v = -(x - cx) * np.sin(angle) + (y - at) * np.cos(angle)
            half = length * 0.22 * np.sin(np.pi * np.clip(u / length, 0, 1) ** 0.85)
            mask = np.maximum(mask, soft(np.abs(v) - half, 0.0012) * (u > 0) * (u < length))
    return mask


gilt = np.zeros_like(x)
for x0, y0, x1, y1 in PANELS:
    gilt = np.maximum(gilt, frame(x0 + 0.018, y0 + 0.018, x1 - 0.018, y1 - 0.018, 0.0012))
    gilt = np.maximum(gilt, frame(x0 + 0.024, y0 + 0.024, x1 - 0.024, y1 - 0.024, 0.0005))
    gilt = np.maximum(gilt, sprig((x0 + x1) / 2, (y0 + y1) / 2, 0.13))
for band in (0.625, 0.638, 0.893, 0.906):
    gilt = np.maximum(gilt, soft(np.abs(y - band) - 0.0013, 0.0012) * (x > SPINE[0]) * (x < SPINE[1]))

paper = np.ones((SIZE, SIZE, 3)) * np.array([0.918, 0.886, 0.812]) + 0.012 * wash[..., None]
for gutter, y0, y1 in GUTTERS:
    inside = (y > y0 - 0.02) & (y < y1 + 0.02)
    paper *= 1 - (0.30 * np.exp(-np.abs(x - gutter) / 0.018) * inside)[..., None]
# 文字は読めない大きさなので、語の長さの線を行に並べる。段落の終わりの行は短くする。
ink = np.zeros_like(x)
for x0, y0, x1, y1 in TEXTS:
    lines = 24
    for line in range(lines):
        if line in (7, 16):
            continue
        at, end = y0 + (y1 - y0) * line / (lines - 1), x0 + (x1 - x0) * (0.55 if line in (6, 15, 23) else 1.0)
        start = x0 + (0.014 if line in (0, 8, 17) else 0)
        while start < end - 0.006:
            stop = min(end, start + rng.uniform(0.010, 0.036))
            ink = np.maximum(ink, soft(np.abs(y - (y0 + y1 - at)) - 0.0019, 0.0016) * (x < x0 + x1 - start) * (x > x0 + x1 - stop))
            start = stop + 0.0055
paper = paint(paper, ink * (0.72 + 0.28 * grain), "#6d655c", flat)

for name, color in CLOTHS.items():
    base = np.array([int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)])
    cloth = np.ones((SIZE, SIZE, 3)) * base * (1 + 0.045 * wash + 0.035 * grain)[..., None]
    cloth = paint(cloth, gilt, "#5c4a36" if name in ("Cream", "Tan", "Gray") else "#c9ab74", grain)
    albedo = np.where(is_cover[..., None], cloth, paper)
    image = kit.bpy.data.images.new(name, SIZE, SIZE, alpha=True)
    image.alpha_mode = "CHANNEL_PACKED"
    kit._save(image, np.dstack([np.clip(albedo, 0, 1), np.ones((SIZE, SIZE))])[::-1].astype(np.float32), f"{directory}/BookCover_{name}_Albedo.png")

# 平織りの凹凸は、表紙にだけ付ける。
threads = 190
over = (np.floor(x * threads) + np.floor(y * threads)) % 2 == 0
warp, weft = np.abs(np.sin(np.pi * x * threads)), np.abs(np.sin(np.pi * y * threads))
height = np.where(over, warp, weft) * is_cover * (1 - gilt)
dx, dy = np.roll(height, 1, 1) - np.roll(height, -1, 1), np.roll(height, -1, 0) - np.roll(height, 1, 0)
normal = np.dstack([dx * 0.35, dy * 0.35, np.ones_like(dx)])
normal = normal / np.linalg.norm(normal, axis=2, keepdims=True) * 0.5 + 0.5
image = kit.bpy.data.images.new("Normal", SIZE, SIZE, alpha=True)
image.colorspace_settings.name, image.alpha_mode = "Non-Color", "CHANNEL_PACKED"
kit._save(image, np.dstack([normal, np.ones_like(x)])[::-1].astype(np.float32), f"{directory}/BookCover_Normal.png")
print("[kit] BookCover: 表紙", len(CLOTHS))
