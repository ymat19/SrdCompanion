"""飲み物の缶に巻くラベル（レモンサワー。元の缶もビールで、オーナーはこの動作を「酒を飲む」と呼んでいる）。飲み口を開ける動作はブレンドシェイプなので、VRSuya の缶は残し、側面だけを覆う。
原点は缶の中心。VRSuya の缶は、半径 0.0325、高さ 0.170。"""
import math
import os
import sys

import numpy as np
from mathutils import Matrix

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
from pictures import noise, paint, soft

H, W = 640, 800


def text(string, center_x, center_y, height):
    """文字を、絵の座標（高さが 1）の濃さの配列にする。"""
    curve = kit.bpy.data.curves.new("Text", "FONT")
    curve.body, curve.align_x, curve.size = string, "CENTER", 1.0
    obj = kit.bpy.data.objects.new("Text", curve)
    data = obj.to_mesh()
    data.calc_loop_triangles()
    points = np.array([v.co[:2] for v in data.vertices])
    low, high = points.min(0), points.max(0)
    points = (points - (low + high) / 2) * height / (high[1] - low[1])
    y, x = (np.mgrid[0:H, 0:W] + 0.5) / H
    mask = np.zeros((H, W))
    for triangle in data.loop_triangles:
        (ax, ay), (bx, by), (cx, cy) = [(center_x + points[i][0], center_y - points[i][1]) for i in triangle.vertices]
        area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(area) < 1e-12:
            continue
        u = ((bx - ax) * (y - ay) - (by - ay) * (x - ax)) / area
        v = ((x - ax) * (cy - ay) - (y - ay) * (cx - ax)) / area
        mask[(u >= 0) & (v >= 0) & (u + v <= 1)] = 1
    kit.bpy.data.objects.remove(obj)
    return mask


def lemon(canvas, cx, cy, r, grain):
    y, x = (np.mgrid[0:H, 0:W] + 0.5) / H
    d, a = np.hypot(x - cx, y - cy), np.arctan2(y - cy, x - cx)
    canvas = paint(canvas, soft(d - r, 0.004), "#e3b84f", grain)
    canvas = paint(canvas, soft(d - r * 0.90, 0.004), "#f6efd9", grain)
    wedge = np.abs((a / (2 * math.pi) * 9) % 1 - 0.5) * 2
    inside = soft(d - r * 0.80, 0.004) * soft(r * 0.10 - d, 0.004) * soft((wedge - 0.86) * d, 0.006)
    return paint(canvas, inside, "#efcb66", grain)


kit.reset()
rng = np.random.default_rng(2)
y, x = (np.mgrid[0:H, 0:W] + 0.5) / H
grain = noise((H, W), 90, rng) * 2 - 1
canvas = np.ones((H, W, 3)) * np.array([0.925, 0.898, 0.835])
wave = 0.70 + 0.022 * np.sin(x / (W / H) * 2 * math.pi * 3)
canvas = paint(canvas, soft(wave - y, 0.004), "#66738a", grain)
canvas = paint(canvas, soft(wave + 0.045 - y, 0.004), "#4c5a72", grain)
canvas = paint(canvas, soft(np.abs(y - 0.045) - 0.012, 0.004), "#66738a", grain)
for side in (0.25, 0.75):
    cx = side * W / H
    canvas = lemon(canvas, cx, 0.47, 0.135, grain)
    canvas = paint(canvas, text("LEMON SOUR", cx, 0.205, 0.043), "#4c5a72", grain * 0)
    canvas = paint(canvas, text("ALC. 5%", cx, 0.280, 0.026), "#4c5a72", grain * 0)
    canvas = paint(canvas, text("500 ml", cx, 0.88, 0.030), "#ece5d5", grain * 0)
quad = kit.picture("Label", canvas, 0.1, 0.1, Matrix(), rough=0.32)
mat = quad.data.materials[0]
kit.bpy.data.objects.remove(quad)
# 側面と、上下のすぼまった所。缶の面から 0.4 mm 浮かせる。
profile = [(0.0320, -0.0800), (0.0329, -0.0788), (0.0329, 0.0712), (0.0325, 0.0732), (0.0295, 0.0785)]
SIDES = 48
data = kit.bpy.data.meshes.new("Label")
vertices = [(r * math.cos(2 * math.pi * i / SIDES), r * math.sin(2 * math.pi * i / SIDES), z) for r, z in profile for i in range(SIDES)]
faces = [(k * SIDES + i, k * SIDES + (i + 1) % SIDES, (k + 1) * SIDES + (i + 1) % SIDES, (k + 1) * SIDES + i) for k in range(len(profile) - 1) for i in range(SIDES)]
data.from_pydata(vertices, [], faces)
layer = data.uv_layers.new(name="Picture")
low, high = profile[0][1], profile[-1][1]
for n, polygon in enumerate(data.polygons):
    i, k = n % SIDES, n // SIDES
    for loop, (di, dk) in zip(polygon.loop_indices, ((0, 0), (1, 0), (1, 1), (0, 1))):
        layer.data[loop].uv = ((i + di) / SIDES, (profile[k + dk][1] - low) / (high - low))
data.materials.append(mat)
data.shade_smooth()
kit.bpy.context.scene.collection.objects.link(kit.bpy.data.objects.new("Label", data))
os.environ["MODELING_YAW"] = "0"
kit.export("CanLabel", sys.argv[-1], 1024, ao=0.0)
