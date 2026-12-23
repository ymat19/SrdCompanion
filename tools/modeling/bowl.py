"""お菓子の器。Poly Haven の Wooden Bowl 01（Oliver Harries、CC0。https://polyhaven.com/a/wooden_bowl_01）を、膝に載る大きさにする。

使い方: bowl.py <ダウンロードした場所> <出力先>
ダウンロードした場所には、1k の FBX（wooden_bowl_01_1k.fbx）と、textures/ の diff、nor_gl、arm（JPG）を置く。
"""
import os
import sys

import bpy
import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

# 横だけを広げて、食べ残しを置く場所と、次のお菓子を取る場所を分ける。奥行きは、膝の先とスカートの裾の間に収まる長さ。
SCALE = (0.6075, 0.45, 0.45)
SIZE = 512
source, directory = sys.argv[-2:]
kit.reset()
bpy.ops.import_scene.fbx(filepath=f"{source}/wooden_bowl_01_1k.fbx")
bowl = next(o for o in bpy.context.scene.objects if o.type == "MESH")
bowl.scale = [a * b for a, b in zip(bowl.scale, SCALE)]
bpy.ops.object.select_all(action="DESELECT")
bowl.select_set(True)
bpy.context.view_layer.objects.active = bowl
bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
bowl.name = bowl.data.name = "Bowl"
bowl.data.materials.clear()
bowl.data.materials.append(bpy.data.materials.new("Bowl"))


def load(name):
    image = bpy.data.images.load(f"{source}/textures/wooden_bowl_01_{name}_1k.jpg")
    image.colorspace_settings.name = "Non-Color"
    image.scale(SIZE, SIZE)
    pixels = np.empty(SIZE * SIZE * 4, dtype=np.float32)
    image.pixels.foreach_get(pixels)
    return pixels.reshape(SIZE, SIZE, 4)


def save(name, pixels):
    image = bpy.data.images.new(name, SIZE, SIZE, alpha=True)
    image.colorspace_settings.name = "Non-Color"
    image.alpha_mode = "CHANNEL_PACKED"
    kit._save(image, pixels, f"{directory}/Bowl_{name}.png")


os.makedirs(directory, exist_ok=True)
save("Albedo", load("diff"))
save("Normal", load("nor_gl"))
# arm は、R が遮蔽、G が粗さ、B が金属。Unity の Standard シェーダーは、R に金属、A に滑らかさを読む。
arm = load("arm")
save("MetallicSmoothness", np.concatenate([np.repeat(arm[..., 2:3], 3, axis=2), 1 - arm[..., 1:2]], axis=2))
kit._fbx(bowl, f"{directory}/Bowl.fbx")
print(f"[bowl] 大きさ {[round(v, 3) for v in bowl.dimensions]}")
