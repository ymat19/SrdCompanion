using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // ルームウェアのインナーの、胸の揺れ骨の重みを、胸を小さくするときだけ、肌の重みに合わせる。素材の重みは、ブレンドシェイプ innna_.big を当てる前の小さい形に
    // 合わせてあり、胸の下の布には胸の骨の重みが無い。そのまま胸の骨を縮めると、胸の下の布だけが元の大きさで残って垂れる。
    // innna_.big を 100 より下げて縮めると、肌が布の前に出る。Unity と UniVRM に、重みを別のメッシュからコピーする機能は無い。
    // VRM を変えない理由は、JacketWeights と同じである。等倍以上では、
    // BustCollar が直した重みのまま使う。
    sealed class BustWeights
    {
        const int Influences = 4;
        // 肌の重みをコピーする範囲（m）。背の高さと、中心からの幅。
        const float Bottom = 0.85f, Top = 1.2f, Side = 0.17f;
        // 胸の下の、肌から離れた布は、重みをならす。ならさないと、胸と腹の境目の布だけが伸びて、模様が引き伸ばされる。
        // 胸の前の布（KeepAbove より上）は、肌の重みのまま使い、ならさない。
        const int Smoothing = 40;
        // 中央の布は、反対側の胸の骨に付けない。付けると、片方の胸だけが腕に押されたとき（listen の身振り）に、もう片方の布まで引かれて、肌が
        // 布の前に出る。骨と同じ側の、中央（x = 0）から 2 cm の位置で減らし始め、反対側へ 1 cm 入った位置で 0 にする。
        // 減らした分は、残りの胸の骨の重みに足す。足さないと、中央の布だけが胸と一緒に縮まず、踊りで胸の下の中央が四角く突き出る。
        // 前側の、胸の下より上の布は、このあと BustCollar が、左右の割合だけをなだらかに直す。
        const float SideFrom = -0.02f, SideTo = 0.01f;
        const float Near = 0.006f, Far = 0.02f, SmoothBelow = 0.96f, KeepAbove = 1f;

        // この倍率で、肌に合わせた重みに替わり終える。1 との間は、割合で混ぜる。0.7 にすると、0.8 と 0.9 でも素材の重みが残り、踊りで、
        // 胸の下の中央に小さい角が残る。
        const float FittedBelow = 0.9f;

        readonly List<(Mesh mesh, BoneWeight[] original, BoneWeight[] small)> cloths = new();
        readonly GameObject avatar;
        readonly AvatarProfile.Bust bust;
        bool fitted;
        float share;

        // size は、胸の骨の倍率。
        public void Apply(float size)
        {
            var next = Mathf.InverseLerp(1f, FittedBelow, size);
            if (next == share) return;
            share = next;
            // 起動を延ばさないよう、重みは、初めて小さくするときに求める。
            if (!fitted) Fit();
            foreach (var (mesh, original, small) in cloths)
                mesh.boneWeights = share <= 0f ? original : share >= 1f ? small : original.Select((w, i) => Mix(w, small[i], share)).ToArray();
        }

        public BustWeights(GameObject avatar, AvatarProfile.Bust bust) => (this.avatar, this.bust) = (avatar, bust);

        void Fit()
        {
            fitted = true;
            var watch = Stopwatch.StartNew();
            var renderers = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var body = renderers.FirstOrDefault(r => r.name == bust.body);
            if (body == null)
            {
                Debug.LogWarning($"[BustWeights] メッシュ {bust.body} が見つからない");
                return;
            }
            var soft = body.bones.Where(b => bust.bones.Any(name => IsUnder(b, name))).ToArray();
            var bindposes = body.sharedMesh.bindposes;
            // 骨が中央のどちら側にあるか（x の符号）。
            var sides = soft.Select(s => Mathf.Sign(bindposes[System.Array.IndexOf(body.bones, s)].inverse.m03)).ToArray();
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
                if (weights == null) done.Add((vertices, bones, weights = BustCollar.Blended(mesh, morph, bones, bust, Fit(mesh, vertices, morph, bones, soft, sides, skin))));
                cloths.Add((mesh, mesh.boneWeights, weights));
            }
            Debug.Log($"[BustWeights] {string.Join("、", bust.cloths)} の、肌に合わせた重みを求めた（{watch.ElapsedMilliseconds} ms）");
        }

        internal static bool IsUnder(Transform bone, string root)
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

        static BoneWeight[] Fit(Mesh mesh, Vector3[] vertices, int morph, Transform[] bones, Transform[] soft, float[] sides, Triangle[] skin)
        {
            var deltas = new Vector3[vertices.Length];
            mesh.GetBlendShapeFrameVertices(morph, mesh.GetBlendShapeFrameCount(morph) - 1, deltas, null, null);

            // UV の境目で分かれた頂点に違う重みを付けると、そこで布が裂けるので、同じ位置の頂点は 1 つの点として扱う。
            var index = new Dictionary<Vector3, int>();
            var point = vertices.Select((v, n) => index.TryGetValue(v + deltas[n], out var i) ? i : index[v + deltas[n]] = index.Count).ToArray();
            var positions = index.Keys.ToArray();
            var weights = new float[positions.Length][];
            var amounts = new float[positions.Length];
            var nearest = 0;
            for (var i = 0; i < positions.Length; i++)
            {
                var p = positions[i];
                weights[i] = new float[soft.Length];
                if (p.y < Bottom || p.y > Top) continue;
                var distance = Nearest(p, skin, ref nearest, weights[i]);
                amounts[i] = JacketWeights.Ramp(Near, Far, distance) * (1f - JacketWeights.Ramp(SmoothBelow, KeepAbove, p.y));
            }
            Smooth(weights, amounts, JacketWeights.Neighbors(mesh.triangles, point, positions.Length));
            for (var i = 0; i < positions.Length; i++)
            {
                var total = weights[i].Sum();
                for (var b = 0; b < soft.Length; b++) weights[i][b] *= 1f - JacketWeights.Ramp(SideFrom, SideTo, -sides[b] * positions[i].x);
                var rest = weights[i].Sum();
                if (rest < 1e-6f) continue;
                for (var b = 0; b < soft.Length; b++) weights[i][b] *= total / rest;
            }

            var at = soft.Select(s => System.Array.IndexOf(bones, s)).ToArray();
            var source = mesh.boneWeights;
            return source.Select((w, i) => Write(w, at, weights[point[i]])).ToArray();
        }

        // 最も近い肌の面の、いちばん近い点の重みを into に書き、そこまでの距離を返す。続けて調べる点は近くにあるので、前の点で見つけた面
        // （found）から始めて、ほとんどの面を、囲む箱までの距離だけで除く。
        static float Nearest(Vector3 p, Triangle[] skin, ref int found, float[] into)
        {
            if (skin.Length == 0) return 0f;
            var best = float.PositiveInfinity;
            var weight = Vector3.zero;
            var first = found;
            for (var n = -1; n < skin.Length; n++)
            {
                var i = n < 0 ? first : n;
                ref var t = ref skin[i];
                var y = Outside(p.y, t.min.y, t.max.y);
                if (y >= best) continue;
                var x = y + Outside(p.x, t.min.x, t.max.x);
                if (x >= best || x + Outside(p.z, t.min.z, t.max.z) >= best) continue;
                var bary = Closest(p, t.a, t.b, t.c);
                var d = (t.a * bary.x + t.b * bary.y + t.c * bary.z - p).sqrMagnitude;
                if (d < best) (best, found, weight) = (d, i, bary);
            }
            var near = skin[found];
            for (var b = 0; b < into.Length; b++) into[b] = near.wa[b] * weight.x + near.wb[b] * weight.y + near.wc[b] * weight.z;
            return Mathf.Sqrt(best);
        }

        // 範囲の外にはみ出た長さの 2 乗。
        static float Outside(float value, float min, float max)
        {
            var d = value < min ? min - value : value > max ? value - max : 0f;
            return d * d;
        }

        // 三角形の中で p に最も近い点の、重心座標（Christer Ericson「Real-Time Collision Detection」5.1.5）。
        internal static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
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

        // 2 つの重みを混ぜ、大きい順に 4 本を残す。
        static BoneWeight Mix(BoneWeight a, BoneWeight b, float share)
        {
            if (a == b) return a;
            System.Span<int> bones = stackalloc int[2 * Influences];
            System.Span<float> weights = stackalloc float[2 * Influences];
            var count = 0;
            Add(bones, weights, ref count, a, 1f - share);
            Add(bones, weights, ref count, b, share);
            return Largest(bones, weights, count);
        }

        static void Add(System.Span<int> bones, System.Span<float> weights, ref int count, BoneWeight w, float scale)
        {
            for (var n = 0; n < Influences; n++)
            {
                var (bone, weight) = n switch
                {
                    0 => (w.boneIndex0, w.weight0),
                    1 => (w.boneIndex1, w.weight1),
                    2 => (w.boneIndex2, w.weight2),
                    _ => (w.boneIndex3, w.weight3),
                };
                if (weight <= 0f) continue;
                var at = 0;
                while (at < count && bones[at] != bone) at++;
                if (at == count) (bones[count], weights[count++]) = (bone, 0f);
                weights[at] += weight * scale;
            }
        }

        static BoneWeight Largest(System.Span<int> bones, System.Span<float> weights, int count)
        {
            var kept = Mathf.Min(count, Influences);
            var total = 0f;
            for (var n = 0; n < kept; n++)
            {
                var largest = n;
                for (var i = n + 1; i < count; i++) if (weights[i] > weights[largest]) largest = i;
                (bones[n], bones[largest]) = (bones[largest], bones[n]);
                (weights[n], weights[largest]) = (weights[largest], weights[n]);
                total += weights[n];
            }
            return new BoneWeight
            {
                boneIndex0 = bones[0], weight0 = weights[0] / total,
                boneIndex1 = kept > 1 ? bones[1] : 0, weight1 = kept > 1 ? weights[1] / total : 0f,
                boneIndex2 = kept > 2 ? bones[2] : 0, weight2 = kept > 2 ? weights[2] / total : 0f,
                boneIndex3 = kept > 3 ? bones[3] : 0, weight3 = kept > 3 ? weights[3] / total : 0f,
            };
        }

        // 胸の骨の重みを置き換え、ほかの骨の重みは、残りの割合に縮める。胸の骨だけに付いていた頂点は、置き換える前のままにする。
        internal static BoneWeight Write(BoneWeight original, int[] soft, float[] weights)
        {
            System.Span<int> bones = stackalloc int[Influences + soft.Length];
            System.Span<float> all = stackalloc float[Influences + soft.Length];
            var count = 0;
            Add(bones, all, ref count, original, 1f);
            var rest = 0f;
            for (var i = 0; i < count; i++)
            {
                if (System.Array.IndexOf(soft, bones[i]) >= 0) all[i] = 0f;
                rest += all[i];
            }
            if (rest <= 0f) return original;
            var bust = 0f;
            foreach (var w in weights) bust += w;
            if (bust <= 0f && rest >= 0.9999f) return original;
            for (var i = 0; i < count; i++) all[i] *= (1f - bust) / rest;
            for (var s = 0; s < soft.Length; s++)
                if (soft[s] >= 0 && weights[s] > 0f) (bones[count], all[count++]) = (soft[s], weights[s]);
            return Largest(bones, all, count);
        }
    }
}
