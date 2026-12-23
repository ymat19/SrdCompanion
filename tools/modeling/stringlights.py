"""窓の下の枠に渡す電球の飾り。窓台に立てたフックに掛けたコードが、間ごとにたるみ、丸い電球を 4 個ずつ下げる。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

# フックは、窓台の手前の縁より ARM だけ奥に立て、電球が壁に当たらないよう、コードを縁の手前に通す。POST は、窓台に差し込む分を含む。
SPANS, SPAN, SAG, BULBS, ARM, POST = 3, 0.667, 0.055, 4, 0.045, 0.070


def cord(u):
    """コードの点。u の整数部が何番めの間か、小数部がその中の位置。放物線でたるませる。"""
    t = u % 1
    return ((u - SPANS / 2) * SPAN, 0.0, -4 * SAG * t * (1 - t))


kit.reset()
brass = palette.brass()
wire = kit.material("Wire", "#4a3a2e", rough=0.7)
glass = kit.material("Glass", "#ffe2b0", rough=0.25, glow=1.0)
kit.tube("Cord", [cord(i / 20) for i in range(20 * SPANS + 1)], 0.0022, wire, sides=6)
for i in range(SPANS + 1):
    x, y, z = cord(i)
    kit.tube("Hook", [(x, y + ARM, z - POST), (x, y + ARM, z - 0.012), (x, y + ARM - 0.012, z - 0.002), (x, y - 0.004, z - 0.002), (x, y - 0.007, z + 0.008)], 0.0030, brass, sides=8)
centers = []
for k in range(BULBS * SPANS):
    x, y, z = cord((k + 0.5) / BULBS)
    kit.lathe(f"Socket{k}", [(0, 0.003), (0.0055, 0.002), (0.0070, -0.004), (0.0070, -0.016), (0, -0.016)], brass, 10, at=(x, y, z))
    globe = [(0, -0.014), (0.0060, -0.015)] + [(0.0150 * math.sin(math.radians(a)), -0.0305 + 0.0150 * math.cos(math.radians(a))) for a in range(36, 180, 18)] + [(0, -0.0455)]
    kit.lathe(f"Globe{k}", globe, glass, 14, smooth=80, at=(x, y, z))
    centers.append((x, y - 0.020, z - 0.0305))
kit.export("StringLights", sys.argv[-1], 1024, ao=0.2, dim=False)
kit.halo("StringLights", sys.argv[-1], centers, 0.17)
