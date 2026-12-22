"""床に置く観葉植物（ゴムの木）。素焼きの鉢と、曲がって垂れる葉。"""
import math
import os
import random
import sys

from mathutils import Matrix, Vector

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette


def leaf(base, direction, length, width, droop, mat, thickness=0.0012, columns=4, rows=6):
    """中央の葉脈で浅く折れ、先へ向かって垂れる葉。"""
    direction = Vector(direction).normalized()
    side = direction.cross(Vector((0, 0, 1)))
    side = side.normalized() if side.length > 0.01 else Vector((1, 0, 0))
    vertices, faces = [], []
    point, heading = Vector(base), direction.copy()
    for r in range(rows + 1):
        t = r / rows
        half = width / 2 * math.sin(math.pi * min(1, t * 0.97 + 0.03) ** 0.78) ** 0.9 if 0 < t < 1 else 0.0008
        up = side.cross(heading).normalized()
        for c in range(columns + 1):
            u = 2 * c / columns - 1
            vertices.append(point + side * u * half + up * (0.22 * abs(u) * half - 0.05 * half * math.sin(t * 9 + u)))
        point = point + heading * length / rows
        heading = (heading + Vector((0, 0, -droop / rows))).normalized()
    n = columns + 1
    for r in range(rows):
        for c in range(columns):
            i = r * n + c
            faces.append((i, i + 1, i + n + 1, i + n))
    # 裏面を別の面として持たせる（Standard シェーダーは裏面を描かない）。
    count = len(vertices)
    vertices += [v - Vector((0, 0, thickness)) for v in vertices]
    faces += [tuple(reversed([i + count for i in f])) for f in faces]
    mesh = kit.bpy.data.meshes.new("Leaf")
    mesh.from_pydata(vertices, [], faces)
    mesh.materials.append(mat)
    mesh.shade_smooth()
    obj = kit.bpy.data.objects.new("Leaf", mesh)
    kit.bpy.context.scene.collection.objects.link(obj)


if __name__ == "__main__":
    kit.reset()
    random.seed(7)
    pot = kit.material("Pot", "#cfc8bb", "#b9b1a3", rough=0.8, pattern="noise", scale=26, bump=0.25)
    soil = kit.material("Soil", "#3b2d23", "#241a14", rough=0.95, pattern="noise", scale=130, bump=0.8)
    bark = kit.material("Bark", "#7a624a", "#5a4634", rough=0.9, pattern="wood", scale=22, stretch=(9, 9, 1), bump=0.6)
    leaves = [kit.material(f"Leaf{i}", light, dark, rough=0.42, pattern="noise", scale=16, bump=0.1) for i, (light, dark) in
              enumerate([("#4f6b4a", "#3b553a"), ("#5d7852", "#476142"), ("#6f8659", "#56704a")])]
    kit.lathe("Pot", [(0, 0.02), (0.105, 0.02), (0.108, 0.0), (0.122, 0.0), (0.128, 0.006), (0.158, 0.225), (0.158, 0.236), (0.153, 0.240), (0.147, 0.236), (0.143, 0.205)], pot, 40)
    kit.lathe("Soil", [(0.1435, 0.207), (0.09, 0.213), (0, 0.216)], soil, 24)
    stems = [((0.0, 0.0), 0.98, (0.05, -0.03)), ((0.035, 0.02), 0.78, (0.17, 0.05)), ((-0.035, 0.012), 0.70, (-0.16, -0.02))]
    for index, ((x, y), height, (lean_x, lean_y)) in enumerate(stems):
        path = [Vector((x + lean_x * t ** 1.6 + 0.012 * math.sin(5 * t + index), y + lean_y * t ** 1.6, 0.20 + height * t)) for t in [i / 10 for i in range(11)]]
        kit.tube("Stem", path, [0.0095 - 0.0055 * i / 10 for i in range(11)], bark, sides=8)
        count = [18, 14, 13][index]
        for k in range(count):
            t = 0.34 + 0.66 * k / (count - 1)
            at = path[min(9, int(t * 10))].lerp(path[min(10, int(t * 10) + 1)], t * 10 % 1)
            yaw = k * 2.39996 + index * 1.1
            lift = 0.35 + 0.9 * t ** 3
            size = random.uniform(0.17, 0.225) * (1 - 0.35 * max(0, t - 0.75) / 0.25)
            way = Vector((math.cos(yaw), math.sin(yaw), lift)).normalized()
            stalk = at + way * 0.035
            kit.tube("Stalk", [at, at + way * 0.02, stalk], 0.0022, leaves[2], sides=5)
            leaf(stalk, way, size, size * random.uniform(0.48, 0.56), random.uniform(1.1, 1.7), leaves[0 if t < 0.55 else 1 if t < 0.85 else 2])
    kit.export("Plant", sys.argv[-1], 1024)
