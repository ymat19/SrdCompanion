"""寝落ちゲームのゲーム機。2 画面の折りたたみ式。手を置く位置が変わらないよう、外形は、いままでの MBlender3d の
ゲーム機の 1/20 に合わせる（シーンで 20 倍にする）。画面は、遊んでいる途中の横スクロールの絵。"""
import math
import os
import sys

from mathutils import Matrix

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

GAME = """
................................
................................
......ww..............www.......
.....wwww............wwwwww.....
................................
...........................hh...
................hh........hhhh..
...o..........hhhhhh.....hhhhhh.
.............hhhhhhhh...hhhhhhhh
........o...hhhhhhhhhh.hhhhhhhhh
.....bb.................o.......
....bbbb.......bbbb.............
....bss........................t
.....rr.......................tt
....rrrr..........gggg.......ttt
.....nn...........dddd........k.
gggggggggggg......dddd...ggggggg
dddddddddddd......dddd...ddddddd
dddddddddddd......dddd...ddddddd
dddddddddddd......dddd...ddddddd
""".split()
MAP = """
cccccccccccccccccccccccccccccccc
c..............................c
c..eeee....eeeeee....eee...ee..c
c..e..e....e....e....e.e...e...c
c..e..eeeeee....eeeeee.eeeee...c
c..e..............m............c
c..eeeeeee....eeeeeeeeee...ee..c
c........e....e........e....e..c
c..eee...eeeeee...ee...eeeeee..c
c..............................c
cccccccccccccccccccccccccccccccc
c.xx..xx..xx..xx.....ooo.o.oo..c
c.xx..xx..xx..xx.....o.o.o.o...c
c..............................c
cccccccccccccccccccccccccccccccc
""".split()
COLORS = {".": "#8fc6dd", "w": "#f4f4ee", "h": "#79b0a0", "o": "#f2c14e", "b": "#4b7fd1", "s": "#f1cda8", "r": "#e9e9ee", "n": "#3a3f52", "t": "#4f8f5b", "k": "#7a573c",
          "g": "#6fb35b", "d": "#a9774d", "c": "#39445c", "e": "#d8dde6", "m": "#e8604c", "x": "#7f93b8"}


def screen(name, rows, width, height, matrix, ground):
    kit.picture(name, [[ground if c == "." else COLORS[c] for c in row] for row in rows], width, height, matrix, glow=0.75)


kit.reset()
shell = kit.material("Shell", "#5f6f89", rough=0.38)
face = kit.material("Face", "#e8e4da", rough=0.5)
bezel = kit.material("Bezel", "#23262e", rough=0.22)
key = kit.material("Key", "#3b4152", rough=0.45)
accent = kit.material("Accent", "#c9775c", rough=0.4)
W = 0.161
# 下の本体（奥が +Y。奥の辺に蝶番）。
kit.slab("Base", (W, 0.0939, 0.0064), 0.009, shell, at=(0, 0.01365, 0.0048), bevel=0.0014)
kit.slab("BaseFace", (W - 0.004, 0.0899, 0.0014), 0.0075, face, at=(0, 0.01365, 0.0108), bevel=0.0005)
surface = 0.0122
kit.slab("LowerBezel", (0.081, 0.066, 0.0007), 0.003, bezel, at=(0, 0.0155, surface - 0.0002), bevel=0.0003)
screen("Map", MAP, 0.072, 0.057, Matrix.Translation((0, 0.0155, surface + 0.0007)), "#eef0ea")
for at, size in (((-0.0605, 0.0125), (0.0205, 0.0068)), ((-0.0605, 0.0125), (0.0068, 0.0205))):
    kit.slab("Pad", (*size, 0.0026), 0.0012, key, at=(*at, surface - 0.0002), bevel=0.0006, corner=3)
for i, (x, y) in enumerate(((0.0, 0.0074), (0.0074, 0.0), (0.0, -0.0074), (-0.0074, 0.0))):
    kit.lathe("Button", [(0, 0.0028), (0.0026, 0.0026), (0.0034, 0.0019), (0.0036, 0)], accent if i == 1 else key, 16, at=(0.0605 + x, 0.0225 + y, surface - 0.0002))
for y in (-0.003, -0.0105):
    kit.slab("Start", (0.0070, 0.0030, 0.0015), 0.0014, key, at=(0.0605, y, surface - 0.0002), bevel=0.0004, corner=4)
# 蝶番。
for x, length in ((-0.055, 0.047), (0.055, 0.047), (0, 0.060)):
    rod = [(x - length / 2, 0.0631, 0.0095), (x + length / 2, 0.0631, 0.0095)]
    kit.tube("Hinge", rod, 0.0066, shell if x else key, sides=20)
# 上の画面。奥へ 14 度倒す。
lean = Matrix.Translation((0, 0.0665, 0.0105)) @ Matrix.Rotation(math.radians(90 - 14), 4, "X")
before = set(kit.bpy.data.objects)
kit.slab("Lid", (W, 0.0915, 0.0052), 0.009, shell, at=(0, 0.0462, -0.0052), bevel=0.0014)
kit.slab("LidFace", (W - 0.004, 0.0875, 0.0014), 0.0075, face, at=(0, 0.0462, -0.0006), bevel=0.0005)
kit.slab("UpperBezel", (0.103, 0.070, 0.0007), 0.003, bezel, at=(0, 0.0475, 0.0006), bevel=0.0003)
for x in (-0.0655, 0.0655):
    for row in range(4):
        for column in range(3):
            kit.lathe("Speaker", [(0, 0.0004), (0.0011, 0.0004), (0.0011, 0)], bezel, 8, at=(x + (column - 1) * 0.0042, 0.0475 + (row - 1.5) * 0.0042, 0.0007))
for obj in set(kit.bpy.data.objects) - before:
    obj.matrix_world = lean @ obj.matrix_basis
screen("Game", GAME, 0.094, 0.061, lean @ Matrix.Translation((0, 0.0475, 0.0015)), COLORS["."])
kit.bpy.context.view_layer.update()
# 使う人が +X にいる向き（MBlender3d の FBX と同じ）にする。
kit.turn_all(90, (0, 0.0607, 0))
os.environ["MODELING_YAW"] = "70"
kit.export("Console", sys.argv[-1], 1024, ao=0.35)
