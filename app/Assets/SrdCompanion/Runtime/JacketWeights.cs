using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // カーディガンの身頃の骨の重みを、読み込んだあとに調整する（Item 88）。素材の重みは、次の 4 つの症状を起こす。
    // 1. 身頃の上側は胸の骨だけ、裾は Hips の子の揺れ骨だけに付き、境目が 1 三角形分しか無いので、背骨を曲げると背中が折れて穴が開く。
    // 2. 脇の面が胸の骨だけに付くので、腕を下ろすと、腕が身頃の中に入る。
    // 3. 左の前の縁が上腕の骨に付くので、腕を下ろすと、縁が胸の肌の中へ沈む。
    // 4. 右の前の縁も上腕の骨に付くので、sorry や rub_neck で右腕を上げると、縁が首の側へ寄って、インナーの肩紐を突き抜ける。
    // Unity と UniVRM に、重みを調整する機能は無い。Blender で VRM を保存すると、MToon と揺れ骨の設定をエクスポートし直すことになるので、
    // VRM は変えない。裾の揺れ骨の親を Chest か Spine に替えると、穴は閉じるが、裾が腰から離れて、短パンが突き抜ける。揺れ骨に
    // 腕のコライダーを足しても、2 の面は揺れ骨に付いていないので動かない。
    static class JacketWeights
    {
        const int Influences = 4;
        const int Smoothing = 60;
        const float Epsilon = 1e-4f;

        public static void Fit(GameObject avatar, AvatarProfile.Garment jacket)
        {
            var watch = Stopwatch.StartNew();
            var animator = avatar.GetComponent<Animator>();
            // 色違いの服は、同じ形と骨のメッシュである。
            var done = new List<(Vector3[] vertices, Transform[] bones, BoneWeight[] weights)>();
            foreach (var name in jacket.meshes)
            {
                var renderer = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == name);
                if (renderer == null)
                {
                    Debug.LogWarning($"[JacketWeights] メッシュ {name} が見つからない");
                    continue;
                }
                var (mesh, bones) = (renderer.sharedMesh, renderer.bones);
                var vertices = mesh.vertices;
                var weights = done.FirstOrDefault(d => d.vertices.SequenceEqual(vertices) && d.bones.SequenceEqual(bones)).weights;
                if (weights == null) done.Add((vertices, bones, weights = Fit(mesh, vertices, bones, animator, jacket.hemBone)));
                mesh.boneWeights = weights;
            }
            Debug.Log($"[JacketWeights] {string.Join("、", jacket.meshes)} の重みを調整した（{watch.ElapsedMilliseconds} ms）");
        }

        static BoneWeight[] Fit(Mesh mesh, Vector3[] vertices, Transform[] bones, Animator animator, string hemBone)
        {
            var hem = bones.Select(b => b.name.StartsWith(hemBone)).ToArray();
            var chest = System.Array.IndexOf(bones, animator.GetBoneTransform(HumanBodyBones.Chest));
            var right = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
            var left = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
            var (rightArm, leftArm) = (System.Array.IndexOf(bones, right), System.Array.IndexOf(bones, left));
            var arm = bones.Select(b => b.IsChildOf(right) || b.IsChildOf(left)).ToArray();
            var upperArm = bones.Select((b, i) => arm[i] && !IsBelowElbow(b, animator)).ToArray();

            // UV の境目で分かれた頂点に違う重みを付けると、そこで布が裂けるので、同じ位置の頂点は 1 つの点として扱う。
            var index = new Dictionary<Vector3, int>();
            var point = vertices.Select(v => index.TryGetValue(v, out var i) ? i : index[v] = index.Count).ToArray();
            var positions = index.Keys.ToArray();
            var weights = new float[positions.Length][];
            var source = mesh.boneWeights;
            for (var i = 0; i < vertices.Length; i++) weights[point[i]] ??= Read(source[i], bones.Length);

            for (var i = 0; i < positions.Length; i++)
            {
                var (p, w) = (positions[i], weights[i]);
                JoinHem(p, w, hem, chest);
                FollowArm(p, w, arm, p.x > 0f ? rightArm : leftArm);
                HoldFront(p, w, upperArm, chest);
            }
            Smooth(positions, weights, Neighbors(mesh.triangles, point, positions.Length));

            var fitted = weights.Select(w => Write(w, hem)).ToArray();
            return point.Select(i => fitted[i]).ToArray();
        }

        // 裾の骨から胸の骨へ、腰から脇の下までの高さをかけて移す。
        static void JoinHem(Vector3 p, float[] w, bool[] hem, int chest)
        {
            var sum = Sum(w, hem);
            var moved = Mathf.Max(0f, sum - 1f + Ramp(0.84f, 1.03f, p.y));
            if (moved <= 0f) return;
            for (var b = 0; b < w.Length; b++) if (hem[b]) w[b] *= (sum - moved) / sum;
            w[chest] += moved;
        }

        // 脇の面を、腕につれて内側へ寄せる。この 0.2 を 0.35 以上にするか、前の面まで広げると、腕を下ろしたときに、身頃がインナーに食い込む。
        static void FollowArm(Vector3 p, float[] w, bool[] arm, int upperArm)
        {
            if (p.y >= 1.08f) return;
            var have = Sum(w, arm);
            var want = 0.2f * Ramp(0.06f, 0.155f, Mathf.Abs(p.x)) * Ramp(0.70f, 0.95f, p.y) * (1f - Ramp(0f, 0.13f, p.z)) * Ramp(-0.17f, -0.02f, p.z);
            if (have >= want) return;
            for (var b = 0; b < w.Length; b++) w[b] *= (1f - want) / (1f - have);
            w[upperArm] += want - have;
        }

        // 前の縁を、胸に留める。全部を胸の骨へ移すと、袖との間にすき間が開く。素材の重みは左右で違い、右は、胸の高さまで留めると、
        // snack で右腕を前へ上げたときに、肌が袖を突き抜けるので、肩紐の横の、縁の頂点の列だけを留める
        // （この範囲に入るのは、縁から 4 mm 以内の 16 頂点と、重みがほとんど変わらない 1 頂点）。その上の襟の先まで留めると、
        // 腕を下ろしたときに、襟の先が袖から離れてとがる。
        static void HoldFront(Vector3 p, float[] w, bool[] upperArm, int chest)
        {
            if (p.y <= 0.9f) return;
            var share = p.x > 0f
                ? 0.6f * Ramp(-0.02f, 0f, p.z) * Ramp(1.03f, 1.06f, p.y) * (1f - Ramp(1.13f, 1.17f, p.y)) * (1f - Ramp(0.115f, 0.14f, p.x))
                : 0.6f * Ramp(0.03f, 0.06f, p.z) * (1f - Ramp(1.09f, 1.13f, p.y)) * (1f - Ramp(0.13f, 0.17f, -p.x));
            for (var b = 0; b < w.Length; b++)
            {
                if (!upperArm[b]) continue;
                w[chest] += w[b] * share;
                w[b] *= 1f - share;
            }
        }

        // 脇の後ろの、袖と身頃の境目の折り目をならす。前までならすと、腕を前へ上げたときに肌が袖を突き抜け、縁が胸の肌の中へ沈む。
        static void Smooth(Vector3[] positions, float[][] weights, int[][] neighbors)
        {
            var amounts = positions.Select(p => 0.5f * Ramp(0.09f, 0.12f, Mathf.Abs(p.x)) * (1f - Ramp(0.17f, 0.22f, Mathf.Abs(p.x)))
                * Ramp(0.93f, 0.98f, p.y) * (1f - Ramp(1.12f, 1.15f, p.y)) * (1f - Ramp(0f, 0.025f, p.z))).ToArray();
            var targets = Enumerable.Range(0, positions.Length).Where(i => amounts[i] > 0f && neighbors[i].Length > 0).ToArray();
            var next = targets.Select(i => new float[weights[i].Length]).ToArray();
            for (var n = 0; n < Smoothing; n++)
            {
                for (var k = 0; k < targets.Length; k++)
                {
                    var i = targets[k];
                    for (var b = 0; b < next[k].Length; b++) next[k][b] = weights[i][b] * (1f - amounts[i]);
                    foreach (var j in neighbors[i])
                    {
                        for (var b = 0; b < next[k].Length; b++) next[k][b] += weights[j][b] * amounts[i] / neighbors[i].Length;
                    }
                }
                for (var k = 0; k < targets.Length; k++) (weights[targets[k]], next[k]) = (next[k], weights[targets[k]]);
            }
        }

        internal static int[][] Neighbors(int[] triangles, int[] point, int count)
        {
            var neighbors = Enumerable.Range(0, count).Select(_ => new HashSet<int>()).ToArray();
            for (var i = 0; i < triangles.Length; i++)
            {
                var (a, b) = (point[triangles[i]], point[triangles[i - i % 3 + (i + 1) % 3]]);
                if (a == b) continue;
                neighbors[a].Add(b);
                neighbors[b].Add(a);
            }
            return neighbors.Select(n => n.ToArray()).ToArray();
        }

        internal static float[] Read(BoneWeight w, int bones)
        {
            var weights = new float[bones];
            weights[w.boneIndex0] += w.weight0;
            weights[w.boneIndex1] += w.weight1;
            weights[w.boneIndex2] += w.weight2;
            weights[w.boneIndex3] += w.weight3;
            return weights;
        }

        // 骨を 4 本に減らす。全部の骨から小さい順に落とすと、となりの頂点と腕の割合が変わって裾がとがるので、裾の骨の中だけで減らし、
        // 裾の合計は変えない。
        static BoneWeight Write(float[] w, bool[] hem)
        {
            int[] Largest(bool ofHem, int count) => Enumerable.Range(0, w.Length).Where(b => hem[b] == ofHem && w[b] > Epsilon).OrderByDescending(b => w[b]).Take(count).ToArray();
            var sum = Sum(w, hem);
            var body = Largest(false, sum > Epsilon ? Influences - 1 : Influences);
            var skirt = Largest(true, Influences - body.Length);
            var kept = skirt.Sum(b => w[b]);
            var bones = body.Select(b => (bone: b, weight: w[b])).Concat(skirt.Select(b => (bone: b, weight: w[b] * sum / kept))).OrderByDescending(x => x.weight).ToList();
            var total = bones.Sum(x => x.weight);
            while (bones.Count < Influences) bones.Add((0, 0f));
            return new BoneWeight
            {
                boneIndex0 = bones[0].bone, weight0 = bones[0].weight / total,
                boneIndex1 = bones[1].bone, weight1 = bones[1].weight / total,
                boneIndex2 = bones[2].bone, weight2 = bones[2].weight / total,
                boneIndex3 = bones[3].bone, weight3 = bones[3].weight / total,
            };
        }

        static bool IsBelowElbow(Transform bone, Animator animator) =>
            bone.IsChildOf(animator.GetBoneTransform(HumanBodyBones.RightLowerArm)) || bone.IsChildOf(animator.GetBoneTransform(HumanBodyBones.LeftLowerArm));

        static float Sum(float[] w, bool[] bones)
        {
            var sum = 0f;
            for (var b = 0; b < w.Length; b++) if (bones[b]) sum += w[b];
            return sum;
        }

        internal static float Ramp(float from, float to, float value) => Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(from, to, value));
    }
}
