using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 付属のメッシュの最後の 1 口（Bite_*_3）は、キャンディでは残りの円盤の全部（約 7 cm）、バナナでは長さ約 6 cm で、口（幅は約 3 cm）に入らない。
    // 口に入る大きさの円だけを最後の 1 口に残し、外側は本体の骨に付けて、食べ残しにする。縮めたり、口からはみ出したまま消したりすると、
    // 口元で小さくなるのが見えたため（Item 88）。付属のメッシュは購入した素材なので、切ったメッシュは Generated にだけ作る。
    static class SnackLastBite
    {
        const int Sides = 16;

        struct Vertex
        {
            public Vector3 position;
            public Vector3 normal;
            public Vector4 tangent;
            public Vector2 uv;
        }

        public static void Cut(GameObject prop, AvatarProfile.SnackLastBite cut)
        {
            var renderer = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
            var body = Bone(renderer, prop, cut.body);
            var piece = Bone(renderer, prop, cut.piece);
            var mesh = UnityEngine.Object.Instantiate(renderer.sharedMesh);
            var weights = mesh.boneWeights.ToList();
            var (positions, normals, tangents, uvs) = (mesh.vertices, mesh.normals, mesh.tangents, mesh.uv);
            var vertices = Enumerable.Range(0, positions.Length)
                .Select(i => new Vertex { position = positions[i], normal = normals[i], tangent = tangents[i], uv = uvs[i] }).ToList();
            var bind = mesh.bindposes[body];
            var toMesh = bind.inverse;
            // 円の縁の各辺の、外向きの面。お菓子の骨の座標では、円盤の軸が z である。
            var planes = Enumerable.Range(0, Sides).Select(i => (i + 0.5f) * 2f * Mathf.PI / Sides)
                .Select(a => new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f)).ToArray();
            var reach = cut.radius * Mathf.Cos(Mathf.PI / Sides);
            float Outside(Vertex v, int plane) => Vector3.Dot(bind.MultiplyPoint3x4(v.position) - cut.center, planes[plane]) - reach;

            var triangles = new List<int>();
            var rims = planes.Select(_ => new List<Vertex>()).ToArray();
            var old = mesh.triangles;
            void Add(List<Vertex> polygon, int bone)
            {
                if (polygon.Count < 3) return;
                var first = vertices.Count;
                vertices.AddRange(polygon);
                weights.AddRange(polygon.Select(_ => new BoneWeight { boneIndex0 = bone, weight0 = 1f }));
                for (var i = 2; i < polygon.Count; i++) triangles.AddRange(new[] { first, first + i - 1, first + i });
            }
            for (var t = 0; t < old.Length; t += 3)
            {
                if (Enumerable.Range(t, 3).Any(i => weights[old[i]].boneIndex0 != piece))
                {
                    triangles.AddRange(new[] { old[t], old[t + 1], old[t + 2] });
                    continue;
                }
                var inside = new List<Vertex> { vertices[old[t]], vertices[old[t + 1]], vertices[old[t + 2]] };
                for (var p = 0; p < Sides && inside.Count > 0; p++)
                {
                    Add(Clip(inside, v => -Outside(v, p), null), body);
                    inside = Clip(inside, v => Outside(v, p), rims[p]);
                }
                Add(inside, piece);
            }
            for (var p = 0; p < Sides; p++)
            {
                // 辺の両端は、隣の辺で切る。
                var rim = rims[p].Where(v => Enumerable.Range(0, Sides).All(q => q == p || Outside(v, q) < 1e-5f)).ToList();
                var wall = Hull(rim, v => bind.MultiplyPoint3x4(v.position), planes[p]);
                var normal = toMesh.MultiplyVector(planes[p]).normalized;
                List<Vertex> Face(Vector3 n) => wall.Select(v => new Vertex { position = v.position, normal = n, tangent = v.tangent, uv = cut.capUv }).ToList();
                Add(Face(normal), piece);
                Add(Enumerable.Reverse(Face(-normal)).ToList(), body);
            }
            mesh.SetTriangles(Array.Empty<int>(), 0);
            mesh.SetVertices(vertices.Select(v => v.position).ToList());
            mesh.SetNormals(vertices.Select(v => v.normal).ToList());
            mesh.SetTangents(vertices.Select(v => v.tangent).ToList());
            mesh.SetUVs(0, vertices.Select(v => v.uv).ToList());
            mesh.boneWeights = weights.ToArray();
            mesh.SetTriangles(triangles, 0);
            AssetDatabase.CreateAsset(mesh, $"{SceneBuilder.GeneratedDirectory}/LastBite_{prop.transform.Find(cut.piece).name}.asset");
            renderer.sharedMesh = mesh;
            Debug.Log($"[SnackLastBite] {cut.piece}: 三角形 {old.Length / 3} → {triangles.Count / 3} 個、断面の辺 {rims.Count(r => r.Count > 0)}");
        }

        static int Bone(SkinnedMeshRenderer renderer, GameObject prop, string path)
        {
            var index = Array.IndexOf(renderer.bones, prop.transform.Find(path));
            return index >= 0 ? index : throw new InvalidOperationException($"食べるお菓子の骨 {path} が無い");
        }

        // 多角形のうち、side が 0 以下の側（Sutherland–Hodgman）。切り口の頂点を rim に足す。
        static List<Vertex> Clip(List<Vertex> polygon, Func<Vertex, float> side, List<Vertex> rim)
        {
            var result = new List<Vertex>();
            for (var i = 0; i < polygon.Count; i++)
            {
                var (a, b) = (polygon[i], polygon[(i + 1) % polygon.Count]);
                var (da, db) = (side(a), side(b));
                if (da <= 0f) result.Add(a);
                if (da <= 0f == db <= 0f) continue;
                var t = da / (da - db);
                var edge = new Vertex
                {
                    position = Vector3.Lerp(a.position, b.position, t),
                    normal = Vector3.Lerp(a.normal, b.normal, t).normalized,
                    tangent = Vector4.Lerp(a.tangent, b.tangent, t),
                    uv = Vector2.Lerp(a.uv, b.uv, t),
                };
                result.Add(edge);
                rim?.Add(edge);
            }
            return result;
        }

        // 面の上の点の凸包。法線の側から見て、Unity の表（時計回り）に並べる。
        static List<Vertex> Hull(List<Vertex> points, Func<Vertex, Vector3> local, Vector3 normal)
        {
            var across = Vector3.Cross(Vector3.forward, normal);
            var flat = points.Select(v => (v, x: Vector3.Dot(local(v), across), y: local(v).z)).OrderBy(p => p.x).ThenBy(p => p.y).ToArray();
            if (flat.Length < 3) return new List<Vertex>();
            List<(Vertex v, float x, float y)> Chain(IEnumerable<(Vertex v, float x, float y)> sorted)
            {
                var chain = new List<(Vertex v, float x, float y)>();
                foreach (var p in sorted)
                {
                    while (chain.Count > 1 && (chain[^1].x - chain[^2].x) * (p.y - chain[^2].y) - (chain[^1].y - chain[^2].y) * (p.x - chain[^2].x) <= 0f) chain.RemoveAt(chain.Count - 1);
                    chain.Add(p);
                }
                chain.RemoveAt(chain.Count - 1);
                return chain;
            }
            return Chain(flat).Concat(Chain(flat.Reverse())).Select(p => p.v).ToList();
        }
    }
}
