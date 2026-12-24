using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // アバターと持ち物が、箱の手前の面より前へ出るか。頂点は、重みを持つ骨で動かした位置の間にあるので、骨の座標で固定した
    // 頂点がどれも面を越えなければ、実際の頂点も越えない。
    // Renderer.bounds を使わないのは、SkinnedMeshRenderer では全部のポーズを含む大きさで、いつも面を越えるため。updateWhenOffscreen を
    // オンにすると毎フレームの範囲になるが、軸に平行な箱なので、体を斜めにすると広がり、カリングも変わる。毎フレーム BakeMesh で頂点を
    // 数えないのは、頂点が約 14 万個あるため。
    sealed class FrontReach
    {
        // node（骨か、持ち物の Transform）の座標での、node が動かす頂点と、その範囲。
        sealed class Part
        {
            public Renderer renderer;
            public Skin skin;
            public Matrix4x4 bindpose;
            public int[] vertices;
            public Vector3[] points;
            public Bounds range;
            public readonly Dictionary<int, Morph> morphs = new();
        }

        // ブレンドシェイプの重みが 1 増えるごとに、Part の頂点が動く量。
        sealed class Morph
        {
            public int[] points;
            public Vector3[] deltas;
            public Bounds range;
        }

        // 頂点は、作ったときの重み（fitted）の位置で持つ。表情、口の動き、服のスイッチは、そのあとに重みを変えるので、変わった分を changed に入れる。
        sealed class Skin
        {
            public SkinnedMeshRenderer renderer;
            public float[] fitted;
            public Part[] parts;
            public readonly List<(int shape, float weight)> changed = new();
            readonly HashSet<int> known = new();

            // ブレンドシェイプが動かす頂点は、初めて重みが変わったときに調べる。全部を先に調べると、服を替えるたびに止まるため。
            public void Read()
            {
                changed.Clear();
                for (var shape = 0; shape < fitted.Length; shape++)
                {
                    var weight = renderer.GetBlendShapeWeight(shape) - fitted[shape];
                    if (weight == 0f) continue;
                    changed.Add((shape, weight));
                    if (known.Add(shape)) Learn(shape);
                }
            }

            void Learn(int shape)
            {
                var deltas = Deltas(renderer.sharedMesh, shape);
                var (points, moved) = (new List<int>(), new List<Vector3>());
                foreach (var part in parts)
                {
                    points.Clear();
                    moved.Clear();
                    for (var i = 0; i < part.vertices.Length; i++)
                    {
                        var delta = deltas[part.vertices[i]];
                        if (delta == Vector3.zero) continue;
                        points.Add(i);
                        moved.Add(part.bindpose.MultiplyVector(delta));
                    }
                    if (points.Count == 0) continue;
                    var array = moved.ToArray();
                    part.morphs[shape] = new Morph { points = points.ToArray(), deltas = array, range = GeometryUtility.CalculateBounds(array, Matrix4x4.identity) };
                }
            }
        }

        readonly (Transform node, Part[] parts)[] nodes;
        readonly Skin[] skins;
        readonly float[] shifts;

        public FrontReach(GameObject avatar)
        {
            var parts = avatar.GetComponentsInChildren<Renderer>(true).SelectMany(Parts).ToArray();
            nodes = parts.GroupBy(x => x.node, x => x.part).Select(g => (g.Key, g.ToArray())).ToArray();
            skins = parts.Select(x => x.part.skin).Where(s => s != null).Distinct().ToArray();
            shifts = new float[parts.Max(x => x.part.points?.Length ?? 0)];
        }

        static IEnumerable<(Transform node, Part part)> Parts(Renderer renderer)
        {
            if (renderer is not SkinnedMeshRenderer skinned || skinned.sharedMesh == null || skinned.bones.Length == 0) return new[] { (renderer.transform, new Part { renderer = renderer }) };
            var mesh = skinned.sharedMesh;
            var (bones, bindposes, fitted) = (skinned.bones, mesh.bindposes, mesh.vertices);
            var skin = new Skin { renderer = skinned, fitted = Enumerable.Range(0, mesh.blendShapeCount).Select(skinned.GetBlendShapeWeight).ToArray() };
            // BakeMesh を使わないのは、骨で動かしたあとの頂点を返すため。
            for (var shape = 0; shape < skin.fitted.Length; shape++)
            {
                if (skin.fitted[shape] == 0f) continue;
                var deltas = Deltas(mesh, shape);
                for (var v = 0; v < fitted.Length; v++) fitted[v] += deltas[v] * skin.fitted[shape];
            }
            var vertices = bones.Select(_ => new List<int>()).ToArray();
            using var counts = mesh.GetBonesPerVertex();
            using var weights = mesh.GetAllBoneWeights();
            var next = 0;
            for (var v = 0; v < counts.Length; v++)
                for (var end = next + counts[v]; next < end; next++)
                    if (weights[next].weight > 0f) vertices[weights[next].boneIndex].Add(v);
            var parts = bones.Select((bone, i) => (bone, part: new Part { renderer = renderer, skin = skin, bindpose = bindposes[i], vertices = vertices[i].ToArray() }))
                .Where(x => x.bone != null && x.part.vertices.Length > 0).ToArray();
            foreach (var (_, part) in parts)
            {
                part.points = part.vertices.Select(v => part.bindpose.MultiplyPoint3x4(fitted[v])).ToArray();
                part.range = GeometryUtility.CalculateBounds(part.points, Matrix4x4.identity);
            }
            skin.parts = parts.Select(x => x.part).ToArray();
            return parts;
        }

        static Vector3[] Deltas(Mesh mesh, int shape)
        {
            var deltas = new Vector3[mesh.vertexCount];
            var last = mesh.GetBlendShapeFrameCount(shape) - 1;
            mesh.GetBlendShapeFrameVertices(shape, last, deltas, null, null);
            var weight = mesh.GetBlendShapeFrameWeight(shape, last);
            for (var v = 0; v < deltas.Length; v++) deltas[v] /= weight;
            return deltas;
        }

        // 面を越えている物に、いまの時刻を付ける。
        public void Crossing(Plane front, Dictionary<Renderer, float> crossedAt)
        {
            foreach (var skin in skins) if (Drawn(skin.renderer)) skin.Read();
            foreach (var (node, parts) in nodes)
            {
                Plane? local = null;
                foreach (var part in parts)
                {
                    if (!Drawn(part.renderer) || (crossedAt.TryGetValue(part.renderer, out var time) && time == Time.time)) continue;
                    if (Crosses(local ??= Local(front, node.localToWorldMatrix), part)) crossedAt[part.renderer] = Time.time;
                }
            }
        }

        static bool Drawn(Renderer renderer) => renderer.enabled && renderer.gameObject.activeInHierarchy;

        // node の座標での面。法線の長さは 1 にしない。距離の符号だけを使うため。
        static Plane Local(Plane front, Matrix4x4 matrix)
        {
            var row = matrix.transpose * new Vector4(front.normal.x, front.normal.y, front.normal.z, front.distance);
            return new Plane { normal = row, distance = row.w };
        }

        bool Crosses(Plane plane, Part part)
        {
            if (part.points == null) return plane.distance + Lowest(plane.normal, part.renderer.localBounds) < 0f;
            var (lowest, moved) = (plane.distance + Lowest(plane.normal, part.range), false);
            foreach (var (shape, weight) in part.skin.changed)
            {
                if (!part.morphs.TryGetValue(shape, out var morph)) continue;
                moved = true;
                lowest += Mathf.Min(0f, Lowest(plane.normal * weight, morph.range));
            }
            if (lowest >= 0f) return false;
            var points = part.points;
            if (!moved)
            {
                foreach (var point in points) if (plane.GetDistanceToPoint(point) < 0f) return true;
                return false;
            }
            System.Array.Clear(shifts, 0, points.Length);
            foreach (var (shape, weight) in part.skin.changed)
            {
                if (!part.morphs.TryGetValue(shape, out var morph)) continue;
                var normal = plane.normal * weight;
                for (var i = 0; i < morph.points.Length; i++) shifts[morph.points[i]] += Vector3.Dot(normal, morph.deltas[i]);
            }
            for (var i = 0; i < points.Length; i++) if (plane.GetDistanceToPoint(points[i]) + shifts[i] < 0f) return true;
            return false;
        }

        // 範囲の中の点と normal の内積の、いちばん小さい値。
        static float Lowest(Vector3 normal, Bounds range)
        {
            var (n, e) = (normal, range.extents);
            return Vector3.Dot(n, range.center) - (Mathf.Abs(n.x) * e.x + Mathf.Abs(n.y) * e.y + Mathf.Abs(n.z) * e.z);
        }
    }
}
