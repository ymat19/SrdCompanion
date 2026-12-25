"""床に置く月のランプ。3 本脚の木の台に、光る月の球を載せる。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

RADIUS, CENTER = 0.130, 0.395

kit.reset()
oak = palette.oak("z")
# 部屋の灯りも受けるので、発光を強くすると、夕方と夜に上側が白く飛び、月の模様が消える。
moon = kit.material("Moon", "#ffe6b8", "#b08a60", rough=0.75, scale=5, bump=0.3, glow=0.35)
ball = [(0, -RADIUS)] + [(RADIUS * math.sin(math.radians(a)), -RADIUS * math.cos(math.radians(a))) for a in range(8, 180, 8)] + [(0, RADIUS)]
kit.lathe("Moon", ball, moon, 40, smooth=80, at=(0, 0, CENTER))
# 台の輪は、球の真下から 42 度の所で球に接する。
ring_z, ring_r = CENTER - RADIUS * math.cos(math.radians(42)), RADIUS * math.sin(math.radians(42))
kit.tube("Ring", [((ring_r + 0.006) * math.cos(math.radians(a)), (ring_r + 0.006) * math.sin(math.radians(a)), ring_z) for a in range(0, 361, 12)], 0.009, oak, sides=10)
for i in range(3):
    a = math.radians(90 + 120 * i)
    c, s = math.cos(a), math.sin(a)
    kit.tube(f"Leg{i}", [((ring_r + 0.014) * c, (ring_r + 0.014) * s, ring_z + 0.055), ((ring_r + 0.012) * c, (ring_r + 0.012) * s, ring_z), (0.128 * c, 0.128 * s, 0.0)], [0.007, 0.010, 0.0075], oak)
kit.export("MoonLamp", sys.argv[-1], 512, ao=0.3, dim=False)
# 球の手前に置くと、にじむ光が模様を覆う。
kit.halo("MoonLamp", sys.argv[-1], [(0, RADIUS + 0.01, CENTER)], 0.62)
