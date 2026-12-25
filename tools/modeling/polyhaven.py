"""Poly Haven（CC0）のモデルを、kit.export と同じ形式（1 つの FBX と、アルベド、法線、滑らかさの PNG）に変換する。
使い方: blender-mcp.sh run polyhaven.py <モデルのディレクトリの親> <出力の親>。モデルは、Poly Haven の fbx（1k）と textures を置いたもの。"""
import glob
import os
import sys

import bmesh
import bpy
import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

# 出力の名前、Poly Haven の id、残すオブジェクトの名前の一部（空なら全部）、残す三角形の割合。
MODELS = (
    ("BrassPot", "brass_pot_01", "", 1.0),
    ("BrassPan", "brass_pan_01", "", 1.0),
    ("CuttingBoard", "wooden_cutting_board", "", 0.6),
    ("WoodenBowl", "wooden_bowl_01", "", 0.3),
    ("Apple", "food_apple_01", "", 0.25),
    ("Pears", "food_pears_asian_01", "", 0.3),
    ("Bucket", "wooden_bucket_01", "", 0.7),
    ("Succulent", "potted_plant_04", "", 0.8),
    ("AlarmClock", "alarm_clock_01", "", 0.6),
    ("Elephant", "carved_wooden_elephant", "", 0.6),
    ("RubberDuck", "rubber_duck_toy", "", 0.4),
)
# 端末の時計で回す（DeskClock）ので、1 つのメッシュにまとめずに残すオブジェクトと、出力での名前。
HANDS = {"_hour_hand": "HourHand", "_minute_hand": "MinuteHand", "_second_hand": "SecondHand"}
SIZE = 512
source, target = sys.argv[-2:]
# カンマ区切りの出力の名前。空なら全部を変換する。
only = os.environ.get("MODELING_ONLY")
if only:
    MODELS = [m for m in MODELS if m[0] in only.split(",")]


def pixels(directory, kind):
    found = [p for p in glob.glob(f"{directory}/textures/*_{kind}_1k.*")]
    if not found:
        return None
    image = bpy.data.images.load(found[0])
    image.colorspace_settings.name = "sRGB" if kind == "diff" else "Non-Color"
    image.scale(SIZE, SIZE)
    data = np.empty(SIZE * SIZE * 4, dtype=np.float32)
    image.pixels.foreach_get(data)
    return data.reshape(SIZE, SIZE, 4)


for name, slug, part, ratio in MODELS:
    kit.reset()
    directory, out = f"{source}/{slug}", f"{target}/{name}"
    os.makedirs(out, exist_ok=True)
    bpy.ops.import_scene.fbx(filepath=f"{directory}/{slug}_1k.fbx")
    meshes = [o for o in bpy.context.scene.objects if o.type == "MESH" and part in o.name]
    print("[polyhaven]", name, [(o.name, len(o.data.polygons), [round(d, 3) for d in o.dimensions]) for o in meshes])
    bpy.ops.object.select_all(action="DESELECT")
    for obj in meshes:
        obj.select_set(True)
    bpy.ops.object.parent_clear(type="CLEAR_KEEP_TRANSFORM")
    hands = [o for o in meshes if o.name.endswith(tuple(HANDS))]
    for hand in hands:
        # 針のメッシュは 12 時を指し、アーマチュアのモディファイアが 11 時 52 分に回している。
        hand.modifiers.clear()
        hand.select_set(False)
        meshes.remove(hand)
        hand.name = next(label for suffix, label in HANDS.items() if hand.name.endswith(suffix))
    bpy.context.view_layer.objects.active = meshes[0]
    if len(meshes) > 1:
        bpy.ops.object.join()
    obj = bpy.context.view_layer.objects.active
    # 時計の文字盤のガラスは、不透明の Standard シェーダーでは文字盤を隠すので外す。
    mesh = bmesh.new()
    mesh.from_mesh(obj.data)
    bmesh.ops.delete(mesh, geom=[f for f in mesh.faces if "glass" in obj.data.materials[f.material_index].name], context="FACES")
    mesh.to_mesh(obj.data)
    mesh.free()
    for i in reversed(range(1, len(obj.data.materials))):
        obj.data.materials.pop(index=i)
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    if ratio < 1:
        obj.modifiers.new("Decimate", "DECIMATE").ratio = ratio
        bpy.ops.object.modifier_apply(modifier="Decimate")
    corners = np.array([v.co for v in obj.data.vertices])
    offset = (corners.min(0) + corners.max(0)) / 2
    offset[2] = corners[:, 2].min()
    for vertex in obj.data.vertices:
        vertex.co = [a - b for a, b in zip(vertex.co, offset)]
    for hand in hands:
        hand.location = [a - b for a, b in zip(hand.location, offset)]
    obj.name = obj.data.name = name
    albedo, normal, rough, metal = (pixels(directory, k) for k in ("diff", "nor_gl", "rough", "metal"))
    solid = np.ones((SIZE, SIZE, 1), dtype=np.float32)
    metal = metal[..., :1] if metal is not None else solid * 0
    for suffix, data, space in (("Albedo", np.dstack([albedo[..., :3], solid]), "sRGB"), ("Normal", np.dstack([normal[..., :3], solid]), "Non-Color"),
                                ("MetallicSmoothness", np.dstack([metal, metal, metal, 1 - rough[..., :1]]), "Non-Color")):
        image = bpy.data.images.new(f"{name}_{suffix}", SIZE, SIZE, alpha=True)
        image.colorspace_settings.name, image.alpha_mode = space, "CHANNEL_PACKED"
        kit._save(image, data.astype(np.float32), f"{out}/{name}_{suffix}.png")
    kit._fbx(obj, f"{out}/{name}.fbx", hands)
    print("[polyhaven]", name, "三角形", sum(len(p.vertices) - 2 for p in obj.data.polygons))
