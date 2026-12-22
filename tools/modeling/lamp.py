"""サイドテーブルのランプ。布張りの丸いかさ（上下が開き、中に電球がある）と、ウォルナットのろくろ挽きの台。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

kit.reset()
walnut, brass, linen = palette.walnut("z"), palette.brass(), palette.cream_linen()
lining = kit.material("Lining", "#f3ead6", rough=0.9, glow=0.75)
linen["glow"] = 0.6
bulb = kit.material("Bulb", "#fff3dc", rough=0.3, glow=1.0)
kit.lathe("Plinth", [(0, 0.016), (0.052, 0.016), (0.058, 0.013), (0.060, 0.008), (0.058, 0.0), (0, 0.0)], brass, 40)
body = [(0, 0.118), (0.013, 0.118)] + [(0.013 + 0.042 * math.sin(a) ** 0.9, 0.0655 + 0.050 * math.cos(a)) for a in [math.radians(12 + 6.5 * i) for i in range(25)]] + [(0.026, 0.0150), (0, 0.0150)]
kit.lathe("Body", body, walnut, 40, smooth=60)
kit.lathe("Neck", [(0, 0.168), (0.0065, 0.168), (0.0065, 0.128), (0.0100, 0.125), (0.0100, 0.116), (0, 0.116)], brass, 20)
kit.lathe("Socket", [(0, 0.196), (0.014, 0.196), (0.0155, 0.192), (0.0155, 0.168), (0.012, 0.162), (0, 0.162)], brass, 24)
kit.lathe("Bulb", [(0, 0.262), (0.012, 0.260), (0.022, 0.253), (0.028, 0.242), (0.029, 0.231), (0.025, 0.217), (0.016, 0.205), (0.013, 0.195), (0, 0.195)], bulb, 24, smooth=80)
low, high, bottom, top = 0.118, 0.094, 0.150, 0.322
# 内側と外側を、厚み 2 mm の 1 つの面の帯にする。
kit.lathe("Shade", [(low - 0.002, bottom), (low, bottom), (high, top), (high - 0.002, top)], linen, 56)
inside = kit.lathe("Lining", [(high - 0.002, top), (low - 0.002, bottom)], lining, 56)
if inside.data.polygons[0].normal.dot(inside.data.polygons[0].center * kit.Vector((1, 1, 0))) > 0:
    inside.data.flip_normals()
for r, z in ((low, bottom + 0.002), (high, top - 0.002)):
    ring = [(r * math.cos(2 * math.pi * i / 56), r * math.sin(2 * math.pi * i / 56), z) for i in range(57)]
    kit.tube("Trim", ring, 0.0024, linen, sides=6, caps=False)
for k in range(3):
    a = 2 * math.pi * k / 3
    kit.tube("Spider", [(0.010 * math.cos(a), 0.010 * math.sin(a), 0.190), (0.098 * math.cos(a), 0.098 * math.sin(a), 0.275)], 0.0016, brass, sides=6)
# 昼は光らせない（RoomFaces が灯りの強さで変える）ので、アルベドは暗くしない。
kit.export("Lamp", sys.argv[-1], 1024, ao=0.35, dim=False)
