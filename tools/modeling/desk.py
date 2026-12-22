"""作業のモードの机。天板の外形と高さは、VRSuya の机（座るクリップが手を置く面）と同じにする。
木は、寝室のベッドサイドテーブルにそろえる。"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

WIDTH, DEPTH, TOP, UNDER = 0.686, 0.439, 0.800, 0.778

kit.reset()
grain, upright = palette.oak("x"), palette.oak("z")
kit.box("Top", (WIDTH, DEPTH, TOP - UNDER), grain, at=(0, 0, UNDER), bevel=0.005, segments=3)
# 膝の上の空きは、VRSuya の机の天板の下面（0.765 m）より下げない。幕板は、膝と反対の奥の辺だけに付ける。
kit.box("ApronBack", (WIDTH - 0.13, 0.018, 0.06), grain, at=(0, -DEPTH / 2 + 0.040, UNDER - 0.06), bevel=0.002)
# 体の側に脚があると、座る途中にカーディガンが突き抜けるので、VRSuya の机と同じく、奥の柱と床の脚で支える C 字にする。
for side in (-1, 1):
    x = side * (WIDTH / 2 - 0.045)
    top, foot = (x, -DEPTH / 2 + 0.040, UNDER), (x, -DEPTH / 2 - 0.010, 0.022)
    steps = [i / 6 for i in range(7)]
    kit.tube("Post", [tuple(a + (b - a) * t for a, b in zip(top, foot)) for t in steps], [0.0165 + 0.0030 * t for t in steps], upright, sides=16)
    kit.box("Arm", (0.030, DEPTH - 0.09, 0.012), palette.oak("y"), at=(x, 0, UNDER - 0.012), bevel=0.003)
    kit.box("Runner", (0.040, DEPTH - 0.02, 0.026), palette.oak("y"), at=(x, -0.040, 0), bevel=0.006, segments=3)
kit.export("Desk", sys.argv[-1], 1024)
