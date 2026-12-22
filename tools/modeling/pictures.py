"""壁の絵。寝室の色で描いた風景（山と月）と、葉の絵。オークの額と、生成りのマット。環境変数 MODELING_NAME で 1 枚を選ぶ。"""
import os
import sys

import numpy as np
from mathutils import Matrix

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette


def rgb(color):
    return np.array([int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)])


def paint(canvas, mask, color, grain):
    """mask（0〜1）の所を color で塗る。紙の目が出るよう、濃さを grain で揺らす。"""
    cover = np.clip(mask * (0.90 + 0.10 * grain), 0, 1)[..., None]
    return canvas * (1 - cover) + rgb(color) * cover


def soft(distance, edge):
    return np.clip(0.5 - distance / edge, 0, 1)


def noise(shape, cells, rng):
    """格子の乱数をなめらかにつないだ模様。"""
    h, w = shape
    grid = rng.random((cells + 2, cells + 2))
    y, x = np.mgrid[0:h, 0:w]
    y, x = y * cells / h, x * cells / w
    i, j = y.astype(int), x.astype(int)
    u, v = (t * t * (3 - 2 * t) for t in (y - i, x - j))
    return (grid[i, j] * (1 - v) + grid[i, j + 1] * v) * (1 - u) + (grid[i + 1, j] * (1 - v) + grid[i + 1, j + 1] * v) * u


def landscape(h, w):
    rng = np.random.default_rng(5)
    y, x = np.mgrid[0:h, 0:w] / h
    grain = noise((h, w), 90, rng) * 2 - 1
    wash = noise((h, w), 5, rng)
    canvas = np.ones((h, w, 3)) * rgb("#eee6d5") - 0.05 * wash[..., None]
    canvas = paint(canvas, soft(np.hypot(x - 0.50, y - 0.27) - 0.105, 0.004), "#c98a63", grain)
    ridges = [(0.47, 0.10, 3, "#b9c2cc"), (0.57, 0.12, 4, "#8797ab"), (0.69, 0.10, 3, "#5d6d86"), (0.82, 0.07, 5, "#3b465b")]
    for base, height, waves, color in ridges:
        line = base + height * (noise((1, w), waves, rng)[0] - 0.5) * 2 + 0.012 * (noise((1, w), waves * 7, rng)[0] - 0.5)
        fade = 1 - 0.35 * np.clip((y - line) / 0.16, 0, 1)
        canvas = paint(canvas, soft(line - y, 0.004) * fade, color, grain)
    return canvas


def leaves(h, w):
    rng = np.random.default_rng(9)
    y, x = np.mgrid[0:h, 0:w] / h
    grain = noise((h, w), 90, rng) * 2 - 1
    canvas = np.ones((h, w, 3)) * rgb("#eee6d5") - 0.05 * noise((h, w), 5, rng)[..., None]
    canvas = paint(canvas, soft(np.hypot(x - 0.42, y - 0.40) - 0.20, 0.004), "#dcc3a4", grain)
    spine = lambda t: (0.33 + 0.10 * np.sin(1.5 * t), 0.90 - 0.76 * t)
    for t in np.linspace(0, 1, 160):
        cx, cy = spine(t)
        canvas = paint(canvas, soft(np.hypot(x - cx, y - cy) - 0.0032, 0.003), "#4c5b4c", grain * 0)
    for k in range(9):
        t = 0.20 + 0.80 * k / 8
        cx, cy = spine(t)
        for side in ((-1, 1) if k < 8 else (0.05,)):
            angle = np.radians(-90 + side * (62 - 30 * t))
            length = 0.20 * (1 - 0.42 * t)
            u = (x - cx) * np.cos(angle) + (y - cy) * np.sin(angle)
            v = -(x - cx) * np.sin(angle) + (y - cy) * np.cos(angle)
            s = np.clip(u / length, 0, 1)
            half = length * 0.21 * np.sin(np.pi * s ** 0.8)
            inside = soft(np.abs(v) - half, 0.004) * (u > 0) * (u < length)
            canvas = paint(canvas, inside, "#6f8568" if (k + (side > 0)) % 2 else "#566b58", grain)
            canvas = paint(canvas, soft(np.abs(v) - 0.0012, 0.0015) * (u > 0) * (u < length * 0.92), "#dfe0cb", grain * 0)
    return canvas


if __name__ == "__main__":
    name = os.environ.get("MODELING_NAME", "PictureMountain")
    width, height, border = (0.40, 0.52, 0.052)
    kit.reset()
    # 絵は手前（-Y）を向く。原点は、壁に付ける裏面の中心。
    face = Matrix.Rotation(np.pi / 2, 4, "X")
    inner_w, inner_h = width - 0.036, height - 0.036
    mat_board = kit.material("Mat", "#f2ede1", "#e9e3d4", rough=0.95, pattern="noise", scale=300)
    kit.box("Back", (width - 0.01, 0.006, height - 0.01), palette.oak("x"), at=(0, -0.003, -height / 2 + 0.005), bevel=0)
    kit.box("Board", (inner_w + 0.004, 0.003, inner_h + 0.004), mat_board, at=(0, -0.0105, -inner_h / 2 - 0.002), bevel=0)
    art_w, art_h = inner_w - 2 * border, inner_h - 2 * border
    art = {"PictureMountain": landscape, "PictureLeaf": leaves}[name](512, int(512 * art_w / art_h))
    kit.picture("Art", art, art_w, art_h, Matrix.Translation((0, -0.0126, 0)) @ face, rough=0.9)
    for side in (-1, 1):
        kit.box("Stile", (0.018, 0.022, height), palette.oak("z"), at=(side * (width / 2 - 0.009), -0.011, -height / 2), bevel=0.0015)
        kit.box("Rail", (width - 0.036, 0.0215, 0.018), palette.oak("x"), at=(0, -0.011, side * (height / 2 - 0.009) - 0.009), bevel=0.0015)
    os.environ["MODELING_YAW"] = "20"
    kit.export(name, sys.argv[-1], 1024, ao=0.4)
