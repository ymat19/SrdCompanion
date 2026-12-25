using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 踊る体の横と前後の移動のうち、引く分を決める。モーションは舞台の上を 1 m 以上移動するので、そのままでは画面から出る。
    // 一定の窓でならした移動を引くと、床に付いた足まで動いて滑る。足が付いている間は引く量を変えず、体の移動は足が離れている間に引き、
    // 頭と手が画面の幅から出る分だけ、体を中ほどへ寄せる。その 3 つの重みつき最小二乗を、曲の全部のフレームについて 1 度に解く。
    // Unity のアニメーションのインポートの設定（Root Transform Position の Bake Into Pose と Center of Mass）は、全部を残すか全部を引くかしか
    // 選べない。Timeline の Match Offsets は、クリップの始まりだけを合わせる。
    static class DanceTravel
    {
        public const float Rate = 30f;
        // 画面の中ほどから、手と、頭の中心を収める幅（m。身長 1.6 m の体。Humanoid の体の座標は、これを Animator.humanScale で割ったもの）。
        const float HalfWidth = 0.4f;
        const float HeadLimit = 0.25f;
        // 前後は、体を立つ位置からこの幅に収める。
        const float HalfDepth = 0.12f;
        // 足がこれより前へ出ると、画面の下の端で切れる。
        const float FootFront = 0.24f;
        // 足が床に付いているとみなす、いちばん低い高さからの差（m）と、縦の速さ（m/s）。
        const float ContactHeight = 0.02f;
        const float ContactSpeed = 0.25f;
        const float FrameWeight = 0.3f;
        // 頭と足は、足の滑りより優先して画面に収める。
        const float HeadWeight = 100f;
        const float SmoothWeight = 1e-4f;
        const float CenterWeight = 1e-3f;

        // 頭の位置（m。アバターのルートから）。頭の目標の曲線は無いので、骨格に姿勢を当てて求める。
        public static Vector3[] Head(Animator animator, AnimationClip motion)
        {
            var curves = AnimationUtility.GetCurveBindings(motion).Where(b => b.type == typeof(Animator)).ToDictionary(b => b.propertyName, b => AnimationUtility.GetEditorCurve(motion, b));
            float At(string name, float time) => curves.TryGetValue(name, out var curve) ? curve.Evaluate(time) : 0f;
            using var handler = new HumanPoseHandler(animator.avatar, animator.transform);
            var (before, pose) = (new HumanPose(), new HumanPose());
            handler.GetHumanPose(ref before);
            handler.GetHumanPose(ref pose);
            var bone = animator.GetBoneTransform(HumanBodyBones.Head);
            var track = Enumerable.Range(0, Count(motion)).Select(i =>
            {
                var time = Mathf.Min(i / Rate, motion.length);
                pose.bodyPosition = new Vector3(At("RootT.x", time), At("RootT.y", time), At("RootT.z", time));
                pose.bodyRotation = new Quaternion(At("RootQ.x", time), At("RootQ.y", time), At("RootQ.z", time), At("RootQ.w", time)).normalized;
                for (var m = 0; m < pose.muscles.Length; m++) pose.muscles[m] = At(HumanTrait.MuscleName[m], time);
                handler.SetHumanPose(ref pose);
                return animator.transform.InverseTransformPoint(bone.position);
            }).ToArray();
            handler.SetHumanPose(ref before);
            return track;
        }

        static int Count(AnimationClip motion) => Mathf.CeilToInt(motion.length * Rate) + 1;

        // 引く量（Humanoid の体の座標）の、X と Z の曲線。
        public static AnimationCurve[] Solve(AnimationClip motion, float humanScale, Vector3[] head)
        {
            var count = Count(motion);
            float[] Curve(string name)
            {
                var curve = AnimationUtility.GetEditorCurve(motion, EditorCurveBinding.FloatCurve("", typeof(Animator), name))
                    ?? throw new InvalidOperationException($"{motion.name} に {name} が無い");
                return Enumerable.Range(0, count).Select(i => curve.Evaluate(Mathf.Min(i / Rate, motion.length))).ToArray();
            }
            var (tx, ty, tz) = (Curve("RootT.x"), Curve("RootT.y"), Curve("RootT.z"));
            var (qx, qy, qz, qw) = (Curve("RootQ.x"), Curve("RootQ.y"), Curve("RootQ.z"), Curve("RootQ.w"));
            // 手足の目標（LeftFootT など）は、体の位置と向きからの相対の位置で入っている。
            Vector3[] Goal(string name)
            {
                var (x, y, z) = (Curve(name + ".x"), Curve(name + ".y"), Curve(name + ".z"));
                return Enumerable.Range(0, count).Select(i => (new Vector3(tx[i], ty[i], tz[i]) + new Quaternion(qx[i], qy[i], qz[i], qw[i]).normalized * new Vector3(x[i], y[i], z[i])) * humanScale).ToArray();
            }
            var feet = new[] { Goal("LeftFootT"), Goal("RightFootT") };
            var hands = new[] { Goal("LeftHandT"), Goal("RightHandT") };
            var body = Enumerable.Range(0, count).Select(i => new Vector3(tx[i], ty[i], tz[i]) * humanScale).ToArray();
            var contacts = feet.Select(foot =>
            {
                var floor = foot.Select(p => p.y).OrderBy(y => y).ElementAt(count / 20) + ContactHeight;
                return Enumerable.Range(0, count).Select(i => foot[i].y < floor && Mathf.Abs(foot[Mathf.Min(i + 1, count - 1)].y - foot[Mathf.Max(i - 1, 0)].y) * Rate / 2f < ContactSpeed).ToArray();
            }).ToArray();
            AnimationCurve Along(int axis, (Vector3[] points, float low, float high, float weight)[] bounds)
            {
                var offset = Minimize(count, feet.Select(f => f.Select(p => (double)p[axis]).ToArray()).ToArray(), contacts,
                    bounds.Select(b => (b.points.Select(p => (double)p[axis]).ToArray(), (double)b.low, (double)b.high, (double)b.weight)).ToArray());
                var before = Slide(feet, contacts, axis, i => 0.0);
                Debug.Log($"[DanceTravel] {"xyz"[axis]}: 足の滑り 元のモーション {before:F2} m、引いたあと {Slide(feet, contacts, axis, i => offset[i]):F2} m、引く量 {offset.Min():F2}〜{offset.Max():F2} m");
                // Advance が毎フレーム読むので、キーは 0.1 秒ごとにする。
                const int Every = 3;
                return new AnimationCurve(Enumerable.Range(0, (count - 1) / Every + 1).Select(k => new Keyframe(k * Every / Rate, (float)(-offset[k * Every] / humanScale),
                    Tangent(offset, k * Every, humanScale), Tangent(offset, k * Every, humanScale))).ToArray());
            }
            return new[]
            {
                Along(0, new[] { (hands[0], -HalfWidth, HalfWidth, FrameWeight), (hands[1], -HalfWidth, HalfWidth, FrameWeight), (head, -HeadLimit, HeadLimit, HeadWeight) }),
                Along(2, new[] { (body, -HalfDepth, HalfDepth, FrameWeight), (feet[0], float.NegativeInfinity, FootFront, HeadWeight), (feet[1], float.NegativeInfinity, FootFront, HeadWeight) }),
            };
        }

        static float Tangent(double[] offset, int i, float humanScale) =>
            (float)(-(offset[Math.Min(i + 1, offset.Length - 1)] - offset[Math.Max(i - 1, 0)]) * Rate / 2.0 / humanScale);

        static double Slide(Vector3[][] feet, bool[][] contacts, int axis, Func<int, double> offset) => feet.Select((foot, f) =>
            Enumerable.Range(0, foot.Length - 1).Where(i => contacts[f][i] && contacts[f][i + 1]).Sum(i => Math.Abs(foot[i + 1][axis] - foot[i][axis] + offset(i + 1) - offset(i)))).Sum();

        // 位置に足す量 o を求める。枠の外に出た点だけを枠の辺へ引くので、出る点が変わらなくなるまで繰り返す。
        static double[] Minimize(int n, double[][] feet, bool[][] contacts, (double[] points, double low, double high, double weight)[] bounds)
        {
            var o = new double[n];
            for (var round = 0; round < 200; round++)
            {
                // 対称な帯行列（対角と、その上の 2 本）と、右辺。
                var (d0, d1, d2, g) = (new double[n], new double[n], new double[n], new double[n]);
                for (var i = 0; i < n; i++) d0[i] += CenterWeight;
                for (var i = 0; i < n - 2; i++)
                {
                    var w = SmoothWeight * Rate * Rate * Rate * Rate;
                    d0[i] += w; d0[i + 1] += 4 * w; d0[i + 2] += w;
                    d1[i] -= 2 * w; d1[i + 1] -= 2 * w;
                    d2[i] += w;
                }
                for (var f = 0; f < feet.Length; f++)
                for (var i = 0; i < n - 1; i++)
                {
                    if (!contacts[f][i] || !contacts[f][i + 1]) continue;
                    var w = (double)Rate * Rate;
                    var step = feet[f][i + 1] - feet[f][i];
                    d0[i] += w; d0[i + 1] += w; d1[i] -= w;
                    g[i] += w * step; g[i + 1] -= w * step;
                }
                foreach (var (points, low, high, weight) in bounds)
                for (var i = 0; i < n; i++)
                {
                    var at = points[i] + o[i];
                    if (at >= low && at <= high) continue;
                    d0[i] += weight;
                    g[i] += weight * ((at < low ? low : high) - points[i]);
                }
                var next = SolveBand(d0, d1, d2, g);
                var change = 0.0;
                for (var i = 0; i < n; i++)
                {
                    change = Math.Max(change, Math.Abs(next[i] - o[i]));
                    o[i] += (next[i] - o[i]) * 0.5;
                }
                if (change < 1e-4) break;
            }
            return o;
        }

        // 帯行列の LDLᵀ 分解で解く。
        static double[] SolveBand(double[] d0, double[] d1, double[] d2, double[] g)
        {
            var n = g.Length;
            var (d, l1, l2, x) = (new double[n], new double[n], new double[n], (double[])g.Clone());
            for (var i = 0; i < n; i++)
            {
                d[i] = d0[i] - (i > 0 ? l1[i - 1] * l1[i - 1] * d[i - 1] : 0) - (i > 1 ? l2[i - 2] * l2[i - 2] * d[i - 2] : 0);
                if (i < n - 1) l1[i] = (d1[i] - (i > 0 ? l1[i - 1] * l2[i - 1] * d[i - 1] : 0)) / d[i];
                if (i < n - 2) l2[i] = d2[i] / d[i];
            }
            for (var i = 0; i < n; i++) x[i] -= (i > 0 ? l1[i - 1] * x[i - 1] : 0) + (i > 1 ? l2[i - 2] * x[i - 2] : 0);
            for (var i = n - 1; i >= 0; i--) x[i] = x[i] / d[i] - (i < n - 1 ? l1[i] * x[i + 1] : 0) - (i < n - 2 ? l2[i] * x[i + 2] : 0);
            return x;
        }
    }
}
