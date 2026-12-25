"""ほうき。オークの柄、スレートブルーの糸で編んだホウキモロコシの穂。穂の先が Z = 0、柄は +Z、穂の幅は X。"""
import math
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

LENGTH = 1.12

kit.reset()
straw = kit.material("Straw", "#cfae72", "#8f6d3b", rough=0.9, pattern="wood", scale=60, stretch=(3, 3, 0.06), bump=0.6)
thread = kit.material("Thread", "#66738a", "#4d596f", rough=0.8, pattern="noise", scale=300)
steps = [i / 12 for i in range(13)]
kit.tube("Shaft", [(0, 0, 0.27 + (LENGTH - 0.27) * t) for t in steps], [0.0108 - 0.0014 * abs(2 * t - 1) ** 3 for t in steps], palette.oak("z"), sides=16)
kit.lathe("Cap", [(0.0095, LENGTH - 0.001), (0.0085, LENGTH + 0.005), (0, LENGTH + 0.007)], thread, 16)
# 穂は、束ねた細い束を並べる。先は束ごとに長さを変えて、切りそろえた 1 枚の板に見えないようにする。
rng = np.random.default_rng(4)
for row, depth in enumerate((-0.010, 0.0, 0.010)):
    for i in range(15):
        side = (i + 0.5 * (row % 2) - 7) / 7.5
        tip = (0.118 * side + rng.normal(0, 0.002), depth * 1.7 + rng.normal(0, 0.002), rng.uniform(0, 0.012))
        top = (0.022 * side, depth * 0.8, 0.300)
        shoulder = (0.052 * side, depth * 1.4, 0.215)
        points = [tuple((1 - t) ** 2 * a + 2 * t * (1 - t) * b + t * t * c for a, b, c in zip(top, shoulder, tip)) for t in [k / 6 for k in range(7)]]
        kit.tube("Straw", points, [0.0045, 0.006, 0.0075, 0.0085, 0.009, 0.0088, 0.006], straw, sides=6, flat=0.75)
for z, width in ((0.205, 0.052), (0.190, 0.056), (0.175, 0.060)):
    ring = [(width * math.cos(2 * math.pi * i / 28), 0.0245 * math.sin(2 * math.pi * i / 28), z) for i in range(29)]
    kit.tube("Stitch", ring, 0.0028, thread, sides=6, caps=False)
kit.tube("Binding", [(0, 0, 0.262 + 0.052 * t) for t in steps], [0.0265 - 0.010 * t for t in steps], thread, sides=20)
kit.export("Broom", sys.argv[-1], 512)
