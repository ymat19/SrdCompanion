"""コーヒーに注ぐ、小さな牛乳瓶。胴を片手で握れる太さ（直径 4.2 cm）と、高さ 13 cm。日本の牛乳瓶と同じく、中の白い牛乳が見える胴に、青い文字と線を印刷する。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

kit.reset()
milk = kit.material("Milk", "#fbf8f0", "#f3eee2", rough=0.12, pattern="noise", scale=20)
glass = kit.material("Glass", "#dfe9e8", "#cbd9d8", rough=0.06, pattern="noise", scale=20)
ink = kit.material("Ink", "#2f62b5", "#2a58a5", rough=0.3, pattern="noise", scale=60)
kit.lathe("Foot", [(0, 0.0012), (0.016, 0.0012), (0.0175, 0), (0.0195, 0.001), (0.0208, 0.004)], glass, 40)
kit.lathe("Body", [(0.0208, 0.004), (0.0210, 0.008), (0.0210, 0.066), (0.0202, 0.076), (0.0182, 0.086), (0.0158, 0.095), (0.0143, 0.102)], milk, 40)
for z in (0.018, 0.058):
    kit.lathe("Line", [(0.0210, z), (0.02115, z + 0.0002), (0.02115, z + 0.0023), (0.0210, z + 0.0025)], ink, 40)
kit.lathe("Neck", [(0.0143, 0.102), (0.0136, 0.110), (0.0134, 0.119), (0.0150, 0.121), (0.0156, 0.124), (0.0154, 0.128), (0.0142, 0.130), (0.0124, 0.1292), (0.0118, 0.126), (0.0115, 0.106)], glass, 40)
kit.lathe("Surface", [(0.0115, 0.106), (0, 0.106)], milk, 32)


def wrap(string, height, z, yaw):
    """文字を、胴の表面に巻き付ける。"""
    curve = kit.bpy.data.curves.new("Text", "FONT")
    curve.body, curve.align_x, curve.size, curve.offset = string, "CENTER", 1.0, 0.02
    holder = kit.bpy.data.objects.new("Text", curve)
    # 文字の面は大きな三角形なので、そのまま巻き付けると胴に食い込む。縦に細かく切り分ける。
    flat = kit.bmesh.new()
    flat.from_mesh(holder.to_mesh())
    left, right = min(v.co.x for v in flat.verts), max(v.co.x for v in flat.verts)
    for i in range(1, 40):
        geometry = flat.verts[:] + flat.edges[:] + flat.faces[:]
        kit.bmesh.ops.bisect_plane(flat, geom=geometry, plane_co=(left + (right - left) * i / 40, 0, 0), plane_no=(1, 0, 0))
    flat.verts.index_update()
    points = [v.co.copy() for v in flat.verts]
    low, high = min(p.y for p in points), max(p.y for p in points)
    scale = height / (high - low)
    radius = 0.02115
    vertices = []
    for p in points:
        angle = yaw + p.x * scale / radius
        vertices.append((math.sin(angle) * radius, -math.cos(angle) * radius, z + (p.y - low) * scale))
    faces = [tuple(v.index for v in f.verts) for f in flat.faces]
    flat.free()
    kit.bpy.data.objects.remove(holder)
    kit.mesh("Print", vertices, faces, ink)


for side in (0, math.pi):
    wrap("MILK", 0.016, 0.031, side)
kit.export("MilkBottle", sys.argv[-1], 512)
