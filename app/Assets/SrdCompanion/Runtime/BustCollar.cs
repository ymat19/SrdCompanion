using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // ルームウェアのインナーの、胸の中央の布の重みを、左の胸の骨から右の胸の骨へ、なだらかに移す。素材の重みは、中央の 16 mm の面 1 つで、左の
    // 胸だけから右の胸だけに切り替わる。座る読書で、両方の胸が腕に押されて中央へ寄ると、その面が裏返り、襟元の布が最大 3 cm 折り重なって、段に
    // 見える。胸の骨の重みの合計は変えないので、布の前後の位置はほとんど変わらない。
    // 胸の骨の曲がりを抑えて直すには、100% の大きさで約 9 度まで下げる必要があり、揺れがほとんど無くなる。中央の重みを 0 にすると、襟元の布だけが動かず、
    // 谷が深く開く。VRM を変えない理由は、JacketWeights と同じである。Unity と UniVRM に、重みをならす機能は無い。
    static class BustCollar
    {
        // 移す幅（m）。中央（x = 0）からの距離。0.045 にすると、胸が 1.2 倍に曲がったときに、襟元が 3 mm 重なる。
        const float Width = 0.06f;
        // 前側の、胸の下より上の布だけに当てる（m）。
        const float FrontFrom = 0f, FrontTo = 0.03f, BottomFrom = 0.9f, BottomTo = 0.93f;

        public static void Blend(GameObject avatar, AvatarProfile.Bust bust)
        {
            var watch = Stopwatch.StartNew();
            var changed = 0;
            // 色違いのインナーは、同じ形と重みのメッシュなので、結果を使い回す。
            (Vector3[] vertices, BoneWeight[] weights, Transform[] bones, BoneWeight[] blended) last = default;
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => bust.cloths.Contains(r.name)))
            {
                var mesh = renderer.sharedMesh;
                var morph = mesh.GetBlendShapeIndex(bust.clothMorph);
                // 見つからないことは、BustStraps がログに出す。
                if (morph < 0) continue;
                var (vertices, weights, bones) = (mesh.vertices, mesh.boneWeights, renderer.bones);
                if (last.vertices == null || !last.vertices.SequenceEqual(vertices) || !last.weights.SequenceEqual(weights) || !last.bones.SequenceEqual(bones))
                    last = (vertices, weights, bones, Blended(mesh, morph, bones, bust, weights));
                changed = weights.Zip(last.blended, (a, b) => a != b).Count(d => d);
                mesh.boneWeights = last.blended;
            }
            Debug.Log($"[BustCollar] 胸の中央の布の重みを、左右でなだらかにした（{changed} 頂点、{watch.ElapsedMilliseconds} ms）");
        }

        // weights は、mesh の頂点ごとの重み。BustWeights が求めた、小さくするときの重みにも使う。
        public static BoneWeight[] Blended(Mesh mesh, int morph, Transform[] bones, AvatarProfile.Bust bust, BoneWeight[] weights)
        {
            var cloth = new BustCloth(mesh, morph);
            var at = Enumerable.Range(0, bones.Length).Where(i => bust.bones.Any(name => BustWeights.IsUnder(bones[i], name))).ToArray();
            var bindposes = mesh.bindposes;
            // 骨ごとの、中央のどちら側にあるか（x の符号）と、根元から何本目か。
            var sides = at.Select(i => Mathf.Sign(bindposes[i].inverse.m03)).ToArray();
            var depths = at.Select(i => at.Count(j => j != i && bones[i].IsChildOf(bones[j]))).ToArray();
            return weights.Select((w, i) =>
            {
                var p = cloth.Positions[cloth.Point[i]];
                if (cloth.Parts[cloth.Point[i]] != cloth.Cloth || Mathf.Abs(p.x) >= Width) return w;
                var amount = JacketWeights.Ramp(FrontFrom, FrontTo, p.z) * JacketWeights.Ramp(BottomFrom, BottomTo, p.y);
                if (amount <= 0f) return w;
                var all = JacketWeights.Read(w, bones.Length);
                var now = at.Select(b => all[b]).ToArray();
                var total = now.Sum();
                if (total < 1e-6f) return w;
                var next = new float[at.Length];
                for (var b = 0; b < at.Length; b++)
                {
                    // 根元と先の骨の割合は、その側の、いまの割合を使う。その側の重みが無い点では、反対側の割合を使う。
                    var side = sides[b];
                    if (Sum(now, sides, side) < 1e-6f) side = -side;
                    var ratio = 0f;
                    for (var n = 0; n < at.Length; n++) if (sides[n] == side && depths[n] == depths[b]) ratio += now[n];
                    ratio /= Sum(now, sides, side);
                    next[b] = Mathf.Lerp(now[b], total * JacketWeights.Ramp(-Width, Width, sides[b] * p.x) * ratio, amount);
                }
                return Keep(BustWeights.Write(w, at, next), at, total);
            }).ToArray();
        }

        // 1 頂点の重みは 4 本までで、小さい重みは Write が捨てて、残りに割り振る。胸の骨の合計が減ると、小さくしたときに、中央の布が縮まずに突き出るので、
        // 合計を total に戻す。
        static BoneWeight Keep(BoneWeight w, int[] soft, float total)
        {
            bool Soft(int bone) => System.Array.IndexOf(soft, bone) >= 0;
            var sum = (Soft(w.boneIndex0) ? w.weight0 : 0f) + (Soft(w.boneIndex1) ? w.weight1 : 0f)
                + (Soft(w.boneIndex2) ? w.weight2 : 0f) + (Soft(w.boneIndex3) ? w.weight3 : 0f);
            // 胸の骨か、ほかの骨だけが残った点は、割り振り直せない。
            if (sum < 1e-6f || sum > 1f - 1e-6f) return w;
            var (inside, outside) = (total / sum, (1f - total) / (1f - sum));
            w.weight0 *= Soft(w.boneIndex0) ? inside : outside;
            w.weight1 *= Soft(w.boneIndex1) ? inside : outside;
            w.weight2 *= Soft(w.boneIndex2) ? inside : outside;
            w.weight3 *= Soft(w.boneIndex3) ? inside : outside;
            return w;
        }

        static float Sum(float[] weights, float[] sides, float side)
        {
            var sum = 0f;
            for (var b = 0; b < weights.Length; b++) if (sides[b] == side) sum += weights[b];
            return sum;
        }
    }
}
