"""寝落ちゲームのゲーム機。Game Boy Advance SP と同じ、上に画面、下に操作部だけがある折りたたみ式。
十字キーとボタンは、Kirisame_AFK001.anim の Loop で親指が載る位置（中央から左右へ約 3 cm、蝶番の手前）に置く。手を置く位置が変わらないよう、外形は、いままでの MBlender3d の
ゲーム機を 1/20 にした大きさに合わせる。画面は、遊んでいる途中の横スクロールの絵。"""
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
COLORS = {".": "#8fc6dd", "w": "#f4f4ee", "h": "#79b0a0", "o": "#f2c14e", "b": "#4b7fd1", "s": "#f1cda8", "r": "#e9e9ee", "n": "#3a3f52", "t": "#4f8f5b", "k": "#7a573c",
          "g": "#6fb35b", "d": "#a9774d"}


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
pad = (-0.034, 0.033)
for *size, height in ((0.0270, 0.0088, 0.0026), (0.0088, 0.0270, 0.0028)):
    kit.slab("Pad", (*size, height), 0.0014, key, at=(*pad, surface - 0.0002), bevel=0.0006, corner=3)
for i, (x, y) in enumerate(((0.0, 0.0096), (0.0096, 0.0), (0.0, -0.0096), (-0.0096, 0.0))):
    kit.lathe("Button", [(0, 0.0028), (0.0034, 0.0026), (0.0044, 0.0019), (0.0047, 0)], accent if i == 1 else key, 20, at=(0.034 + x, 0.033 + y, surface - 0.0002))
for x in (-0.008, 0.008):
    kit.slab("Start", (0.0100, 0.0036, 0.0015), 0.0017, key, at=(x, 0.006, surface - 0.0002), bevel=0.0004, corner=4)
for row in range(3):
    for column in range(9):
        kit.lathe("Speaker", [(0, 0.0004), (0.0011, 0.0004), (0.0011, 0)], bezel, 8, at=((column - 4) * 0.0046, -0.0110 - row * 0.0046, surface - 0.0002))
# 蝶番。
for x, length in ((-0.055, 0.047), (0.055, 0.047), (0, 0.060)):
    rod = [(x - length / 2, 0.0631, 0.0095), (x + length / 2, 0.0631, 0.0095)]
    kit.tube("Hinge", rod, 0.0066, shell if x else key, sides=20)
# 上の画面。奥へ 14 度倒す。
lean = Matrix.Translation((0, 0.0665, 0.0105)) @ Matrix.Rotation(math.radians(90 - 14), 4, "X")
before = set(kit.bpy.data.objects)
kit.slab("Lid", (W, 0.0915, 0.0052), 0.009, shell, at=(0, 0.0462, -0.0052), bevel=0.0014)
kit.slab("LidFace", (W - 0.004, 0.0875, 0.0014), 0.0075, face, at=(0, 0.0462, -0.0006), bevel=0.0005)
kit.slab("UpperBezel", (0.118, 0.0765, 0.0007), 0.003, bezel, at=(0, 0.0475, 0.0006), bevel=0.0003)
for obj in set(kit.bpy.data.objects) - before:
    obj.matrix_world = lean @ obj.matrix_basis
screen("Game", GAME, 0.108, 0.0675, lean @ Matrix.Translation((0, 0.0475, 0.0015)), COLORS["."])
kit.bpy.context.view_layer.update()
# 使う人が +X にいる向き（MBlender3d の FBX と同じ）にする。
kit.turn_all(90, (0, 0.0607, 0))
os.environ["MODELING_YAW"] = "70"
kit.export("Console", sys.argv[-1], 1024, ao=0.35)
