"""ドリップ用の細身のケトル。片手で注げる大きさ。生成りのほうろう、オークの取っ手とつまみ、細い注ぎ口。注ぎ口は +X、取っ手は -X。"""
import math
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

kit.reset()
enamel = kit.material("Enamel", "#ece6d8", "#ddd5c4", rough=0.22, pattern="noise", scale=30)
steel = kit.material("Steel", "#b9b6b0", rough=0.3, metal=0.9)
wood = palette.walnut("z")
kit.lathe("Body", [(0, 0), (0.031, 0), (0.0335, 0.003), (0.034, 0.010), (0.032, 0.045), (0.028, 0.074), (0.026, 0.081)], enamel, 48)
kit.lathe("Rim", [(0.026, 0.081), (0.0272, 0.083), (0.0265, 0.085), (0.024, 0.085)], steel, 48)
kit.lathe("Lid", [(0.024, 0.084), (0.022, 0.088), (0.012, 0.092), (0, 0.093)], enamel, 40)
kit.lathe("Knob", [(0.003, 0.092), (0.004, 0.097), (0.007, 0.100), (0.0075, 0.105), (0.005, 0.108), (0, 0.109)], wood, 24)
spout = [(0.029, 0, 0.016), (0.042, 0, 0.015), (0.054, 0, 0.022), (0.058, 0, 0.038), (0.059, 0, 0.056), (0.062, 0, 0.076), (0.070, 0, 0.090), (0.079, 0, 0.093), (0.085, 0, 0.089)]
widths = [0.0075, 0.0065, 0.0055, 0.0048, 0.0043, 0.0039, 0.0036, 0.0035, 0.0036]

def smooth(values, t):
    """点を滑らかに通る曲線（Catmull-Rom）。t は点の番号。"""
    i = min(int(t), len(values) - 2)
    a, b, c, d = (np.array(values[min(max(k, 0), len(values) - 1)], dtype=float) for k in (i - 1, i, i + 1, i + 2))
    u = t - i
    return 0.5 * (2 * b + (c - a) * u + (2 * a - 5 * b + 4 * c - d) * u ** 2 + (3 * b - a - 3 * c + d) * u ** 3)


steps = [i / 5 for i in range(5 * (len(spout) - 1) + 1)]
kit.tube("Spout", [tuple(smooth(spout, t)) for t in steps], [float(smooth(widths, t)) for t in steps], enamel, sides=14)
# 取っ手の握る所は、手のひらに収まる縦の棒にする。
for name, points in (("ArmTop", [(-0.026, 0, 0.076), (-0.044, 0, 0.083), (-0.064, 0, 0.082)]), ("ArmLow", [(-0.032, 0, 0.020), (-0.048, 0, 0.012), (-0.064, 0, 0.013)])):
    kit.tube(name, points, 0.0036, steel, sides=10)
kit.tube("Grip", [(-0.064, 0, 0.006 + 0.082 * i / 10) for i in range(11)], [0.0070 + 0.0018 * math.sin(math.pi * i / 10) for i in range(11)], wood, sides=16)
kit.export("Kettle", sys.argv[-1], 512)
