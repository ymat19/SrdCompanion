"""寝室の色の布張りの本。平積みの 3 冊と、しおり。"""
import os
import random
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette


def book(width, depth, thick, cloth, at, yaw, label=None):
    """背を -X に向けて寝かせた本。表紙は紙より 3 mm 大きい。"""
    paper = kit.bpy.data.materials.get("Paper") or kit.material("Paper", "#e9e1cd", "#d3c7ab", rough=0.9, pattern="wood", scale=40, stretch=(0.3, 0.3, 30))
    from mathutils import Matrix, Vector
    import math
    turn = Matrix.Rotation(math.radians(yaw), 4, "Z")

    def put(offset):
        return tuple(Vector(at) + turn @ Vector(offset))

    cover = 0.0028
    kit.box("Pages", (width - 0.008, depth - 0.007, thick - 2 * cover), paper, at=put((0.002, 0, cover)), rot=(0, 0, yaw), bevel=0.0008, segments=1)
    for z in (0, thick - cover):
        kit.box("Cover", (width, depth, cover), cloth, at=put((0, 0, z)), rot=(0, 0, yaw), bevel=0.0009, segments=2)
    kit.box("Spine", (0.004, depth, thick - 0.0006), cloth, at=put((-width / 2 + 0.001, 0, 0.0003)), rot=(0, 0, yaw), bevel=0.0018, segments=3)
    if label:
        kit.box("Label", (0.0012, depth * 0.34, thick * 0.5), label, at=put((-width / 2 - 0.0012, depth * 0.18, thick * 0.25)), rot=(0, 0, yaw), bevel=0)
        kit.box("Plate", (width * 0.36, depth * 0.16, 0.0008), label, at=put((0.004, depth * 0.17, thick)), rot=(0, 0, yaw), bevel=0)


if __name__ == "__main__":
    kit.reset()
    slate, cream = palette.slate_linen(), palette.cream_linen()
    navy = kit.material("NavyCloth", "#33394a", "#282d3b", rough=0.9, pattern="weave", scale=900, bump=0.35)
    rust = kit.material("RustCloth", "#8d5842", "#784835", rough=0.9, pattern="weave", scale=900, bump=0.35)
    brass = palette.brass()
    book(0.150, 0.212, 0.030, navy, (0, 0, 0), 0, brass)
    book(0.138, 0.196, 0.022, cream, (0.004, -0.003, 0.030), 7, slate)
    book(0.128, 0.182, 0.026, rust, (-0.002, 0.004, 0.052), -9, brass)
    kit.export("Books", sys.argv[-1], 512)
