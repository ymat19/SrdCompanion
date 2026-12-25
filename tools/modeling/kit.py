"""部屋の小物を Blender で作るときの共通処理。寸法は m、Z が上、正面は -Y。"""
import math
import os

import bmesh
import bpy
import numpy as np
from mathutils import Matrix, Vector


def reset():
    bpy.ops.wm.read_homefile(use_empty=True, use_factory_startup=True)


def srgb(hex_color):
    channels = [int(hex_color[i:i + 2], 16) / 255 for i in (1, 3, 5)]
    return [c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4 for c in channels] + [1.0]


def material(name, color, dark=None, rough=0.6, metal=0.0, pattern="noise", scale=30.0, stretch=(1, 1, 1), bump=0.0, glow=0.0):
    """color と dark の間を、pattern（noise / wood / weave / speckle）で揺らす。模様は物の座標で決まる。"""
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat["glow"] = glow
    nodes, links = mat.node_tree.nodes, mat.node_tree.links
    bsdf = nodes["Principled BSDF"]
    bsdf.inputs["Roughness"].default_value = rough
    bsdf.inputs["Metallic"].default_value = metal
    if dark is None:
        bsdf.inputs["Base Color"].default_value = srgb(color)
        return mat
    coord = nodes.new("ShaderNodeTexCoord")
    mapping = nodes.new("ShaderNodeMapping")
    mapping.inputs["Scale"].default_value = stretch
    links.new(coord.outputs["Object"], mapping.inputs["Vector"])
    if pattern == "weave":
        # 縦糸と横糸。sin(x)*sin(y) の格子を、わずかなノイズでほぐす。
        texture = nodes.new("ShaderNodeTexChecker")
        texture.inputs["Scale"].default_value = scale
    else:
        texture = nodes.new("ShaderNodeTexNoise")
        texture.inputs["Scale"].default_value = scale
        texture.inputs["Detail"].default_value = 6 if pattern == "wood" else 4
        texture.inputs["Roughness"].default_value = 0.65
    links.new(mapping.outputs["Vector"], texture.inputs["Vector"])
    factor = texture.outputs["Factor" if "Factor" in texture.outputs else "Fac"]
    ramp = nodes.new("ShaderNodeValToRGB")
    low, high = {"speckle": (0.27, 0.34), "wood": (0.32, 0.68), "weave": (0.0, 1.0)}.get(pattern, (0.3, 0.7))
    ramp.color_ramp.elements[0].position, ramp.color_ramp.elements[1].position = low, high
    ramp.color_ramp.elements[0].color, ramp.color_ramp.elements[1].color = srgb(dark), srgb(color)
    links.new(factor, ramp.inputs["Fac"])
    links.new(ramp.outputs["Color"], bsdf.inputs["Base Color"])
    if bump > 0:
        node = nodes.new("ShaderNodeBump")
        node.inputs["Strength"].default_value = bump
        node.inputs["Distance"].default_value = 0.002
        links.new(factor, node.inputs["Height"])
        links.new(node.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def _object(name, bm, mat, smooth):
    mesh = bpy.data.meshes.new(name)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    bm.to_mesh(mesh)
    bm.free()
    mesh.materials.append(mat)
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    if smooth is not None:
        mesh.shade_smooth()
        mesh.set_sharp_from_angle(angle=math.radians(smooth))
    return obj


def lathe(name, profile, mat, segments=32, smooth=40, at=(0, 0, 0)):
    """(半径, 高さ) の並びを Z 軸で回す。半径 0 の点は 1 頂点に閉じる。"""
    bm = bmesh.new()
    rings = []
    for radius, z in profile:
        if radius == 0:
            rings.append([bm.verts.new((0, 0, z))])
        else:
            rings.append([bm.verts.new((radius * math.cos(2 * math.pi * i / segments), radius * math.sin(2 * math.pi * i / segments), z)) for i in range(segments)])
    for a, b in zip(rings, rings[1:]):
        for i in range(segments):
            j = (i + 1) % segments
            face = [a[0]] if len(a) == 1 else [a[i], a[j]]
            face += [b[0]] if len(b) == 1 else [b[j], b[i]]
            if len(face) > 2:
                bm.faces.new(face)
    obj = _object(name, bm, mat, smooth)
    obj.location = at
    return obj


def tube(name, points, radius, mat, sides=10, flat=1.0, smooth=60, caps=True):
    """点の並びに沿う管。radius は数か、点ごとの並び。flat は断面の片側の比。"""
    points = [Vector(p) for p in points]
    radii = [radius] * len(points) if isinstance(radius, (int, float)) else radius
    bm = bmesh.new()
    normal = None
    rings = []
    for i, point in enumerate(points):
        tangent = (points[min(i + 1, len(points) - 1)] - points[max(i - 1, 0)]).normalized()
        if normal is None:
            normal = tangent.orthogonal().normalized()
        normal = (normal - tangent * normal.dot(tangent)).normalized()
        side = tangent.cross(normal)
        rings.append([bm.verts.new(point + radii[i] * (math.cos(2 * math.pi * k / sides) * normal + flat * math.sin(2 * math.pi * k / sides) * side)) for k in range(sides)])
    for a, b in zip(rings, rings[1:]):
        for k in range(sides):
            bm.faces.new([a[k], a[(k + 1) % sides], b[(k + 1) % sides], b[k]])
    if caps:
        bm.faces.new(rings[0])
        bm.faces.new(rings[-1])
    return _object(name, bm, mat, smooth)


def box(name, size, mat, at=(0, 0, 0), rot=(0, 0, 0), bevel=0.003, segments=2, smooth=40):
    """at は底面の中心。"""
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0, matrix=Matrix.Translation((0, 0, size[2] / 2)) @ Matrix.Diagonal((*size, 1)))
    if bevel > 0:
        bmesh.ops.bevel(bm, geom=bm.edges[:], offset=min(bevel, min(size) * 0.45), segments=segments, profile=0.6, affect="EDGES")
    obj = _object(name, bm, mat, smooth)
    obj.location = at
    obj.rotation_euler = [math.radians(a) for a in rot]
    return obj


def slab(name, size, radius, mat, at=(0, 0, 0), rot=(0, 0, 0), bevel=0.0008, corner=6, smooth=40):
    """角を丸めた板。at は底面の中心。"""
    w, d, h = size
    outline = []
    for cx, cy, start in ((w / 2 - radius, d / 2 - radius, 0), (-w / 2 + radius, d / 2 - radius, 90), (-w / 2 + radius, -d / 2 + radius, 180), (w / 2 - radius, -d / 2 + radius, 270)):
        outline += [(cx + radius * math.cos(math.radians(start + 90 * i / corner)), cy + radius * math.sin(math.radians(start + 90 * i / corner))) for i in range(corner + 1)]
    bm = bmesh.new()
    levels = [(bevel, 0), (0, bevel), (0, h - bevel), (bevel, h)] if bevel else [(0, 0), (0, h)]
    rings = [[bm.verts.new((x * (1 - 2 * inset / w), y * (1 - 2 * inset / d), z)) for x, y in outline] for inset, z in levels]
    n = len(outline)
    for a, b in zip(rings, rings[1:]):
        for i in range(n):
            bm.faces.new([a[i], a[(i + 1) % n], b[(i + 1) % n], b[i]])
    bm.faces.new(list(reversed(rings[0])))
    bm.faces.new(rings[-1])
    obj = _object(name, bm, mat, smooth)
    obj.location = at
    obj.rotation_euler = [math.radians(a) for a in rot]
    return obj


def picture(name, pixels, width, height, matrix, rough=0.15, glow=0.0):
    """pixels（行ごとの色の一覧か、行 × 列 × RGB の配列）の絵を貼った、width × height の 1 枚の四角。"""
    if isinstance(pixels, list):
        pixels = np.array([[[int(c[i:i + 2], 16) / 255 for i in (1, 3, 5)] for c in row] for row in pixels])
    rows, columns = pixels.shape[:2]
    image = bpy.data.images.new(name, columns, rows)
    rgb = np.dstack([pixels, np.ones((rows, columns))]).astype(np.float32)
    image.pixels.foreach_set(rgb[::-1].ravel())
    mat = material(name, "#ffffff", rough=rough, glow=glow)
    nodes, links = mat.node_tree.nodes, mat.node_tree.links
    texture, uv = nodes.new("ShaderNodeTexImage"), nodes.new("ShaderNodeUVMap")
    texture.image, texture.interpolation, uv.uv_map = image, "Closest" if rows < 64 else "Linear", "Picture"
    links.new(uv.outputs["UV"], texture.inputs["Vector"])
    links.new(texture.outputs["Color"], nodes["Principled BSDF"].inputs["Base Color"])
    data = bpy.data.meshes.new(name)
    corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)]
    data.from_pydata([matrix @ Vector((x * width / 2, y * height / 2, 0)) for x, y in corners], [], [(0, 1, 2, 3)])
    layer = data.uv_layers.new(name="Picture")
    for loop, (x, y) in zip(layer.data, corners):
        loop.uv = ((x + 1) / 2, (y + 1) / 2)
    data.materials.append(mat)
    obj = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(obj)
    return obj


def turn_all(yaw=0, offset=(0, 0, 0)):
    """これまでに作った物を、まとめて Z 軸で回し、動かす。"""
    matrix = Matrix.Translation(offset) @ Matrix.Rotation(math.radians(yaw), 4, "Z")
    for obj in bpy.context.scene.objects:
        obj.matrix_world = matrix @ obj.matrix_basis


def tile(name, directory, color, dark, size=512, threads=64):
    """平織りの布の、継ぎ目の無いテクスチャ。既製のメッシュの UV に、くり返しで貼る。"""
    os.makedirs(directory, exist_ok=True)
    rng = np.random.default_rng(3)
    y, x = np.mgrid[0:size, 0:size] * threads / size
    over = (np.floor(x) + np.floor(y)) % 2 == 0
    warp, weft = np.abs(np.sin(np.pi * x)), np.abs(np.sin(np.pi * y))
    height = np.where(over, warp * (0.6 + 0.4 * weft), weft * (0.6 + 0.4 * warp))
    # 糸ごとの濃淡（1 本ずつの太さと染まり方の違い）。
    tone = np.where(over, rng.normal(0, 1, threads)[x.astype(int)], rng.normal(0, 1, threads)[y.astype(int)])
    mix = np.clip(0.62 * height + 0.25 + 0.10 * tone + rng.normal(0, 0.05, height.shape), 0, 1)[..., None]
    a, b = (np.array([int(c[i:i + 2], 16) / 255 for i in (1, 3, 5)]) for c in (dark, color))
    alpha = np.ones((size, size, 1))
    dx, dy = np.roll(height, 1, 1) - np.roll(height, -1, 1), np.roll(height, 1, 0) - np.roll(height, -1, 0)
    normal = np.dstack([dx * 0.8, dy * 0.8, np.ones_like(dx)])
    normal = normal / np.linalg.norm(normal, axis=2, keepdims=True) * 0.5 + 0.5
    for suffix, pixels, space in (("Albedo", a + (b - a) * mix, "sRGB"), ("Normal", normal, "Non-Color"), ("MetallicSmoothness", np.zeros((size, size, 3)), "Non-Color")):
        image = bpy.data.images.new(f"{name}_{suffix}", size, size, alpha=True)
        image.colorspace_settings.name, image.alpha_mode = space, "CHANNEL_PACKED"
        _save(image, np.concatenate([pixels, alpha * (0.08 if suffix == "MetallicSmoothness" else 1)], axis=2).astype(np.float32), f"{directory}/{name}_{suffix}.png")
    print(f"[kit] {name}: 布のテクスチャ")


def mesh(name, vertices, faces, mat, smooth=60):
    bm = bmesh.new()
    verts = [bm.verts.new(v) for v in vertices]
    for face in faces:
        bm.faces.new([verts[i] for i in face])
    return _object(name, bm, mat, smooth)


def halo(name, directory, centers, size, pixels=128):
    """電球のまわりのにじむ光。正面（-Y）を向く四角を centers に 1 枚ずつ置き、中心から外へ薄くなるテクスチャを貼る。"""
    for obj in list(bpy.context.scene.objects):
        bpy.data.objects.remove(obj)
    corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)]
    data = bpy.data.meshes.new(f"{name}_Halo")
    data.from_pydata([(x + u * size / 2, y, z + v * size / 2) for x, y, z in centers for u, v in corners], [], [tuple(range(4 * i, 4 * i + 4)) for i in range(len(centers))])
    layer = data.uv_layers.new(name="UVMap")
    for i, loop in enumerate(layer.data):
        loop.uv = [(c + 1) / 2 for c in corners[i % 4]]
    data.materials.append(bpy.data.materials.new(f"{name}_Halo"))
    obj = bpy.data.objects.new(data.name, data)
    bpy.context.scene.collection.objects.link(obj)
    y, x = (np.mgrid[0:pixels, 0:pixels] + 0.5) / pixels * 2 - 1
    r = np.clip(np.hypot(x, y), 0, 1)
    alpha = (1 - r) ** 2 * (0.35 + 0.65 * np.exp(-(r / 0.28) ** 2))
    image = bpy.data.images.new(f"{name}_Halo", pixels, pixels, alpha=True)
    image.alpha_mode = "CHANNEL_PACKED"
    _save(image, np.dstack([np.ones((pixels, pixels, 3)), alpha]).astype(np.float32), f"{directory}/{name}_Halo.png")
    _fbx(obj, f"{directory}/{name}_Halo.fbx")


def _fbx(obj, path, children=()):
    bpy.ops.object.select_all(action="DESELECT")
    for selected in (obj, *children):
        selected.select_set(True)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.export_scene.fbx(filepath=path, use_selection=True, object_types={"MESH"}, axis_forward="-Z", axis_up="Y",
                             bake_space_transform=True, apply_scale_options="FBX_SCALE_UNITS", mesh_smooth_type="OFF", use_tspace=True, add_leaf_bones=False)


def _bake(obj, kind, size, colorspace):
    image = bpy.data.images.new(f"{obj.name}_{kind}", size, size, alpha=False, float_buffer=False)
    image.colorspace_settings.name = colorspace
    for mat in obj.data.materials:
        node = mat.node_tree.nodes.new("ShaderNodeTexImage")
        node.image = image
        mat.node_tree.nodes.active = node
    bpy.context.scene.cycles.samples = 32 if kind == "AO" else 4
    bpy.ops.object.bake(type=kind, pass_filter={"COLOR"} if kind == "DIFFUSE" else set(), margin=8)
    for mat in obj.data.materials:
        mat.node_tree.nodes.remove(mat.node_tree.nodes.active)
    pixels = np.empty(size * size * 4, dtype=np.float32)
    image.pixels.foreach_get(pixels)
    return image, pixels.reshape(size, size, 4)


def _save(image, pixels, path):
    image.pixels.foreach_set(pixels.ravel())
    image.filepath_raw = path
    image.file_format = "PNG"
    image.save()


def preview(path, yaw=35, pitch=22, lens=60, width=900, height=700):
    """作った物を、床の上に置いて斜め前から描く。"""
    scene = bpy.context.scene
    corners = [o.matrix_world @ Vector(c) for o in scene.objects if o.type == "MESH" for c in o.bound_box]
    low = Vector([min(c[i] for c in corners) for i in range(3)])
    high = Vector([max(c[i] for c in corners) for i in range(3)])
    center, radius = (low + high) / 2, (high - low).length / 2
    before = set(bpy.data.objects)
    bpy.ops.mesh.primitive_plane_add(size=radius * 40, location=(center.x, center.y, low.z))
    bpy.context.object.data.materials.append(material("PreviewFloor", "#8a8580", rough=0.9))
    camera = bpy.data.objects.new("PreviewCamera", bpy.data.cameras.new("PreviewCamera"))
    camera.data.lens, camera.data.clip_start = lens, 0.001
    a, b = math.radians(yaw), math.radians(pitch)
    direction = Vector((math.sin(a) * math.cos(b), -math.cos(a) * math.cos(b), math.sin(b)))
    camera.location = center + direction * radius * lens / 13
    camera.rotation_euler = (-direction).to_track_quat("-Z", "Y").to_euler()
    sun = bpy.data.objects.new("PreviewSun", bpy.data.lights.new("PreviewSun", "SUN"))
    sun.data.energy, sun.data.angle, sun.rotation_euler = 3, 0.2, (math.radians(45), math.radians(-15), math.radians(-30))
    for obj in (camera, sun):
        scene.collection.objects.link(obj)
    world = bpy.data.worlds.new("PreviewWorld")
    world.use_nodes = True
    world.node_tree.nodes["Background"].inputs[0].default_value = (0.6, 0.63, 0.7, 1)
    scene.world, scene.camera = world, camera
    scene.render.engine, scene.cycles.device, scene.cycles.samples, scene.cycles.use_denoising = "CYCLES", "CPU", 48, True
    scene.render.resolution_x, scene.render.resolution_y, scene.render.filepath = width, height, path
    scene.view_settings.view_transform = "Standard"
    bpy.ops.render.render(write_still=True)
    for obj in set(bpy.data.objects) - before:
        bpy.data.objects.remove(obj)


def export(name, directory, size=512, ao=0.5, dim=True):
    """シーンの物を 1 つのメッシュにまとめ、アルベド（AO を ao の強さで掛ける）、法線、滑らかさのテクスチャを焼き、FBX にする。"""
    os.makedirs(directory, exist_ok=True)
    preview_path = os.environ.get("MODELING_PREVIEW")
    if preview_path:
        preview(os.path.join(preview_path, f"{name}.png"), yaw=float(os.environ.pop("MODELING_YAW", 35)))
    scene = bpy.context.scene
    objects = [o for o in scene.objects if o.type == "MESH"]
    bpy.ops.object.select_all(action="DESELECT")
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]
    # 模様は物の座標で決まるので、回転と大きさを当てる前の部品ごとの座標を保つより、部屋の座標にそろえる。
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    if len(objects) > 1:
        bpy.ops.object.join()
    obj = bpy.context.view_layer.objects.active
    obj.name = obj.data.name = name
    # 絵（picture）の UV とは別に、焼き付け用の UV を作る。
    layers = obj.data.uv_layers
    layers.active = layers.get("UVMap") or layers.new(name="UVMap")
    layers.active.active_render = True
    bpy.ops.object.mode_set(mode="EDIT")
    bpy.ops.mesh.select_all(action="SELECT")
    bpy.ops.mesh.quads_convert_to_tris()
    bpy.ops.uv.smart_project(angle_limit=math.radians(60), island_margin=0.01)
    bpy.ops.object.mode_set(mode="OBJECT")
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    # 金属は拡散色のベイクが黒になるので、焼く間だけ 0 にする。
    metal = {}
    for mat in obj.data.materials:
        value = mat.node_tree.nodes["Principled BSDF"].inputs["Metallic"]
        metal[mat.name], value.default_value = value.default_value, 0.0
    image, albedo = _bake(obj, "DIFFUSE", size, "sRGB")
    plain = albedo[..., :3].copy()
    _, occlusion = _bake(obj, "AO", size, "Non-Color")
    albedo[..., :3] *= 1 - ao + ao * occlusion[..., :1]
    _save(image, albedo, f"{directory}/{name}_Albedo.png")
    normal, pixels = _bake(obj, "NORMAL", size, "Non-Color")
    _save(normal, pixels, f"{directory}/{name}_Normal.png")
    _, rough = _bake(obj, "ROUGHNESS", size, "Non-Color")

    def bake_value(value):
        for mat in obj.data.materials:
            tree = mat.node_tree
            emission = tree.nodes.new("ShaderNodeEmission")
            emission.inputs["Color"].default_value = [value(mat)] * 3 + [1]
            output = next(n for n in tree.nodes if n.type == "OUTPUT_MATERIAL")
            tree.links.new(emission.outputs[0], output.inputs["Surface"])
        return _bake(obj, "EMIT", size, "Non-Color")

    if any(mat.get("glow") for mat in obj.data.materials):
        light, pixels = bake_value(lambda mat: mat.get("glow", 0.0))
        # 光る面は、部屋の明かりを受けた色と重なって白く飛ばないよう、光る分だけアルベドを暗くする。
        if dim:
            albedo[..., :3] *= 1 - pixels[..., :3]
        _save(image, albedo, f"{directory}/{name}_Albedo.png")
        pixels[..., :3] *= plain
        _save(light, pixels, f"{directory}/{name}_Emission.png")
    _, metallic = bake_value(lambda mat: metal[mat.name])
    # Unity の Standard シェーダーは、R に金属、A に滑らかさを読む。
    packed = np.concatenate([metallic[..., :3], 1 - rough[..., :1]], axis=2)
    smooth = bpy.data.images.new(f"{name}_MetallicSmoothness", size, size, alpha=True)
    smooth.colorspace_settings.name = "Non-Color"
    smooth.alpha_mode = "CHANNEL_PACKED"
    _save(smooth, packed, f"{directory}/{name}_MetallicSmoothness.png")
    if "Picture" in obj.data.uv_layers:
        obj.data.uv_layers.remove(obj.data.uv_layers["Picture"])
    # 質感はテクスチャに焼いたので、材質を 1 つにする。分けたままだと、Unity でサブメッシュに分かれ、描画の回数が増える。
    obj.data.materials.clear()
    obj.data.materials.append(bpy.data.materials.new(name))
    obj.data.polygons.foreach_set("material_index", [0] * len(obj.data.polygons))
    _fbx(obj, f"{directory}/{name}.fbx")
    obj.data.calc_loop_triangles()
    print(f"[kit] {name}: 三角形 {len(obj.data.loop_triangles)}、大きさ {[round(v, 3) for v in obj.dimensions]}")
    return obj
