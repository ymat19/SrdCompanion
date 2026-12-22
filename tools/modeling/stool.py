"""作業のモードの椅子。座面の外形、高さ、傾きは、VRSuya の丸椅子（座るクリップが腰を置く面）と同じにする。
高さは、メッシュの頂点ではなく、プレハブの Chair_Height_Lower（17.5）を当てて描かれる位置（頂点より 0.0438 m 低い）に合わせる。"""
import math
import os
import sys

import bmesh

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

kit.reset()
grain, upright, linen = palette.oak("x"), palette.oak("z"), palette.slate_linen()
LOWER = 0.0438
# (半径, 高さ)。上面は VRSuya の座面から読んだ値（中央 0.588、縁の山 0.611、前後の傾き ±0.013）。
cushion = [(0, 0.588), (0.03, 0.589), (0.06, 0.593), (0.09, 0.601), (0.12, 0.609), (0.14, 0.6115), (0.155, 0.609), (0.166, 0.602), (0.173, 0.592),
           (0.1755, 0.580), (0.173, 0.568), (0.165, 0.560), (0.15, 0.557)]
seat = kit.lathe("Cushion", [(r, z - LOWER) for r, z in cushion], linen, 48, smooth=60)
for vertex in seat.data.vertices:
    vertex.co.z += 0.013 * vertex.co.y / 0.14 * max(0.0, min(1.0, (vertex.co.z + LOWER - 0.565) / 0.02))
piping = [(0.1735 * math.cos(2 * math.pi * i / 48), 0.1735 * math.sin(2 * math.pi * i / 48), 0.571 - LOWER) for i in range(49)]
kit.tube("Piping", piping, 0.0028, linen, sides=6, caps=False)
kit.lathe("Board", [(r, z - LOWER) for r, z in [(0, 0.558), (0.168, 0.558), (0.171, 0.555), (0.171, 0.541), (0.166, 0.536), (0, 0.536)]], grain, 48)
# 開いた 4 本脚は、座る途中に靴とふくらはぎが突き抜けるので、VRSuya の丸椅子と同じ 1 本脚にする。
kit.lathe("Collar", [(r, z - LOWER) for r, z in [(0, 0.538), (0.060, 0.538), (0.060, 0.531), (0.050, 0.524), (0.026, 0.516), (0, 0.516)]], grain, 32)
kit.lathe("Column", [(0, 0.520 - LOWER), (0.0185, 0.520 - LOWER), (0.0190, 0.42), (0.0205, 0.28), (0.0225, 0.14), (0.0245, 0.030), (0, 0.030)], upright, 24)
kit.lathe("Ring", [(0, 0.052), (0.0285, 0.052), (0.0300, 0.049), (0.0300, 0.042), (0.0285, 0.039), (0, 0.039)], palette.brass(), 32)
kit.lathe("Foot", [(0, 0.042), (0.040, 0.040), (0.075, 0.033), (0.098, 0.024), (0.106, 0.016), (0.107, 0.006), (0.104, 0.0), (0, 0.0)], grain, 48)
kit.export("Stool", sys.argv[-1], 1024)
