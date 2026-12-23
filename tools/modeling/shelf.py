"""背の低い本棚（Shelf）と、その上の壁に付ける棚（WallShelf）。サイドテーブルと同じオークで、寝室の色の本、箱、器を並べる。

どちらを作るかは、環境変数 MODELING_NAME で選ぶ。1 つの棚にしないのは、壁ぎわにベッドを出す間、枕の高さより下だけを動かすため。
"""
import math
import os
import random
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette
from books import book

NAME = os.environ.get("MODELING_NAME", "Shelf")
WIDTH, DEPTH, BOARD = 0.70, 0.27, 0.020
# 脚の高さと、板の下面の高さ（下から順に）。
FOOT, LEVELS = {"Shelf": (0.14, [0.14, 0.41, 0.68]), "WallShelf": (0.0, [0.0, 0.26])}[NAME]
HEIGHT = LEVELS[-1] + BOARD

kit.reset()
random.seed(4)
grain, upright = palette.oak("x"), palette.oak("z")
kit.box("Back", (WIDTH - 0.02, 0.008, HEIGHT - FOOT - 0.01), palette.white_wood(), at=(0, DEPTH / 2 - 0.006, FOOT + 0.005), bevel=0)
for side in (-1, 1):
    kit.box("Side", (BOARD, DEPTH, HEIGHT - FOOT), upright, at=(side * (WIDTH - BOARD) / 2, 0, FOOT), bevel=0.002)
for z in LEVELS:
    kit.box("Board", (WIDTH - 2 * BOARD + 0.001, DEPTH - 0.012, BOARD), grain, at=(0, 0.002, z), bevel=0.0015)

paper = kit.material("Paper", "#e9e1cd", "#d3c7ab", rough=0.9, pattern="wood", scale=40, stretch=(30, 0.3, 0.3))
cloths = [kit.material(f"Cloth{i}", light, dark, rough=0.9, pattern="weave", scale=900, bump=0.3) for i, (light, dark) in
          enumerate([("#33394a", "#282d3b"), ("#6b7a90", "#59687e"), ("#ddd3bd", "#c9bea5"), ("#8d5842", "#784835"), ("#5f6f5c", "#4e5d4c"), ("#a98d6a", "#957a59"), ("#b9b6ae", "#a6a39b")])]
brass, cream = palette.brass(), palette.cream_linen()


def standing(x, z, count):
    """背を手前（-Y）に向けて立てた本を、x から右へ並べる。次の本を置ける x を返す。"""
    last = None
    for _ in range(count):
        thick, tall, deep = random.uniform(0.018, 0.038), random.uniform(0.185, 0.232), random.uniform(0.135, 0.165)
        cloth = random.choice([c for c in cloths if c is not last])
        last = cloth
        center, front = x + thick / 2, -DEPTH / 2 + 0.030 + random.uniform(0, 0.012)
        kit.box("Pages", (thick - 0.005, deep - 0.006, tall - 0.007), paper, at=(center, front + deep / 2 + 0.002, z + 0.003), bevel=0)
        for side in (-1, 1):
            kit.box("Cover", (0.0026, deep, tall), cloth, at=(center + side * (thick / 2 - 0.0013), front + deep / 2, z), bevel=0.0006, segments=1)
        kit.box("Spine", (thick, 0.005, tall), cloth, at=(center, front, z), bevel=0.0018, segments=2)
        if random.random() < 0.7:
            trim = brass if cloth not in (cloths[2], cloths[6]) else cloths[0]
            for h in (0.80, 0.86):
                kit.box("Band", (thick * 0.98, 0.0008, 0.0035), trim, at=(center, front - 0.0027, z + tall * h), bevel=0)
        x += thick + random.uniform(0.0004, 0.0016)
    return x


low, *upper = (z + BOARD + 0.0004 for z in LEVELS[:-1])
if NAME == "Shelf":
    for x in (-1, 1):
        for y in (-1, 1):
            a, b = (x * (WIDTH / 2 - 0.06), y * (DEPTH / 2 - 0.05), FOOT), (x * (WIDTH / 2 - 0.035), y * (DEPTH / 2 - 0.025), 0)
            kit.tube("Leg", [a, b], [0.016, 0.010], upright, sides=14)
    # 下の段: 布の箱を 2 つ。
    for x, cloth in ((-0.165, palette.slate_linen()), (0.165, cream)):
        kit.box("Bin", (0.300, 0.225, 0.200), cloth, at=(x, -0.004, low), bevel=0.010, segments=3)
        kit.box("Lid", (0.310, 0.233, 0.045), cloth, at=(x, -0.004, low + 0.180), bevel=0.008, segments=3)
        kit.box("Tag", (0.075, 0.0016, 0.030), brass, at=(x, -0.1175, low + 0.100), bevel=0.0006)
        kit.box("Note", (0.063, 0.0010, 0.020), paper, at=(x, -0.1186, low + 0.105), bevel=0)
    # 上の段: 本と、寝かせた本に載せた器。
    middle = upper[0]
    standing(-0.318, middle, 11)
    for thick, w, d, yaw, i, z in ((0.026, 0.150, 0.205, 2, 1, 0), (0.022, 0.140, 0.195, -5, 5, 0.0262)):
        book(w, d, thick, cloths[i], (0.205, -0.010, middle + z), yaw + 90)
    glaze = kit.material("Bowl", "#e4ddcf", "#8d8474", rough=0.32, pattern="speckle", scale=380)
    bowl = [(0, 0.004), (0.022, 0.004), (0.024, 0), (0.028, 0), (0.044, 0.018), (0.058, 0.042), (0.060, 0.050), (0.0575, 0.050), (0.050, 0.030), (0.030, 0.012), (0, 0.010)]
    kit.lathe("Bowl", bowl, glaze, 40, at=(0.205, -0.010, middle + 0.0484))
else:
    # 本と花瓶と、ろうそく。
    vase = kit.material("Vase", "#66738a", "#525e74", rough=0.4, pattern="noise", scale=40)
    kit.lathe("Vase", [(0, 0), (0.030, 0), (0.046, 0.030), (0.050, 0.062), (0.040, 0.098), (0.019, 0.128), (0.017, 0.150), (0.022, 0.164), (0.019, 0.164), (0.013, 0.150), (0, 0.140)], vase, 40, at=(-0.255, -0.005, low), smooth=70)
    standing(-0.180, low, 9)
    kit.lathe("Candle", [(0, 0.052), (0.030, 0.052), (0.033, 0.055), (0.035, 0.050), (0.035, 0.004), (0.032, 0), (0, 0)], cloths[6], 32, at=(0.260, -0.030, low))
os.environ["MODELING_YAW"] = "25"
kit.export(NAME, sys.argv[-1], 1024, ao=0.45)
