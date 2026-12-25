"""窓を拭く布。手のひらの下で折りたたんだ麻布。手のひらに当たる面が +Z、ガラスに当たる面が Z = 0。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

kit.reset()
cloth = palette.slate_linen()
COLUMNS, ROWS, WIDTH, DEPTH = 18, 14, 0.150, 0.120


def layer(name, inset, z, puff, phase):
    """縁がわずかに波打つ、閉じた 1 枚の布。"""
    vertices, faces = [], []
    for side in (0, 1):
        for j in range(ROWS + 1):
            for i in range(COLUMNS + 1):
                u, v = 2 * i / COLUMNS - 1, 2 * j / ROWS - 1
                edge = max(abs(u), abs(v))
                wave = 0.0022 * edge ** 3 * math.sin(7 * u + phase) * math.cos(6 * v - phase)
                round_corner = 1 - 0.05 * (u * v) ** 2
                x, y = u * (WIDTH / 2 - inset) * round_corner + 0.002 * math.sin(5 * v + phase), v * (DEPTH / 2 - inset) * round_corner + 0.002 * math.sin(6 * u + phase)
                vertices.append((x, y, z + side * puff * (1 - 0.6 * edge ** 6) + (wave if z > 0 or side else 0)))
    n = (COLUMNS + 1) * (ROWS + 1)
    for j in range(ROWS):
        for i in range(COLUMNS):
            a = j * (COLUMNS + 1) + i
            quad = (a, a + 1, a + COLUMNS + 2, a + COLUMNS + 1)
            faces += [tuple(reversed(quad)), tuple(q + n for q in quad)]
    border = [i for i in range(COLUMNS)] + [(j + 1) * (COLUMNS + 1) - 1 for j in range(ROWS)] + [n - 1 - i for i in range(COLUMNS)] + [(ROWS - j) * (COLUMNS + 1) for j in range(ROWS)]
    for a, b in zip(border, border[1:] + border[:1]):
        faces.append((a, b, b + n, a + n))
    kit.mesh(name, vertices, faces, cloth)


layer("Lower", 0, 0, 0.006, 0.4)
layer("Upper", 0.007, 0.0062, 0.006, 2.1)
kit.export("Dustcloth", sys.argv[-1], 256)
