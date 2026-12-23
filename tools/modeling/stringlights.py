"""窓の下に渡す電球の飾りの 1 連。両端のフックの間でたるむコードに、丸い電球を 4 個下げる。左右に並べると、コードがつながる。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

SPAN, SAG, BULBS = 0.60, 0.055, 4


def cord(u):
    """コードの点。u は左端 0、右端 1。放物線でたるませる。"""
    return ((u - 0.5) * SPAN, 0.0, -4 * SAG * u * (1 - u))


kit.reset()
brass = palette.brass()
wire = kit.material("Wire", "#4a3a2e", rough=0.7)
glass = kit.material("Glass", "#ffe2b0", rough=0.25, glow=1.0)
kit.tube("Cord", [cord(i / 24) for i in range(25)], 0.0022, wire, sides=6, caps=False)
kit.lathe("Hook", [(0, 0.008), (0.005, 0.006), (0.006, 0), (0.005, -0.006), (0, -0.008)], brass, 10, at=cord(0))
centers = []
for k in range(BULBS):
    x, y, z = cord((k + 0.5) / BULBS)
    kit.lathe(f"Socket{k}", [(0, 0.003), (0.0055, 0.002), (0.0070, -0.004), (0.0070, -0.016), (0, -0.016)], brass, 10, at=(x, y, z))
    globe = [(0, -0.014), (0.0060, -0.015)] + [(0.0150 * math.sin(math.radians(a)), -0.0305 + 0.0150 * math.cos(math.radians(a))) for a in range(36, 180, 18)] + [(0, -0.0455)]
    kit.lathe(f"Globe{k}", globe, glass, 14, smooth=80, at=(x, y, z))
    centers.append((x, y - 0.020, z - 0.0305))
kit.export("StringLights", sys.argv[-1], 512, ao=0.2, dim=False)
kit.halo("StringLights", sys.argv[-1], centers, 0.17)
