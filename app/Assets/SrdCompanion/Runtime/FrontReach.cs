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
            public Vector3[] points;
            public Bounds range;
        }

        readonly (Transform node, Part[] parts)[] nodes;

        // outfit は、着ている服。服を選べないアバターでは null。
        public FrontReach(GameObject avatar, AvatarProfile.Outfit outfit)
        {
            var moving = new HashSet<(string mesh, string shape)>();
            if (outfit != null)
            {
                moving.UnionWith(outfit.toggles.SelectMany(t => t.morphs).Select(m => (m.mesh, m.name)));
                moving.UnionWith(outfit.gimmicks.Select(g => (g.mesh, g.name)));
            }
            nodes = avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => Parts(r, moving)).GroupBy(x => x.node, x => x.part).Select(g => (g.Key, g.ToArray())).ToArray();
        }

        static IEnumerable<(Transform node, Part part)> Parts(Renderer renderer, HashSet<(string mesh, string shape)> moving)
        {
            if (renderer is not SkinnedMeshRenderer skin || skin.sharedMesh == null || skin.bones.Length == 0) return new[] { (renderer.transform, new Part { renderer = renderer }) };
            var mesh = skin.sharedMesh;
            var (bones, bindposes, shaped) = (skin.bones, mesh.bindposes, Shaped(skin, moving));
            var points = bones.Select(_ => new HashSet<Vector3>()).ToArray();
            using var counts = mesh.GetBonesPerVertex();
            using var weights = mesh.GetAllBoneWeights();
            var next = 0;
            for (var v = 0; v < counts.Length; v++)
                for (var end = next + counts[v]; next < end; next++)
                    if (weights[next].weight > 0f)
                        foreach (var vertices in shaped) points[weights[next].boneIndex].Add(bindposes[weights[next].boneIndex].MultiplyPoint3x4(vertices[v]));
            return bones.Select((bone, i) => (bone, part: new Part { renderer = renderer, points = points[i].ToArray() }))
                .Where(x => x.bone != null && x.part.points.Length > 0)
                .Select(x => { x.part.range = GeometryUtility.CalculateBounds(x.part.points, Matrix4x4.identity); return x; }).ToArray();
        }

        // いまのブレンドシェイプの重みを足した頂点。moving は、着ている間に重みが変わる物で、0 のときと 100 のときの頂点を両方返す。途中の
        // 頂点は、その間にある。重みが変わるたびに数え直さないのは、数え直しに 1 フレームより長くかかり、切り替えの途中で止まるため。
        // BakeMesh を使わないのは、骨で動かしたあとの頂点を返すため。
        static Vector3[][] Shaped(SkinnedMeshRenderer skin, HashSet<(string mesh, string shape)> moving)
        {
            var mesh = skin.sharedMesh;
            var delta = new Vector3[mesh.vertexCount];
            var shaped = new[] { mesh.vertices };
            for (var shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                var moves = moving.Contains((skin.name, mesh.GetBlendShapeName(shape)));
                var weight = moves ? 100f : skin.GetBlendShapeWeight(shape);
                if (weight == 0f) continue;
                var last = mesh.GetBlendShapeFrameCount(shape) - 1;
                mesh.GetBlendShapeFrameVertices(shape, last, delta, null, null);
                weight /= mesh.GetBlendShapeFrameWeight(shape, last);
                var moved = shaped.Select(vertices => vertices.Select((p, v) => p + delta[v] * weight).ToArray()).ToArray();
                shaped = moves ? shaped.Concat(moved).ToArray() : moved;
            }
            return shaped;
        }

        // 面を越えている物に、いまの時刻を付ける。
        public void Crossing(Plane front, Dictionary<Renderer, float> crossedAt)
        {
            foreach (var (node, parts) in nodes)
            {
                Plane? local = null;
                foreach (var part in parts)
                {
                    if (!part.renderer.enabled || !part.renderer.gameObject.activeInHierarchy || (crossedAt.TryGetValue(part.renderer, out var time) && time == Time.time)) continue;
                    var plane = local ??= Local(front, node.localToWorldMatrix);
                    if (Crosses(plane, part.points == null ? part.renderer.localBounds : part.range) && (part.points == null || Crosses(plane, part.points))) crossedAt[part.renderer] = Time.time;
                }
            }
        }

        // node の座標での面。法線の長さは 1 にしない。距離の符号だけを使うため。
        static Plane Local(Plane front, Matrix4x4 matrix)
        {
            var row = matrix.transpose * new Vector4(front.normal.x, front.normal.y, front.normal.z, front.distance);
            return new Plane { normal = row, distance = row.w };
        }

        static bool Crosses(Plane plane, Bounds range)
        {
            var (n, e) = (plane.normal, range.extents);
            return plane.GetDistanceToPoint(range.center) < Mathf.Abs(n.x) * e.x + Mathf.Abs(n.y) * e.y + Mathf.Abs(n.z) * e.z;
        }

        static bool Crosses(Plane plane, Vector3[] points)
        {
            foreach (var point in points) if (plane.GetDistanceToPoint(point) < 0f) return true;
            return false;
        }
    }
}
