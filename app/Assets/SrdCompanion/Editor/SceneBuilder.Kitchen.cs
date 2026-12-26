using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // キッチンの内装。FurnishedCabin の建物（PFB_Building_Base）のキッチンの調理台、タイルの壁、横長の窓を、寝室と同じ向き（奥の壁が -Z）に
    // 回して使う。壁と床は、寝室と同じ材質の格子（ShellGrid）にする。建物の壁と床をそのまま使うと、隣の部屋の壁の断面と、寝室と色の違う
    // 床が映る。調理台の右には、寝室と同じカーテンの窓を置く。立つアバターの手が届くガラスは、調理台の上の窓には無い。
    // 値は内装の座標（m）。x は、見る人の左が正。建物の (x, z) が、内装の (-z, x) になる。
    public static partial class SceneBuilder
    {
        const string KitchenName = "Kitchen";
        const float KitchenWallZ = -4.898f, KitchenWallOuterZ = -5.018f;
        // 調理台の天板の高さ。
        const float KitchenTop = 1.047f;
        // カーテンの窓の中心。寝室の窓（中心の x は 1.46）を、ここへ平行移動する。
        // 窓を拭く手（床から 0.8〜1.4 m）がガラスに当たる高さまで下げる。
        const float KitchenWindowX = -3.95f, BedroomWindowX = 1.46f, KitchenWindowDown = 0.4f;
        // 調理台の白は、寝室の家具（オーク）と並べると青白く浮くので、少し暖色にする。
        static readonly (string material, Color color) KitchenColor = ("Fireplace_KitchenBench_MAT", new Color(1.00f, 0.93f, 0.84f));

        // 調理台と床に置いたままの物（位置、向き、大きさ）。tools/modeling で作った物と、Poly Haven の CC0 のモデル。
        static readonly (string name, Vector3 position, Vector3 turn, float scale)[] KitchenProps =
        {
            ("Canisters", new Vector3(-0.62f, KitchenTop, -4.72f), new Vector3(0f, 0f, 0f), 1.2f),
            ("CuttingBoard", new Vector3(-1.72f, KitchenTop, -4.72f), new Vector3(0f, 0f, 0f), 1.2f),
            ("BrassPot", new Vector3(-1.40f, KitchenTop, -4.62f), new Vector3(0f, 30f, 0f), 1.0f),
            ("BrassPan", new Vector3(1.75f, KitchenTop, -4.50f), new Vector3(0f, -40f, 0f), 1.2f),
            ("WoodenBowl", new Vector3(-0.98f, KitchenTop, -4.45f), new Vector3(0f, 0f, 0f), 1.2f),
            ("Apple", new Vector3(-0.99f, KitchenTop + 0.03f, -4.45f), new Vector3(0f, 0f, 0f), 1.1f),
            ("Pears", new Vector3(-0.52f, KitchenTop, -4.42f), new Vector3(0f, 20f, 0f), 1.2f),
            ("Kettle", new Vector3(0.20f, KitchenTop, -4.52f), new Vector3(0f, 20f, 0f), 1f),
            ("Dripper", new Vector3(0.40f, KitchenTop, -4.50f), new Vector3(0f, 200f, 0f), 1.1f),
            ("Succulent", new Vector3(0.62f, KitchenTop, -4.72f), new Vector3(0f, 0f, 0f), 1.1f),
            ("Bucket", new Vector3(-2.60f, 0.12f, -4.62f), new Vector3(0f, 25f, 0f), 1.2f),
        };

        // タイルの壁に付けた棚と、その上の鉢植え。位置の差は、寝室の壁の棚と同じである。
        static readonly (string name, Vector3 position, Vector3 turn, float scale)[] KitchenWallProps =
        {
            ("WallShelf", new Vector3(-1.05f, 1.36f, KitchenWallZ + 0.145f), Vector3.zero, 1f),
            ("Pothos", new Vector3(-0.90f, 1.642f, KitchenWallZ + 0.24f), new Vector3(0f, 30f, 0f), 0.8f),
        };
        // 横長の窓の下の枠に渡す電球の飾り。1 本は 2 m で、2 本を並べて窓の幅（4.33 m）に渡す。
        static readonly float[] KitchenLightsX = { 1.15f, -0.85f };
        // 調理台の前に敷くラグの中心。
        static readonly Vector3 KitchenRug = new Vector3(0f, 0.12f, KitchenWallZ + 1.48f);

        // アバターが使う物の、使っていない間の置き場所。held は、アバターのルートの下のノードの名前（IMERIS.json の props）で、複数ならコンマで区切る。
        static readonly (string held, string name, Vector3 position, Vector3 turn, float scale)[] KitchenTools =
        {
            ("KitchenCoffee", "MilkBottle", new Vector3(0.10f, KitchenTop, -4.40f), Vector3.zero, 1f),
            ("KitchenCoffee,Mug", "Mug", new Vector3(-0.08f, KitchenTop, -4.42f), new Vector3(0f, -30f, 0f), 1f),
            ("Broom", "Broom", new Vector3(-3.01f, 0.12f, -4.66f), new Vector3(-8f, 10f, 0f), 1.308f),
            ("Dustcloth", "Dustcloth", new Vector3(1.28f, KitchenTop, -4.42f), new Vector3(0f, 25f, 0f), 1.2f),
        };

        // 窓を見下ろすカメラでは、寝室と同じ大きさの空の絵だと、窓の下半分が、雲の帯より下の単色だけになる。雲の帯が窓の下まで届くように、大きくして下げる。
        const float KitchenSkyTile = 3.6f, KitchenSkyTop = 1.75f;
        // 昼の光は、カーテンの窓の前に置き、窓から離れるほど暗くする。寝室のように部屋の手前から照らすと、部屋全体が同じ明るさになり、平らに映る。
        // 窓の壁に寄せる（z を -3.8 にする）と、窓枠と調理台の天板が白く飛ぶ。
        static readonly Vector3 KitchenDaylight = new Vector3(-3.4f, 2f, -3f);
        const float KitchenDaylightIntensity = 2.4f, KitchenDaylightRange = 5f, KitchenAmbient = 0.3f;
        // 調理台と窓の間の、手元の灯り。昼も弱く点ける（消すと、窓から離れた調理台の壁が、一様な暗さになる）。
        static readonly Vector3 KitchenLamp = new Vector3(-1.5f, 2.1f, -3.8f);
        const float KitchenLampIntensity = 1.6f, KitchenLampRange = 5f, KitchenLampByDay = 0.2f;

        static RoomInterior AddKitchen(RoomFaces room, Dictionary<Material, Material> warm, Material[] skies)
        {
            var roomLayer = LayerMask.NameToLayer(RoomLayer);
            var furnitureLayer = LayerMask.NameToLayer(FurnitureLayer);
            var kitchen = new GameObject(KitchenName).transform;
            var building = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(CabinPrefabs + "PFB_Building_Base.prefab"));
            PrefabUtility.UnpackPrefabInstance(building, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            building.transform.rotation = Quaternion.Euler(0f, -90f, 0f);
            Warm(building.transform, warm);
            var source = building.GetComponent<MeshFilter>();
            var materials = building.GetComponent<MeshRenderer>().sharedMaterials;

            // 建物の三角形を、内装の座標にして取り出す。
            var mesh = RoomPropMerge.ReadableMesh(source.sharedMesh);
            var turned = mesh.vertices.Select(v => building.transform.TransformPoint(v)).ToArray();
            var asIs = mesh.vertices.Select(v => source.transform.localScale == Vector3.one ? v : throw new InvalidOperationException("建物のプレハブに大きさの指定がある")).ToArray();
            // タイルの壁は、床から横長の窓の下までの 1 枚。窓の範囲も、これで決まる。
            var tiles = Triangles(mesh, turned, (sub, min, max, normal) => sub == 0 && normal.z > 0.9f && Mathf.Abs(max.z - KitchenWallZ) < 0.02f && min.y < 0.2f && max.y < 2f);
            var tileBounds = BoundsOf(tiles.SelectMany(t => t.corners.Select(c => turned[c])));
            const float LongTop = 2.59f;
            var longWindow = new Rect(tileBounds.min.x, tileBounds.max.y, tileBounds.size.x, LongTop - tileBounds.max.y);
            bool InLongWindow(Vector3 min, Vector3 max) => min.x > longWindow.xMin - 0.04f && max.x < longWindow.xMax + 0.04f && min.y > longWindow.yMin - 0.01f && max.y < longWindow.yMax + 0.02f
                && min.z > KitchenWallOuterZ - 0.02f && max.z < KitchenWallZ + 0.01f;
            var frame = Triangles(mesh, turned, (sub, min, max, normal) => sub == 1 && InLongWindow(min, max));
            // 寝室のカーテンの窓と、その壁の穴。穴の縁は、壁の面に届く、窓の内側の面の頂点である。
            var paneShift = new Vector3(KitchenWindowX - BedroomWindowX, -KitchenWindowDown, KitchenWallZ - BedroomWallInnerZ);
            var panes = Triangles(mesh, asIs, (sub, min, max, normal) => min.x > -0.1f && max.x < 3f && min.y > 1.2f && max.y < 2.7f && min.z > -9.7f && max.z < -9.3f);
            var rim = BoundsOf(panes.Where(t => Mathf.Abs(t.normal.z) < 0.1f).SelectMany(t => t.corners.Select(c => asIs[c])).Where(p => Mathf.Abs(p.z - BedroomWallInnerZ) < 0.03f));
            var curtainWindow = new Rect(rim.min.x + paneShift.x, rim.min.y + paneShift.y, rim.size.x, rim.size.y);
            Debug.Log($"[SceneBuilder] キッチンの窓: 横長 {longWindow}（三角形 {frame.Count}、タイル {tiles.Count}）、カーテンの窓 {curtainWindow}（三角形 {panes.Count}）");

            var shell = new GameObject("KitchenShell").transform;
            shell.SetParent(kitchen, false);
            Renderer Part(string name, Mesh part, bool visible)
            {
                var child = new GameObject(name) { layer = roomLayer };
                child.transform.SetParent(shell, false);
                child.AddComponent<MeshFilter>().sharedMesh = part;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = materials;
                renderer.enabled = visible;
                DropEmptySubmeshes(child);
                return renderer;
            }
            Part("KitchenWindows", Extract("KitchenWindows", mesh, turned, building.transform.rotation, frame, asIs, paneShift, panes), true);
            var tileMesh = Extract("KitchenTiles", mesh, turned, building.transform.rotation, tiles, asIs, paneShift, Enumerable.Empty<(int, int[], Vector3)>());
            var tileWall = Part("KitchenTiles", tileMesh, true);
            tileWall.sharedMaterial = SoftTiles(tileWall.sharedMaterial, tileMesh);

            var grid = new ShellGrid();
            var (none, floor, wall, behind) = (new List<int>(), new List<int>(), new List<int>(), new List<int>());
            const float FloorY = BedroomFloorY - BedroomFloorBelow, Reach = BedroomReach, Overlap = 0.004f;
            grid.Floor(-Reach, Reach, KitchenWallZ - BedroomWallBehind, Reach, FloorY, floor);
            grid.Floor(-Reach, Reach, KitchenWallZ - Reach, KitchenWallZ, FloorY, behind);
            // 壁: 左から、穴の無い所は床から上まで、穴の所は穴の下と上。穴の縁とは、すき間に空が映らないように少し重ねる。
            void Wall(float x0, float x1, float y0, float y1) => grid.Wall(x0, x1, y0, y1, KitchenWallZ - 0.001f, false, wall);
            const float Bottom = BedroomFloorY - 0.01f, Top = BedroomWallTop + BedroomUp;
            Wall(longWindow.xMax - Overlap, Reach, Bottom, Top);
            Wall(longWindow.xMin + Overlap, longWindow.xMax - Overlap, longWindow.yMax - Overlap, Top);
            Wall(curtainWindow.xMax - Overlap, longWindow.xMin + Overlap, Bottom, Top);
            Wall(curtainWindow.xMin + Overlap, curtainWindow.xMax - Overlap, Bottom, curtainWindow.yMin + Overlap);
            Wall(curtainWindow.xMin + Overlap, curtainWindow.xMax - Overlap, curtainWindow.yMax - Overlap, Top);
            Wall(-Reach, curtainWindow.xMin + Overlap, Bottom, Top);
            Mesh Build(string name, List<int> f, List<int> w) => grid.Build(name, f, w, $"{GeneratedDirectory}/{name}{bedroomCount}.asset");
            Part("CabinExtension", Build("KitchenFloor", floor, none), true);
            Part("KitchenWall", Build("KitchenWall", none, wall), true);
            Part("CabinFloorBehind", Build("KitchenFloorBehind", behind, none), false);

            var curtain = building.transform.Find("PFB_Curtain (3)") ?? throw new InvalidOperationException("寝室のカーテンが、建物のプレハブに無い");
            var curtainAt = curtain.localPosition;
            var curtainTurn = curtain.localRotation;
            curtain.SetParent(shell, false);
            curtain.SetLocalPositionAndRotation(curtainAt + paneShift, curtainTurn);

            // 調理台は、扉と引き出しも同じ材質なので、1 つのメッシュにまとめる。
            var bench = building.GetComponentsInChildren<MeshRenderer>(true).Where(r => r.sharedMaterial.name.StartsWith(KitchenColor.material)).ToArray();
            foreach (var part in bench) part.transform.SetParent(kitchen, true);
            RoomPropMerge.Merge(GeneratedDirectory, "KitchenBench", bench);
            UnityEngine.Object.DestroyImmediate(building);
            GameObject Put(GameObject prefab, Vector3 position, Vector3 turn, float scale)
            {
                var prop = (GameObject)PrefabUtility.InstantiatePrefab(prefab, kitchen);
                prop.transform.SetLocalPositionAndRotation(position, Quaternion.Euler(turn));
                prop.transform.localScale = Vector3.one * scale;
                return prop;
            }
            void PutMerged(string name, (string name, Vector3 position, Vector3 turn, float scale)[] items) => RoomPropMerge.Merge(GeneratedDirectory, name,
                items.SelectMany(item => Put(LoadRoomProp(item.name), item.position, item.turn, item.scale).GetComponentsInChildren<MeshRenderer>()).ToArray());
            PutMerged("KitchenProps", KitchenProps);
            PutMerged("KitchenWallProps", KitchenWallProps);
            foreach (var x in KitchenLightsX) Put(LoadRoomProp(StringLightsProp), new Vector3(x, longWindow.yMin + 0.045f, KitchenWallZ + 0.02f), Vector3.zero, 1f);
            Warm(Put(AssetDatabase.LoadAssetAtPath<GameObject>(CabinPrefabs + "PFB_Carpet.prefab"), KitchenRug, Vector3.zero, 1f).transform, warm);
            var tools = KitchenTools.Select(tool => Put(LoadRoomProp(tool.name), tool.position, tool.turn, tool.scale)).ToArray();

            foreach (var renderer in kitchen.GetComponentsInChildren<Renderer>(true))
            {
                renderer.gameObject.layer = renderer.transform.IsChildOf(shell) ? roomLayer : furnitureLayer;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
            }
            foreach (var collider in kitchen.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.DestroyImmediate(collider);

            kitchen.SetParent(room.transform, false);
            warmCount++;
            const float Center = -1.2f, Width = 9f;
            var windowSky = AddWindowSky(kitchen, Center, KitchenWallOuterZ, KitchenSkyTile, KitchenSkyTop);
            windowSky.sharedMaterials = skies.Take(SkySides.Length).ToArray();
            AttachFades(shell, kitchen, null);
            // 部屋（端末の画面用と ELF-MN1 用）ごとに名前を分ける。同じ名前で作ると、先に作った部屋の参照が切れる。
            var footMaterial = ContactShadowMaterial("KitchenFootShadow" + warmCount, 0.6f);
            var footShadows = new[] { "LeftFootShadow", "RightFootShadow" }.Select(name =>
            {
                var shadow = GameObject.CreatePrimitive(PrimitiveType.Quad);
                shadow.name = name;
                UnityEngine.Object.DestroyImmediate(shadow.GetComponent<Collider>());
                shadow.layer = roomLayer;
                shadow.transform.SetParent(kitchen, false);
                shadow.transform.localScale = new Vector3(0.24f, 0.44f, 1f);
                var renderer = shadow.GetComponent<MeshRenderer>();
                (renderer.sharedMaterial, renderer.shadowCastingMode, renderer.receiveShadows) = (footMaterial, UnityEngine.Rendering.ShadowCastingMode.Off, false);
                return (Renderer)renderer;
            }).ToArray();
            AddWindowRain(room, kitchen, Center, KitchenWallOuterZ, Width);
            var lamp = new GameObject("KitchenLamp").transform;
            lamp.SetParent(kitchen, false);
            lamp.localPosition = KitchenLamp;
            var interior = kitchen.gameObject.AddComponent<RoomInterior>();
            Set(interior,
                ("id", KitchenName),
                ("anchor", new Vector3(0f, CabinFloorY, KitchenWallZ)),
                ("wallZ", KitchenWallZ),
                ("daylight", KitchenDaylight),
                ("daylightIntensity", KitchenDaylightIntensity),
                ("daylightRange", KitchenDaylightRange),
                ("furnitureLit", true),
                ("lampSource", lamp),
                ("lampIntensity", KitchenLampIntensity),
                ("lampRange", KitchenLampRange),
                ("lampByDay", KitchenLampByDay),
                ("ambient", KitchenAmbient),
                ("footShadows", footShadows),
                ("footShadowY", BedroomFloorY + 0.008f),
                ("bulbs", BulbRenderers(kitchen, false)),
                ("halos", BulbRenderers(kitchen, true)),
                ("windowSky", windowSky),
                ("windowSkies", skies),
                ("heldProps", KitchenTools.Select(tool => tool.held).ToArray()),
                ("restingProps", tools));
            kitchen.gameObject.SetActive(false);
            return interior;
        }

        // 条件に合う三角形。select は、サブメッシュ、頂点の範囲、面の向きを受ける。
        static List<(int sub, int[] corners, Vector3 normal)> Triangles(Mesh mesh, Vector3[] vertices, Func<int, Vector3, Vector3, Vector3, bool> select)
        {
            var found = new List<(int, int[], Vector3)>();
            for (var sub = 0; sub < mesh.subMeshCount; sub++)
            {
                var triangles = mesh.GetTriangles(sub);
                for (var t = 0; t < triangles.Length; t += 3)
                {
                    var corners = new[] { triangles[t], triangles[t + 1], triangles[t + 2] };
                    var (a, b, c) = (vertices[corners[0]], vertices[corners[1]], vertices[corners[2]]);
                    var normal = Vector3.Cross(b - a, c - a).normalized;
                    if (select(sub, Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)), normal)) found.Add((sub, corners, normal));
                }
            }
            return found;
        }

        static Bounds BoundsOf(IEnumerable<Vector3> points)
        {
            var all = points.ToArray();
            if (all.Length == 0) throw new InvalidOperationException("建物のメッシュに、探した面が無い");
            var bounds = new Bounds(all[0], Vector3.zero);
            foreach (var point in all) bounds.Encapsulate(point);
            return bounds;
        }

        // 回した頂点の三角形と、回さずに shift だけ動かした頂点の三角形を、1 つのメッシュにする。
        static Mesh Extract(string name, Mesh source, Vector3[] turned, Quaternion rotation, IEnumerable<(int sub, int[] corners, Vector3 normal)> first, Vector3[] asIs, Vector3 shift, IEnumerable<(int sub, int[] corners, Vector3 normal)> second)
        {
            var (normals, uvs) = (source.normals, source.uv);
            var (positions, outNormals, outUvs) = (new List<Vector3>(), new List<Vector3>(), new List<Vector2>());
            var triangles = Enumerable.Range(0, source.subMeshCount).Select(_ => new List<int>()).ToArray();
            void Add((int sub, int[] corners, Vector3 normal) triangle, Func<int, Vector3> position, Quaternion turn)
            {
                foreach (var corner in triangle.corners)
                {
                    triangles[triangle.sub].Add(positions.Count);
                    positions.Add(position(corner));
                    outNormals.Add(turn * normals[corner]);
                    outUvs.Add(uvs[corner]);
                }
            }
            foreach (var triangle in first) Add(triangle, c => turned[c], rotation);
            foreach (var triangle in second) Add(triangle, c => asIs[c] + shift, Quaternion.identity);
            var mesh = new Mesh { name = name, subMeshCount = triangles.Length };
            mesh.SetVertices(positions);
            mesh.SetNormals(outNormals);
            mesh.SetUVs(0, outUvs);
            for (var i = 0; i < triangles.Length; i++) mesh.SetTriangles(triangles[i], i);
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            AssetDatabase.CreateAsset(mesh, $"{GeneratedDirectory}/{name}{bedroomCount}.asset");
            return mesh;
        }

        // タイルの紺の柄は、アバターの髪と同じ色で、頭の後ろに細かく並ぶので、輪郭が埋もれる。柄を残して、壁に近い色へ寄せる。
        // 色を掛けるだけでは濃淡の差が変わらないので、タイルの範囲だけのテクスチャを作り、メッシュの UV をその範囲に合わせる。
        static Material SoftTiles(Material source, Mesh mesh)
        {
            const float Keep = 0.38f;
            var paint = new Color(0.80f, 0.74f, 0.67f);
            var uvs = mesh.uv;
            var min = uvs.Aggregate(Vector2.Min);
            var size = uvs.Aggregate(Vector2.Max) - min;
            var texture = (Texture2D)source.mainTexture;
            var (width, height) = (Mathf.RoundToInt(size.x * texture.width), Mathf.RoundToInt(size.y * texture.height));
            var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(texture, target, size, min);
            var active = RenderTexture.active;
            RenderTexture.active = target;
            var soft = new Texture2D(width, height, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp, anisoLevel = 4 };
            soft.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(target);
            soft.SetPixels(soft.GetPixels().Select(c => Color.Lerp(paint, c, Keep)).ToArray());
            soft.Apply();
            AssetDatabase.CreateAsset(soft, $"{GeneratedDirectory}/KitchenTiles{warmCount}_Albedo.asset");
            mesh.uv = uvs.Select(uv => Vector2.Scale(uv - min, new Vector2(1f / size.x, 1f / size.y))).ToArray();
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssetIfDirty(mesh);
            var material = new Material(Shader.Find("Standard")) { color = source.color, mainTexture = soft };
            material.SetFloat("_Glossiness", 0.35f);
            AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/KitchenTiles{warmCount}.mat");
            return material;
        }

        static Material RoomFadeMaterial()
        {
            var material = new Material(Shader.Find("SrdCompanion/RoomFade") ?? throw new InvalidOperationException("SrdCompanion/RoomFade のシェーダーを読めない"));
            AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/RoomFade.mat");
            return material;
        }
    }
}
