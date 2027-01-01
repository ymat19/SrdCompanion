using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // ルームウェアのインナーの、胸の揺れ骨の重みを、肌の重みに合わせる。素材の重みは、ブレンドシェイプ innna_.big を当てる前の小さい形に
    // 合わせてあり、胸の下の布には胸の骨の重みが無い。そのまま胸の骨を縮めると、胸の下の布だけが元の大きさで残って垂れる。
    // innna_.big を 100 より下げて縮めると、肌が布の前に出る。Unity と UniVRM に、重みを別のメッシュからコピーする機能は無い。
    // VRM を変えない理由は、JacketWeights と同じである。
    static class BustWeights
    {
        const int Influences = 4;
        // 肌の重みをコピーする範囲（m）。背の高さと、中心からの幅。
        const float Bottom = 0.85f, Top = 1.2f, Side = 0.17f;
        // 胸の下の、肌から離れた布は、重みをならす。ならさないと、胸と腹の境目の布だけが伸びて、模様が引き伸ばされる。
        // 胸の前までならすと、大きくしたときに肌が布の前に出る。
        const int Smoothing = 40;
        const float Near = 0.006f, Far = 0.02f, SmoothBelow = 0.96f, KeepAbove = 1f;

        public static void Fit(GameObject avatar, AvatarProfile.Bust bust)
        {
            var watch = Stopwatch.StartNew();
            var renderers = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var body = renderers.FirstOrDefault(r => r.name == bust.body);
            if (body == null)
            {
                Debug.LogWarning($"[BustWeights] メッシュ {bust.body} が見つからない");
                return;
            }
            var soft = body.bones.Where(b => bust.bones.Any(name => IsUnder(b, name))).ToArray();
            var skin = Skin(body, soft);
            // 色違いの服は、同じ形と骨のメッシュである。
            var done = new List<(Vector3[] vertices, Transform[] bones, BoneWeight[] weights)>();
            foreach (var name in bust.cloths)
            {
                var renderer = renderers.FirstOrDefault(r => r.name == name);
                var morph = renderer != null ? renderer.sharedMesh.GetBlendShapeIndex(bust.clothMorph) : -1;
                if (morph < 0)
                {
                    Debug.LogWarning($"[BustWeights] メッシュ {name} か、ブレンドシェイプ {bust.clothMorph} が見つからない");
                    continue;
                }
                var (mesh, bones) = (renderer.sharedMesh, renderer.bones);
                var vertices = mesh.vertices;
                var weights = done.FirstOrDefault(d => d.vertices.SequenceEqual(vertices) && d.bones.SequenceEqual(bones)).weights;
                if (weights == null) done.Add((vertices, bones, weights = Fit(mesh, vertices, morph, bones, soft, skin)));
                mesh.boneWeights = weights;
            }
            Debug.Log($"[BustWeights] {string.Join("、", bust.cloths)} の重みを肌に合わせた（{watch.ElapsedMilliseconds} ms）");
        }

        static bool IsUnder(Transform bone, string root)
        {
            for (var b = bone; b != null; b = b.parent) if (b.name == root) return true;
            return false;
        }

        struct Triangle
        {
            public Vector3 a, b, c, min, max;
            // 頂点ごとの、soft の骨の重み。
            public float[] wa, wb, wc;
        }

        static Triangle[] Skin(SkinnedMeshRenderer body, Transform[] soft)
        {
            var (vertices, source, bones, triangles) = (body.sharedMesh.vertices, body.sharedMesh.boneWeights, body.bones, body.sharedMesh.triangles);
            var at = soft.Select(s => System.Array.IndexOf(bones, s)).ToArray();
            var weights = new float[vertices.Length][];
            float[] Weights(int i)
            {
                if (weights[i] != null) return weights[i];
                var all = JacketWeights.Read(source[i], bones.Length);
                return weights[i] = at.Select(b => all[b]).ToArray();
            }
            var skin = new List<Triangle>();
            for (var t = 0; t < triangles.Length; t += 3)
            {
                var (i, j, k) = (triangles[t], triangles[t + 1], triangles[t + 2]);
                var (a, b, c) = (vertices[i], vertices[j], vertices[k]);
                var (min, max) = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
                if (max.y < Bottom || min.y > Top || min.x > Side || max.x < -Side) continue;
                skin.Add(new Triangle { a = a, b = b, c = c, min = min, max = max, wa = Weights(i), wb = Weights(j), wc = Weights(k) });
            }
            return skin.ToArray();
        }

        static BoneWeight[] Fit(Mesh mesh, Vector3[] vertices, int morph, Transform[] bones, Transform[] soft, Triangle[] skin)
        {
            var deltas = new Vector3[vertices.Length];
            mesh.GetBlendShapeFrameVertices(morph, mesh.GetBlendShapeFrameCount(morph) - 1, deltas, null, null);

            // UV の境目で分かれた頂点に違う重みを付けると、そこで布が裂けるので、同じ位置の頂点は 1 つの点として扱う。
            var index = new Dictionary<Vector3, int>();
            var point = vertices.Select((v, n) => index.TryGetValue(v + deltas[n], out var i) ? i : index[v + deltas[n]] = index.Count).ToArray();
            var positions = index.Keys.ToArray();
            var weights = new float[positions.Length][];
            var amounts = new float[positions.Length];
            for (var i = 0; i < positions.Length; i++)
            {
                var p = positions[i];
                weights[i] = new float[soft.Length];
                if (p.y < Bottom || p.y > Top) continue;
                var distance = Nearest(p, skin, weights[i]);
                amounts[i] = JacketWeights.Ramp(Near, Far, distance) * (1f - JacketWeights.Ramp(SmoothBelow, KeepAbove, p.y));
            }
            Smooth(weights, amounts, JacketWeights.Neighbors(mesh.triangles, point, positions.Length));

            var at = soft.Select(s => System.Array.IndexOf(bones, s)).ToArray();
            var source = mesh.boneWeights;
            return source.Select((w, i) => Write(JacketWeights.Read(w, bones.Length), at, weights[point[i]], w)).ToArray();
        }

        // 最も近い肌の面の、いちばん近い点の重みを into に書き、そこまでの距離を返す。
        static float Nearest(Vector3 p, Triangle[] skin, float[] into)
        {
            var best = float.PositiveInfinity;
            var (found, weight) = (0, Vector3.zero);
            for (var i = 0; i < skin.Length; i++)
            {
                ref var t = ref skin[i];
                if ((Vector3.Max(Vector3.Max(t.min - p, p - t.max), Vector3.zero)).sqrMagnitude >= best) continue;
                var bary = Closest(p, t.a, t.b, t.c);
                var d = (t.a * bary.x + t.b * bary.y + t.c * bary.z - p).sqrMagnitude;
                if (d < best) (best, found, weight) = (d, i, bary);
            }
            if (float.IsInfinity(best)) return 0f;
            var near = skin[found];
            for (var b = 0; b < into.Length; b++) into[b] = near.wa[b] * weight.x + near.wb[b] * weight.y + near.wc[b] * weight.z;
            return Mathf.Sqrt(best);
        }

        // 三角形の中で p に最も近い点の、重心座標（Christer Ericson「Real-Time Collision Detection」5.1.5）。
        static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            var (ab, ac, ap) = (b - a, c - a, p - a);
            var (d1, d2) = (Vector3.Dot(ab, ap), Vector3.Dot(ac, ap));
            if (d1 <= 0f && d2 <= 0f) return new Vector3(1f, 0f, 0f);
            var bp = p - b;
            var (d3, d4) = (Vector3.Dot(ab, bp), Vector3.Dot(ac, bp));
            if (d3 >= 0f && d4 <= d3) return new Vector3(0f, 1f, 0f);
            var vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return new Vector3(1f - d1 / (d1 - d3), d1 / (d1 - d3), 0f);
            var cp = p - c;
            var (d5, d6) = (Vector3.Dot(ab, cp), Vector3.Dot(ac, cp));
            if (d6 >= 0f && d5 <= d6) return new Vector3(0f, 0f, 1f);
            var vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return new Vector3(1f - d2 / (d2 - d6), 0f, d2 / (d2 - d6));
            var va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
            {
                var w = (d4 - d3) / (d4 - d3 + (d5 - d6));
                return new Vector3(0f, 1f - w, w);
            }
            var sum = va + vb + vc;
            return new Vector3(va / sum, vb / sum, vc / sum);
        }

        static void Smooth(float[][] weights, float[] amounts, int[][] neighbors)
        {
            var targets = Enumerable.Range(0, weights.Length).Where(i => amounts[i] > 0f && neighbors[i].Length > 0).ToArray();
            var next = targets.Select(i => new float[weights[i].Length]).ToArray();
            for (var n = 0; n < Smoothing; n++)
            {
                for (var k = 0; k < targets.Length; k++)
                {
                    var i = targets[k];
                    for (var b = 0; b < next[k].Length; b++) next[k][b] = weights[i][b] * (1f - amounts[i]);
                    foreach (var j in neighbors[i])
                        for (var b = 0; b < next[k].Length; b++) next[k][b] += weights[j][b] * amounts[i] / neighbors[i].Length;
                }
                for (var k = 0; k < targets.Length; k++) (weights[targets[k]], next[k]) = (next[k], weights[targets[k]]);
            }
        }

        // 胸の骨の重みを置き換え、ほかの骨の重みは、残りの割合に縮める。胸の骨だけに付いていた頂点は、置き換える前のままにする。
        static BoneWeight Write(float[] all, int[] soft, float[] weights, BoneWeight original)
        {
            foreach (var b in soft) if (b >= 0) all[b] = 0f;
            var rest = all.Sum();
            if (rest <= 0f) return original;
            var share = 1f - weights.Sum();
            for (var b = 0; b < all.Length; b++) all[b] *= share / rest;
            for (var s = 0; s < soft.Length; s++) if (soft[s] >= 0) all[soft[s]] = weights[s];
            var kept = Enumerable.Range(0, all.Length).Where(b => all[b] > 0f).OrderByDescending(b => all[b]).Take(Influences).ToList();
            var total = kept.Sum(b => all[b]);
            (int bone, float weight) At(int n) => n < kept.Count ? (kept[n], all[kept[n]] / total) : (0, 0f);
            var (w0, w1, w2, w3) = (At(0), At(1), At(2), At(3));
            return new BoneWeight
            {
                boneIndex0 = w0.bone, weight0 = w0.weight,
                boneIndex1 = w1.bone, weight1 = w1.weight,
                boneIndex2 = w2.bone, weight2 = w2.weight,
                boneIndex3 = w3.bone, weight3 = w3.weight,
            };
        }
    }
}
