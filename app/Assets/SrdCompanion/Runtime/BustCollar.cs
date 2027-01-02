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
        const int Influences = 4;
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
                Limit(next, sides, Influences - all.Where((weight, bone) => weight > 0f && System.Array.IndexOf(at, bone) < 0).Count());
                return BustWeights.Write(w, at, next);
            }).ToArray();
        }

        // 1 頂点に付けられる骨は 4 本まで（iOS の品質設定 Medium も 4 本）なので、胸の骨を、残りの room 本に収める。最も小さい重みを、同じ側の、
        // 最も大きい胸の骨に足す。同じ側に無ければ、反対側に足す。Write の切り詰めに任せると、胸の骨の合計と左右の割合がずれて、段が残り、小さくした
        // ときに、胸の下の中央の布が最大 3.9 mm 前へ出る。
        static void Limit(float[] weights, float[] sides, int room)
        {
            while (weights.Count(w => w > 0f) > Mathf.Max(room, 1))
            {
                var used = Enumerable.Range(0, weights.Length).Where(b => weights[b] > 0f).ToArray();
                // 片側に 1 本だけ残った骨を反対側に足すと、左右の割合が変わるので、同じ側に 2 本以上ある骨を先にまとめる。
                var least = used.OrderByDescending(b => used.Any(o => o != b && sides[o] == sides[b])).ThenBy(b => weights[b]).First();
                var into = used.Where(b => b != least).OrderByDescending(b => sides[b] == sides[least]).ThenByDescending(b => weights[b]).First();
                weights[into] += weights[least];
                weights[least] = 0f;
            }
        }

        static float Sum(float[] weights, float[] sides, float side)
        {
            var sum = 0f;
            for (var b = 0; b < weights.Length; b++) if (sides[b] == side) sum += weights[b];
            return sum;
        }
    }
}
