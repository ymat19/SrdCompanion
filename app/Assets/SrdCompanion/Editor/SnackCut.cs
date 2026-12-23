using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 付属のかじり取る塊（Bite_*）は、幅 4〜5 cm、奥行き 2〜4 cm、大福では高さも 6 cm あり、口（幅 3.6 cm、高さ 2.6 cm）に入らない。
    // 入らない分を押し縮めたり、顔に重ねたりすると、お菓子が裂ける、消える、顔に刺さるのが見えた（Item 88）。
    // 塊の分け方だけを、口に入る大きさの楕円体で切りなおす。断面には、付属のテクスチャーの断面の絵を使う。
    // 付属のメッシュは購入した素材なので、切ったメッシュは Generated にだけ置く。
    static class SnackCut
    {
        const float Edge = 0.005f;
        const int Rings = 4;
        const float Tile = 0.25f;
        const float Skin = 0.00005f;
        const float Seam = 0.0001f;
        // お菓子は左右対称で、軸に沿う光線は頂点や辺を通るので、傾ける。
        static readonly Quaternion Tilt = Quaternion.Euler(17.3f, 31.7f, 11.9f);

        struct Vertex
        {
            public Vector3 position;
            public Vector3 normal;
            public Vector4 tangent;
            public Vector2 uv;
        }

        struct Triangle
        {
            public Vertex a, b, c;
            public Vector3 Centroid => (a.position + b.position + c.position) / 3f;
            // 数 mm の三角形では外積が 1e-5 より短く、Unity の normalized がゼロを返すので、mm に直してから求める。
            public Vector3 Normal => Vector3.Cross((b.position - a.position) * 1000f, (c.position - a.position) * 1000f).normalized;
        }

        // 1 種類の、かじる前のお菓子だけの静的なメッシュ。原点は Sweet_* の骨。
        public static Mesh Whole(SkinnedMeshRenderer renderer, string kind)
        {
            var source = renderer.sharedMesh;
            var body = renderer.bones.First(b => b.name == $"Sweet_{kind}");
            // body.worldToLocalMatrix は使わない。選ばれていない種類の骨は、付属のプレハブで大きさが 0 で、逆行列が無い。
            Matrix4x4 FromBody(Transform b) => b == body ? Matrix4x4.identity : FromBody(b.parent) * Matrix4x4.TRS(b.localPosition, b.localRotation, b.localScale);
            var places = renderer.bones.Select((b, i) => b.IsChildOf(body) ? FromBody(b) * source.bindposes[i] : (Matrix4x4?)null).ToArray();
            var owners = source.boneWeights.Select(w => w.boneIndex0).ToArray();
            // Mesh.CombineMeshes は、使わない頂点（ほかの種類）も残す。
            var used = Enumerable.Range(0, owners.Length).Where(v => places[owners[v]] != null).ToArray();
            var index = used.Select((v, i) => (v, i)).ToDictionary(p => p.v, p => p.i);
            var (positions, normals, tangents, uvs) = (source.vertices, source.normals, source.tangents, source.uv);
            var mesh = new Mesh { name = $"SnackWhole_{kind}" };
            mesh.SetVertices(used.Select(v => places[owners[v]].Value.MultiplyPoint3x4(positions[v])).ToList());
            mesh.SetNormals(used.Select(v => places[owners[v]].Value.MultiplyVector(normals[v]).normalized).ToList());
            mesh.SetTangents(used.Select(v =>
            {
                Vector4 tangent = places[owners[v]].Value.MultiplyVector(tangents[v]).normalized;
                tangent.w = tangents[v].w;
                return tangent;
            }).ToList());
            mesh.SetUVs(0, used.Select(v => uvs[v]).ToList());
            mesh.SetTriangles(source.triangles.Where(index.ContainsKey).Select(v => index[v]).ToArray(), 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        public static void Apply(GameObject prop, IEnumerable<AvatarProfile.SnackKind> kinds)
        {
            var renderer = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
            var source = renderer.sharedMesh;
            var bones = renderer.bones.Select(b => b.name).ToArray();
            var weights = source.boneWeights.Select(w => w.boneIndex0).ToArray();
            var (positions, normals, tangents, uvs, indices) = (source.vertices, source.normals, source.tangents, source.uv, source.triangles);
            Vertex At(int i) => new() { position = positions[i], normal = normals[i], tangent = tangents[i], uv = uvs[i] };
            var all = Enumerable.Range(0, indices.Length / 3)
                .Select(t => (bone: weights[indices[t * 3]], triangle: new Triangle { a = At(indices[t * 3]), b = At(indices[t * 3 + 1]), c = At(indices[t * 3 + 2]) })).ToList();
            foreach (var kind in kinds)
            {
                var body = Bone(bones, $"Sweet_{kind.name}");
                var pieces = Enumerable.Range(1, kind.cut.bites.Length).Select(n => Bone(bones, $"Bite_{kind.name}_{n}")).ToArray();
                var mine = all.Where(t => t.bone == body || pieces.Contains(t.bone)).ToLookup(t => t.bone, t => t.triangle);
                all.RemoveAll(t => t.bone == body || pieces.Contains(t.bone));
                var shell = Stitch(Shell(mine)).Select(t => Place(t, kind.cut)).ToList();
                for (var i = 0; i < pieces.Length; i++)
                {
                    shell = Split(shell, kind.cut, kind.cut.bites[i], out var piece);
                    all.AddRange(piece.Select(t => (pieces[i], t)));
                    Debug.Log($"[SnackCut] {kind.name} の {i + 1} 口目: 塊の三角形 {piece.Count} 個");
                }
                all.AddRange(shell.Select(t => (body, t)));
            }

            var vertices = new List<Vertex>();
            var owners = new List<BoneWeight>();
            var triangles = new List<int>();
            var known = new Dictionary<(int, Vertex), int>();
            foreach (var (bone, t) in all)
                foreach (var v in new[] { t.a, t.b, t.c })
                {
                    if (!known.TryGetValue((bone, v), out var index))
                    {
                        known[(bone, v)] = index = vertices.Count;
                        vertices.Add(v);
                        owners.Add(new BoneWeight { boneIndex0 = bone, weight0 = 1f });
                    }
                    triangles.Add(index);
                }
            var mesh = new Mesh { name = "Snack" };
            mesh.SetVertices(vertices.Select(v => v.position).ToList());
            mesh.SetNormals(vertices.Select(v => v.normal).ToList());
            mesh.SetTangents(vertices.Select(v => v.tangent).ToList());
            mesh.SetUVs(0, vertices.Select(v => v.uv).ToList());
            mesh.boneWeights = owners.ToArray();
            mesh.bindposes = source.bindposes;
            mesh.SetTriangles(triangles, 0);
            AssetDatabase.CreateAsset(mesh, $"{SceneBuilder.GeneratedDirectory}/SnackMesh.asset");
            renderer.sharedMesh = mesh;
            Debug.Log($"[SnackCut] 頂点 {vertices.Count} 個、三角形 {triangles.Count / 3} 個");
        }

        static int Bone(string[] bones, string name)
        {
            var index = Array.IndexOf(bones, name);
            return index >= 0 ? index : throw new InvalidOperationException($"食べるお菓子の骨 {name} が無い");
        }

        // 本体と塊の、外側の面だけ。間の壁を残すと、切り口の輪郭に混ざる。壁は、隣の塊の面と重なっている（外側だけが隣の内部にある）ことで見分ける。
        // 外側が隣の内部にあることだけを条件にすると、棒が通る面まで消えて、棒の根元に穴が開く。
        static List<Triangle> Shell(ILookup<int, Triangle> parts) => parts.SelectMany(part => part.Where(t =>
            !parts.Any(other => other.Key != part.Key && Inside(other, t.Centroid + t.Normal * Skin) && !Inside(other, t.Centroid - t.Normal * Skin)))).ToList();

        // 付属の本体と塊は、継ぎ目の頂点の位置が揃っていない。そのまま合わせて切ると、すき間から奥が黒い点で見えるので、頂点を揃えて、面を閉じる。
        static List<Triangle> Stitch(List<Triangle> shell)
        {
            var points = new List<Vector3>();
            int Weld(Vector3 p)
            {
                var index = points.FindIndex(q => Vector3.Distance(p, q) < Seam);
                if (index >= 0) return index;
                points.Add(p);
                return points.Count - 1;
            }
            (int id, Vertex vertex) Corner(Vertex v)
            {
                var id = Weld(v.position);
                v.position = points[id];
                return (id, v);
            }
            var faces = shell.Select(t => new[] { Corner(t.a), Corner(t.b), Corner(t.c) }).Where(f => f.Select(c => c.id).Distinct().Count() == 3).ToList();

            // 逆向きの辺を持つ隣が無い辺。
            Dictionary<(int, int), Vertex> Open()
            {
                var edges = faces.SelectMany(f => Enumerable.Range(0, 3).Select(i => (key: (f[i].id, f[(i + 1) % 3].id), vertex: f[i].vertex))).ToLookup(e => e.key, e => e.vertex);
                return edges.Where(e => edges[(e.Key.Item2, e.Key.Item1)].Count() != e.Count()).ToDictionary(e => e.Key, e => e.First());
            }

            for (var changed = true; changed;)
            {
                changed = false;
                var open = Open();
                var ends = open.Keys.SelectMany(e => new[] { e.Item1, e.Item2 }).Distinct().ToArray();
                var next = new List<(int id, Vertex vertex)[]>();
                foreach (var face in faces)
                {
                    var split = false;
                    for (var i = 0; i < 3 && !split; i++)
                    {
                        var (a, b, c) = (face[i], face[(i + 1) % 3], face[(i + 2) % 3]);
                        if (!open.ContainsKey((a.id, b.id))) continue;
                        var edge = b.vertex.position - a.vertex.position;
                        float Along(int v) => Vector3.Dot(points[v] - a.vertex.position, edge) / edge.sqrMagnitude;
                        var on = ends.Where(v => v != a.id && v != b.id && Along(v) is > 0f and < 1f && Vector3.Distance(a.vertex.position + edge * Along(v), points[v]) < Seam)
                            .OrderBy(v => Mathf.Abs(Along(v) - 0.5f)).ToArray();
                        if (on.Length == 0) continue;
                        split = changed = true;
                        // 自分の 3 つ目の頂点が辺に乗る三角形は、面積が無く、消すと隣どうしがつながる。
                        if (on[0] == c.id) continue;
                        var middle = Mix(a.vertex, b.vertex, Along(on[0]));
                        middle.position = points[on[0]];
                        next.Add(new[] { a, (on[0], middle), c });
                        next.Add(new[] { (on[0], middle), b, c });
                    }
                    if (!split) next.Add(face);
                }
                faces = next;
            }

            // 三角形 1 枚分の穴を埋める。
            var holes = Open();
            foreach (var (a, b) in holes.Keys.ToArray())
                foreach (var c in holes.Keys.Where(e => e.Item1 == b).Select(e => e.Item2).ToArray())
                {
                    if (!holes.ContainsKey((a, b)) || !holes.ContainsKey((b, c)) || !holes.ContainsKey((c, a))) continue;
                    faces.Add(new[] { (a, holes[(a, b)]), (c, holes[(c, a)]), (b, holes[(b, c)]) });
                    foreach (var e in new[] { (a, b), (b, c), (c, a) }) holes.Remove(e);
                }
            if (holes.Count > 0) Debug.LogWarning($"[SnackCut] 閉じていない辺が {holes.Count} 本残った");
            return faces.Select(f => new Triangle { a = f[0].vertex, b = f[1].vertex, c = f[2].vertex }).ToList();
        }

        // 光線が、閉じた面を奇数回横切るか。
        static bool Inside(IEnumerable<Triangle> solid, Vector3 p)
        {
            var inside = false;
            p = Tilt * p;
            foreach (var t in solid)
            {
                var (a, b, c) = (Tilt * t.a.position, Tilt * t.b.position, Tilt * t.c.position);
                var area = (b.y - a.y) * (c.z - a.z) - (c.y - a.y) * (b.z - a.z);
                if (Mathf.Abs(area) < 1e-14f) continue;
                var u = ((b.y - p.y) * (c.z - p.z) - (c.y - p.y) * (b.z - p.z)) / area;
                var v = ((c.y - p.y) * (a.z - p.z) - (a.y - p.y) * (c.z - p.z)) / area;
                if (u >= 0f && v >= 0f && u + v <= 1f && u * a.x + v * b.x + (1f - u - v) * c.x > p.x) inside = !inside;
            }
            return inside;
        }

        static Triangle Place(Triangle t, AvatarProfile.SnackCut cut)
        {
            Vertex Move(Vertex v)
            {
                var tangent = cut.turn * (Vector3)v.tangent;
                return new Vertex { position = cut.to + cut.turn * v.position * cut.scale, normal = cut.turn * v.normal, tangent = new Vector4(tangent.x, tangent.y, tangent.z, v.tangent.w), uv = v.uv };
            }
            return new Triangle { a = Move(t.a), b = Move(t.b), c = Move(t.c) };
        }

        static List<Triangle> Split(List<Triangle> shell, AvatarProfile.SnackCut cut, AvatarProfile.SnackMorsel bite, out List<Triangle> piece)
        {
            var inverse = Quaternion.Inverse(bite.axes);
            Vector3 Unit(Vector3 p)
            {
                var q = inverse * (p - bite.center);
                return new Vector3(q.x / bite.radii.x, q.y / bite.radii.y, q.z / bite.radii.z);
            }
            float Outside(Vertex v) => Unit(v.position).magnitude - 1f;
            var narrow = Mathf.Min(bite.radii.x, bite.radii.y, bite.radii.z);
            var (rest, taken, rim) = (new List<Triangle>(), new List<Triangle>(), new List<(Vector3 from, Vector3 to)>());
            // 三角形ごとに決めて分けると、隣と頂点が揃わず、すき間から奥が点で見える。両側で同じ結果になるよう、辺ごとに決める。
            bool Long(Vertex a, Vertex b)
            {
                var length = Vector3.Distance(a.position, b.position);
                return length > Edge && Mathf.Abs(Unit((a.position + b.position) / 2f).magnitude - 1f) < length / narrow;
            }
            void Visit(Vertex a, Vertex b, Vertex c)
            {
                var (ab, bc, ca) = (Long(a, b), Long(b, c), Long(c, a));
                if (!ab && !bc && !ca)
                {
                    var t = new Triangle { a = a, b = b, c = c };
                    Clip(t, Outside, 1f, rest, rim);
                    Clip(t, Outside, -1f, taken, null);
                    return;
                }
                // 分ける辺が ab から始まるように回す。
                if (!ab || ca && !bc)
                {
                    Visit(b, c, a);
                    return;
                }
                var m = Middle(a, b);
                if (!bc)
                {
                    Visit(a, m, c);
                    Visit(m, b, c);
                    return;
                }
                var n = Middle(b, c);
                Visit(m, b, n);
                if (!ca)
                {
                    Visit(a, m, n);
                    Visit(a, n, c);
                    return;
                }
                var o = Middle(c, a);
                Visit(a, m, o);
                Visit(o, n, c);
                Visit(m, n, o);
            }
            foreach (var t in shell) Visit(t.a, t.b, t.c);
            if (rim.Count == 0) throw new InvalidOperationException("食べるお菓子の切る位置が、お菓子に当たっていない");
            foreach (var loop in Loops(rim)) Cap(loop, cut, bite, inverse, rest, taken);
            piece = taken;
            return rest;
        }

        static Vertex Mix(Vertex a, Vertex b, float t) => new()
        {
            position = Vector3.Lerp(a.position, b.position, t),
            normal = Vector3.Lerp(a.normal, b.normal, t).normalized,
            tangent = Vector4.Lerp(a.tangent, b.tangent, t),
            uv = Vector2.Lerp(a.uv, b.uv, t),
        };

        static Vertex Middle(Vertex a, Vertex b) => new()
        {
            position = (a.position + b.position) * 0.5f,
            normal = (a.normal + b.normal).normalized,
            tangent = (a.tangent + b.tangent) * 0.5f,
            uv = (a.uv + b.uv) * 0.5f,
        };

        // side が 1 なら外側、-1 なら内側を残す。
        static void Clip(Triangle t, Func<Vertex, float> outside, float side, List<Triangle> result, List<(Vector3 from, Vector3 to)> rim)
        {
            var corners = new[] { t.a, t.b, t.c };
            var (polygon, crossings) = (new List<Vertex>(), new List<Vector3>());
            for (var i = 0; i < 3; i++)
            {
                var (a, b) = (corners[i], corners[(i + 1) % 3]);
                var (da, db) = (outside(a), outside(b));
                if (da * side >= 0f) polygon.Add(a);
                if (da >= 0f == db >= 0f) continue;
                // 外側と内側で同じ点になるよう、辺の向きを揃えてから交点を求める。
                var edge = da >= 0f ? Mix(a, b, da / (da - db)) : Mix(b, a, db / (db - da));
                polygon.Add(edge);
                crossings.Add(edge.position);
            }
            if (crossings.Count == 2) rim?.Add((crossings[0], crossings[1]));
            for (var i = 2; i < polygon.Count; i++) result.Add(new Triangle { a = polygon[0], b = polygon[i - 1], c = polygon[i] });
        }

        // 切り口の線分を、端が一致する順につないで、輪にする。中心から見た角度の順に並べると、前の口の断面にかかる入り組んだ縁で、順番が入れ替わる。
        static IEnumerable<List<Vector3>> Loops(List<(Vector3 from, Vector3 to)> rim)
        {
            var left = new List<(Vector3 from, Vector3 to)>(rim);
            while (left.Count > 0)
            {
                var loop = new List<Vector3> { left[0].from, left[0].to };
                left.RemoveAt(0);
                while (left.Count > 0)
                {
                    float Gap((Vector3 from, Vector3 to) s) => Mathf.Min(Vector3.Distance(s.from, loop[^1]), Vector3.Distance(s.to, loop[^1]));
                    var next = left.OrderBy(Gap).First();
                    if (Gap(next) > 1e-5f) break;
                    left.Remove(next);
                    loop.Add(Vector3.Distance(next.from, loop[^1]) < Vector3.Distance(next.to, loop[^1]) ? next.to : next.from);
                }
                if (Vector3.Distance(loop[0], loop[^1]) < 1e-5f) loop.RemoveAt(loop.Count - 1);
                else Debug.LogWarning($"[SnackCut] 切り口の輪が閉じていない（{loop.Count} 点、すき間 {Vector3.Distance(loop[0], loop[^1]) * 1000f:F2} mm）");
                if (loop.Count > 2) yield return loop;
            }
        }

        static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        // 縁が回る向き。面の向きを、縁の回る向きで決める。法線との近さで決めると、縁が楕円体の赤道を越える所で裏返る。
        static float Turn(List<Vector3> loop, Vector2 middle) =>
            Mathf.Sign(Enumerable.Range(0, loop.Count).Sum(i => Cross((Vector2)loop[i] - middle, (Vector2)loop[(i + 1) % loop.Count] - middle)));

        // 縁の全部を見通せる点。三日月に近い切り口では、外接する四角の中心から扇の形に張ると、面が折り返す。
        static Vector2 Hub(List<Vector3> loop, Vector2 middle, float turn)
        {
            var edges = Enumerable.Range(0, loop.Count).Select(i => (a: (Vector2)loop[i], b: (Vector2)loop[(i + 1) % loop.Count])).ToArray();
            var longs = edges.Where(e => Vector2.Distance(e.a, e.b) > 0.0001f).ToArray();
            float Room(Vector2 p) => longs.Min(e => turn * Cross(e.b - e.a, p - e.a) / Vector2.Distance(e.a, e.b));
            var half = new Vector2(loop.Max(p => Mathf.Abs(p.x - middle.x)), loop.Max(p => Mathf.Abs(p.y - middle.y)));
            var grid = Enumerable.Range(-10, 21).Select(i => i / 10f).ToArray();
            return grid.SelectMany(x => grid.Select(y => middle + new Vector2(x * half.x, y * half.y))).OrderByDescending(Room).First();
        }

        // 切り口を、縁から中心へ輪を重ねてふさぐ。本体と塊に、逆向きの同じ面を足す。
        static void Cap(List<Vector3> rim, AvatarProfile.SnackCut cut, AvatarProfile.SnackMorsel bite, Quaternion inverse, List<Triangle> rest, List<Triangle> taken)
        {
            var loop = rim.Select(p => inverse * (p - bite.center)).ToList();
            var middle = new Vector2((loop.Min(p => p.x) + loop.Max(p => p.x)) / 2f, (loop.Min(p => p.y) + loop.Max(p => p.y)) / 2f);
            var turn = Turn(loop, middle);
            var hub = Hub(loop, middle, turn);
            // 断面の絵の縦は、お菓子の厚み（y）の向き。
            var thick = inverse * Vector3.up;
            var down = new Vector2(thick.x, thick.y).normalized;
            var across = new Vector2(down.y, -down.x);
            var half = new Vector2(loop.Max(p => Mathf.Abs(Vector2.Dot((Vector2)p - middle, across))), loop.Max(p => Mathf.Abs(Vector2.Dot((Vector2)p - middle, down))));
            Vertex Point(int i, int ring, float side)
            {
                var ratio = ring / (float)Rings;
                var p = Vector2.Lerp(hub, loop[i % loop.Count], ratio);
                var unit = new Vector2(p.x / bite.radii.x, p.y / bite.radii.y);
                var z = Mathf.Sqrt(Mathf.Max(0f, 1f - unit.sqrMagnitude));
                var normal = new Vector3(unit.x / bite.radii.x, unit.y / bite.radii.y, z / bite.radii.z).normalized;
                var offset = p - middle;
                var at = cut.round ? (p - hub).normalized * ratio : new Vector2(Vector2.Dot(offset, across) / half.x, Vector2.Dot(offset, down) / half.y);
                return new Vertex
                {
                    // 縁は、外側の面と同じ点を使う。楕円体の上に置きなおすと、ずれた分のすき間から奥が見える。
                    position = ring == Rings ? rim[i % rim.Count] : bite.center + bite.axes * new Vector3(p.x, p.y, z * bite.radii.z),
                    normal = bite.axes * normal * side,
                    tangent = new Vector4(1f, 0f, 0f, 1f),
                    uv = cut.section + at * (Tile * 0.49f),
                };
            }
            void Add(List<Triangle> to, float side)
            {
                void Face(Vertex a, Vertex b, Vertex c) => to.Add(turn * side > 0f ? new Triangle { a = a, b = b, c = c } : new Triangle { a = a, b = c, c = b });
                for (var i = 0; i < loop.Count; i++)
                    for (var ring = 0; ring < Rings; ring++)
                    {
                        var (a, b, c, d) = (Point(i, ring, side), Point(i + 1, ring, side), Point(i, ring + 1, side), Point(i + 1, ring + 1, side));
                        Face(a, c, d);
                        if (ring > 0) Face(a, d, b);
                    }
            }
            Add(taken, 1f);
            Add(rest, -1f);
        }
    }
}
