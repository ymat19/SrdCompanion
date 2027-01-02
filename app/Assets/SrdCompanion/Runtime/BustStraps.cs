using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // ルームウェアのインナーの、布に隠れた肩紐の下端と、編み上げの紐の上端を、布の内側へ 2 mm 動かす。素材の肩紐の下端は、布の
    // 内側 0.7〜3.7 mm の位置にあり、座る読書などで胸の揺れ骨が曲がると、布を突き抜けて、黒い点に見える。1 mm では、胸が大きく曲がったときに残る。
    // 紐の重みを、最も近い布の重みにそろえても、突き抜ける。VRM を変えない理由は、JacketWeights と同じである。Unity と UniVRM に、
    // 服の部分どうしの突き抜けを直す機能は無い。
    static class BustStraps
    {
        const float Depth = 0.002f;
        // 位置は、ブレンドシェイプ clothMorph を当てた形の、メッシュの座標（m）。
        // 肩紐は、最も高い点が ShoulderTop より上の部分で、前側の、ShoulderEnd より下の、いちばん下の輪だけを動かす。1 つ上の輪は 1.073 より上にある。
        const float ShoulderTop = 1.15f, ShoulderEnd = 1.066f;
        // 編み上げの紐は、最も高い点が LaceBottom と LaceTop の間にある部分で、LaceFrom から動かし始め、LaceTo で Depth だけ動かす。
        // 布の外に見えているのは、0.931 までである。
        const float LaceBottom = 0.9f, LaceTop = 1f, LaceFrom = 0.932f, LaceTo = 0.942f;

        public static void Tuck(GameObject avatar, AvatarProfile.Bust bust)
        {
            var watch = Stopwatch.StartNew();
            // 色違いのインナーは、同じ形のメッシュである。
            Vector3[] before = null, after = null;
            var moved = 0;
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => bust.cloths.Contains(r.name)))
            {
                var mesh = renderer.sharedMesh;
                var morph = mesh.GetBlendShapeIndex(bust.clothMorph);
                if (morph < 0)
                {
                    Debug.LogWarning($"[BustStraps] メッシュ {renderer.name} に、ブレンドシェイプ {bust.clothMorph} が見つからない");
                    continue;
                }
                var vertices = mesh.vertices;
                if (before == null || !before.SequenceEqual(vertices)) (before, (after, moved)) = (vertices, Tucked(mesh, vertices, morph));
                if (moved == 0) Debug.LogWarning($"[BustStraps] メッシュ {renderer.name} に、動かす紐の端が見つからない");
                else mesh.vertices = after;
            }
            Debug.Log($"[BustStraps] 布に隠れた紐の端の {moved} 点を内側へ動かした（{watch.ElapsedMilliseconds} ms）");
        }

        static (Vector3[] vertices, int moved) Tucked(Mesh mesh, Vector3[] vertices, int morph)
        {
            var deltas = new Vector3[vertices.Length];
            mesh.GetBlendShapeFrameVertices(morph, mesh.GetBlendShapeFrameCount(morph) - 1, deltas, null, null);
            // UV の境目で分かれた頂点を別々に動かすと裂けるので、同じ位置（0.01 mm 単位）の頂点は 1 つの点として扱う。
            var index = new Dictionary<Vector3Int, int>();
            var positions = new List<Vector3>();
            var point = new int[vertices.Length];
            for (var i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i] + deltas[i];
                var key = Vector3Int.RoundToInt(p * 1e5f);
                if (!index.TryGetValue(key, out point[i]))
                {
                    index[key] = point[i] = positions.Count;
                    positions.Add(p);
                }
            }
            var triangles = mesh.triangles;
            if (triangles.Length == 0) return (vertices, 0);
            var parts = Parts(JacketWeights.Neighbors(triangles, point, positions.Count));
            // 布は、三角形が最も多い部分。
            var cloth = Enumerable.Range(0, triangles.Length / 3).GroupBy(t => parts[point[triangles[3 * t]]]).OrderByDescending(g => g.Count()).First();
            var faces = cloth.Select(t => (a: positions[point[triangles[3 * t]]], b: positions[point[triangles[3 * t + 1]]], c: positions[point[triangles[3 * t + 2]]])).ToArray();
            var tops = new Dictionary<int, float>();
            for (var i = 0; i < positions.Count; i++)
                tops[parts[i]] = tops.TryGetValue(parts[i], out var top) ? Mathf.Max(top, positions[i].y) : positions[i].y;

            var moves = new Vector3[positions.Count];
            var moved = 0;
            for (var i = 0; i < positions.Count; i++)
            {
                if (parts[i] == cloth.Key) continue;
                var (p, top) = (positions[i], tops[parts[i]]);
                var amount = top > ShoulderTop ? (p.z > 0f && p.y < ShoulderEnd ? 1f : 0f)
                    : top > LaceBottom && top < LaceTop ? JacketWeights.Ramp(LaceFrom, LaceTo, p.y) : 0f;
                if (amount <= 0f) continue;
                var (distance, outward) = Nearest(p, faces);
                // 布の外に見えている紐は動かさない。
                if (distance >= 0f) continue;
                moves[i] = -Depth * amount * outward;
                moved++;
            }
            return (vertices.Select((v, i) => v + moves[point[i]]).ToArray(), moved);
        }

        // 点ごとの、面でつながった部分の番号。
        static int[] Parts(int[][] neighbors)
        {
            var parts = Enumerable.Repeat(-1, neighbors.Length).ToArray();
            var next = new Stack<int>();
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i] >= 0) continue;
                parts[i] = i;
                next.Push(i);
                while (next.Count > 0)
                    foreach (var j in neighbors[next.Pop()])
                    {
                        if (parts[j] >= 0) continue;
                        parts[j] = i;
                        next.Push(j);
                    }
            }
            return parts;
        }

        // p に最も近い布の面から、外へ測った距離（布の内側なら負）と、その面の外向きの法線。
        static (float distance, Vector3 outward) Nearest(Vector3 p, (Vector3 a, Vector3 b, Vector3 c)[] faces)
        {
            var (best, distance, outward) = (float.PositiveInfinity, 0f, Vector3.zero);
            foreach (var (a, b, c) in faces)
            {
                var bary = BustWeights.Closest(p, a, b, c);
                var offset = p - (a * bary.x + b * bary.y + c * bary.z);
                if (offset.sqrMagnitude >= best) continue;
                (best, outward) = (offset.sqrMagnitude, Vector3.Cross(b - a, c - a).normalized);
                distance = Vector3.Dot(offset, outward);
            }
            return (distance, outward);
        }
    }
}
