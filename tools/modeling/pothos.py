"""本棚の上に置く小さな鉢植え（ポトス）。つるが鉢の縁から前と横へ垂れる。"""
import math
import os
import random
import sys

from mathutils import Vector

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette
from plant import leaf

kit.reset()
random.seed(11)
pot = kit.material("Pot", "#66738a", "#56627a", rough=0.45, pattern="noise", scale=50, bump=0.1)
soil = kit.material("Soil", "#3b2d23", "#241a14", rough=0.95, pattern="noise", scale=130, bump=0.6)
greens = [kit.material(f"Green{i}", light, dark, rough=0.42, pattern="noise", scale=30) for i, (light, dark) in enumerate([("#5d7a50", "#46613f"), ("#76905c", "#5a744a"), ("#93a672", "#6f8659")])]
kit.lathe("Saucer", [(0, 0.004), (0.058, 0.004), (0.064, 0.012), (0.067, 0.012), (0.062, 0), (0, 0)], palette.oak("x"), 40)
kit.lathe("Pot", [(0, 0.006), (0.044, 0.006), (0.050, 0.012), (0.064, 0.090), (0.066, 0.098), (0.063, 0.100), (0.059, 0.096), (0.057, 0.084)], pot, 40)
kit.lathe("Soil", [(0.0575, 0.085), (0.03, 0.089), (0, 0.090)], soil, 20)
# 鉢の上の葉。
for k in range(26):
    yaw, ring = k * 2.39996, math.sqrt((k + 0.5) / 26)
    base = Vector((0.040 * ring * math.cos(yaw), 0.040 * ring * math.sin(yaw), 0.086))
    way = Vector((math.cos(yaw) * (0.25 + 0.9 * ring), math.sin(yaw) * (0.25 + 0.9 * ring), 1.15 - 0.6 * ring)).normalized()
    tip = base + way * random.uniform(0.055, 0.095)
    kit.tube("Stalk", [base, base.lerp(tip, 0.5) + Vector((0, 0, 0.004)), tip], 0.0013, greens[1], sides=5)
    size = random.uniform(0.050, 0.068)
    leaf(tip, way + Vector((0, 0, -0.45)), size, size * 0.78, 1.0, greens[random.choice((0, 0, 1, 2))], 0.0006, 4, 5)
# 棚の前（-Y）と右へ垂れるつる。
for yaw, drop in ((-100, 0.36), (-68, 0.22), (-128, 0.16), (-20, 0.10)):
    a = math.radians(yaw)
    out = Vector((math.cos(a), math.sin(a), 0))
    reach = 0.155 if drop > 0.12 else 0.10
    path = [Vector((0, 0, 0.088)) + out * 0.045, Vector((0, 0, 0.112)) + out * 0.070, Vector((0, 0, 0.092)) + out * 0.105, Vector((0, 0, 0.040)) + out * reach]
    count = int(drop / 0.035)
    path += [Vector((0.010 * math.sin(i * 1.3 + yaw), 0, 0.040 - drop * i / count)) + out * (reach + 0.008 * math.sin(i)) for i in range(1, count + 1)]
    kit.tube("Vine", path, 0.0016, greens[1], sides=5)
    for i, at in enumerate(path[1:]):
        t = i / len(path)
        side = Vector((-out.y, out.x, 0)) * (1 if i % 2 else -1)
        size = random.uniform(0.046, 0.060) * (1 - 0.35 * t)
        leaf(at, side * 0.8 + out * 0.7 + Vector((0, 0, 0.1)), size, size * 0.80, 1.5, greens[min(2, int(t * 3))], 0.0006, 4, 5)
os.environ["MODELING_YAW"] = "20"
kit.export("Pothos", sys.argv[-1], 1024)
