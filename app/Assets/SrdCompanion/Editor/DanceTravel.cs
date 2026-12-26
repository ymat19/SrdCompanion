using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 踊る体の横と前後の移動のうち、引く分を決める。モーションは舞台の上を 1 m 以上移動するので、そのままでは画面から出る。
    // 一定の窓でならした移動を引くと、床に付いた足まで動いて滑る。足が付いている間は引く量を変えず、体の移動は足が離れている間に引き、
    // 頭、胴、腰、脚、足が画面の幅から出る分だけ、体を中ほどへ寄せる。腕を広げた手は、いまの大きさの構図では
    // 体を寄せても収まらないので、引いた構図だけで条件に入れる。その 3 つの重みつき最小二乗を、曲の全部のフレームについて 1 度に解く。
    // Unity のアニメーションのインポートの設定（Root Transform Position の Bake Into Pose と Center of Mass）は、全部を残すか全部を引くかしか
    // 選べない。Timeline の Match Offsets は、クリップの始まりだけを合わせる。
    static class DanceTravel
    {
        public const float Rate = 30f;
        // ELF-MN1 の立つ構図で、アバターの足元の高さに映る幅の半分（m）と、高さと手前への 1 m ごとに狭くなる割合。iPad の画面は、これより広い。
        const float HalfWidth = 0.465f;
        const float ShrinkPerHeight = 0.087f;
        const float ShrinkPerDepth = 0.186f;
        // 画面に収める点。骨の位置から、骨の前へ ahead だけ進んだ点の、髪、服、靴の表面までの幅が radius（m）。
        // VRM の骨は、T ポーズでルートと同じ向きなので、足の骨の前は足先を指す。
        static readonly (HumanBodyBones bone, float ahead, float radius)[] Points =
        {
            (HumanBodyBones.Head, 0f, 0.15f),
            (HumanBodyBones.LeftUpperArm, 0f, 0.13f), (HumanBodyBones.RightUpperArm, 0f, 0.13f),
            (HumanBodyBones.LeftUpperLeg, 0f, 0.19f), (HumanBodyBones.RightUpperLeg, 0f, 0.19f),
            (HumanBodyBones.LeftLowerLeg, 0f, 0.08f), (HumanBodyBones.RightLowerLeg, 0f, 0.08f),
            (HumanBodyBones.LeftFoot, 0f, 0.115f), (HumanBodyBones.RightFoot, 0f, 0.115f),
            (HumanBodyBones.LeftFoot, 0.17f, 0.05f), (HumanBodyBones.RightFoot, 0.17f, 0.05f),
            // ここから HandPoints 個は、引いた構図だけで収める。DanceArms が、体に入った腕を実行時に回して手がずれるので、幅に 2 cm の余白を含める。
            (HumanBodyBones.LeftLowerArm, 0f, 0.11f), (HumanBodyBones.RightLowerArm, 0f, 0.11f),
            (HumanBodyBones.LeftHand, 0f, 0.08f), (HumanBodyBones.RightHand, 0f, 0.08f),
            (HumanBodyBones.LeftThumbDistal, 0f, 0.075f), (HumanBodyBones.RightThumbDistal, 0f, 0.075f),
            (HumanBodyBones.LeftIndexDistal, 0f, 0.075f), (HumanBodyBones.RightIndexDistal, 0f, 0.075f),
            (HumanBodyBones.LeftMiddleDistal, 0f, 0.075f), (HumanBodyBones.RightMiddleDistal, 0f, 0.075f),
            (HumanBodyBones.LeftLittleDistal, 0f, 0.075f), (HumanBodyBones.RightLittleDistal, 0f, 0.075f),
        };
        const int HandPoints = 12;
        // HalfWidth は両目の中ほどから見た幅である。ELF-MN1 の片方の目からは、画面の面から前後に離れた手が、横にずれて端で切れる。
        // EyeShift は、面からの距離 1 m ごとのずれ（両目の間隔の半分 32.5 mm を、目から画面までの 356.7 mm で割った値）で、
        // PanelWidth は、画面の面での幅の、足元での幅に対する割合。
        const float EyeShift = 0.0911f;
        const float PanelWidth = 0.93f;
        // 引いた構図でも、両足を床に付けたまま、広げた腕を左右に振る場面では、手を画面に収めるために、体ごとこの幅（m）より大きく滑ることがある。
        // その間だけ、カメラをさらに引く（AvatarDance.PulledZoom）。曲の全体で引くと、アバターが 16% 小さくなる。
        const float PullSlide = 0.05f;
        // カメラは DanceDamping で遅れて動くので、この秒だけ早く引き始める。
        const float PullLead = 1.5f;
        // 前後は、体を立つ位置からこの幅に収める。
        const float HalfDepth = 0.12f;
        // 足がこれより前へ出ると、画面の下の端で切れる。
        const float FootFront = 0.24f;
        // 足が床に付いているとみなす、いちばん低い高さからの差（m）と、縦の速さ（m/s）。
        const float ContactHeight = 0.02f;
        const float ContactSpeed = 0.25f;
        const float FrameWeight = 0.3f;
        // 体は、足の滑りより優先して画面に収める。
        const float EdgeWeight = 20000f;
        const float SmoothWeight = 1e-4f;
        const float CenterWeight = 1e-3f;

        // Points ごとの、フレームごとの位置（m。アバターのルートから）。頭や腰の目標の曲線は無いので、骨格に姿勢を当てて求める。
        public static Vector3[][] Track(Animator animator, AnimationClip motion)
        {
            var curves = AnimationUtility.GetCurveBindings(motion).Where(b => b.type == typeof(Animator)).ToDictionary(b => b.propertyName, b => AnimationUtility.GetEditorCurve(motion, b));
            float At(string name, float time) => curves.TryGetValue(name, out var curve) ? curve.Evaluate(time) : 0f;
            using var handler = new HumanPoseHandler(animator.avatar, animator.transform);
            var (before, pose) = (new HumanPose(), new HumanPose());
            handler.GetHumanPose(ref before);
            handler.GetHumanPose(ref pose);
            var bones = Points.Select(p => animator.GetBoneTransform(p.bone)).ToArray();
            var tracks = bones.Select(_ => new Vector3[Count(motion)]).ToArray();
            for (var i = 0; i < Count(motion); i++)
            {
                var time = Mathf.Min(i / Rate, motion.length);
                pose.bodyPosition = new Vector3(At("RootT.x", time), At("RootT.y", time), At("RootT.z", time));
                pose.bodyRotation = new Quaternion(At("RootQ.x", time), At("RootQ.y", time), At("RootQ.z", time), At("RootQ.w", time)).normalized;
                for (var m = 0; m < pose.muscles.Length; m++) pose.muscles[m] = At(HumanTrait.MuscleName[m], time);
                handler.SetHumanPose(ref pose);
                for (var b = 0; b < bones.Length; b++) tracks[b][i] = animator.transform.InverseTransformPoint(bones[b].position + bones[b].forward * Points[b].ahead);
            }
            handler.SetHumanPose(ref before);
            return tracks;
        }

        static int Count(AnimationClip motion) => Mathf.CeilToInt(motion.length * Rate) + 1;

        // 引く量（Humanoid の体の座標）の、X と Z の曲線と、カメラをさらに引く間（モーションの時刻の、始まりと終わり）。
        public static (AnimationCurve[] travel, Vector2[] pulls) Solve(AnimationClip motion, float humanScale, Vector3[][] tracks, bool wide)
        {
            var count = Count(motion);
            // フレームごとの、立つ構図に対する大きさ。
            var zoom = Enumerable.Repeat(wide ? AvatarDance.WideZoom : 1f, count).ToArray();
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
            var body = Enumerable.Range(0, count).Select(i => new Vector3(tx[i], ty[i], tz[i]) * humanScale).ToArray();
            var contacts = feet.Select(foot =>
            {
                var floor = foot.Select(p => p.y).OrderBy(y => y).ElementAt(count / 20) + ContactHeight;
                return Enumerable.Range(0, count).Select(i => foot[i].y < floor && Mathf.Abs(foot[Mathf.Min(i + 1, count - 1)].y - foot[Mathf.Max(i - 1, 0)].y) * Rate / 2f < ContactSpeed).ToArray();
            }).ToArray();
            double[] Along(int axis, (Vector3[] points, Func<int, float> low, Func<int, float> high, float weight)[] bounds)
            {
                var offset = Minimize(count, feet.Select(f => f.Select(p => (double)p[axis]).ToArray()).ToArray(), contacts,
                    bounds.Select(b => (b.points.Select(p => (double)p[axis]).ToArray(), Enumerable.Range(0, count).Select(i => (double)b.low(i)).ToArray(), Enumerable.Range(0, count).Select(i => (double)b.high(i)).ToArray(), (double)b.weight)).ToArray());
                var before = Slide(feet, contacts, axis, i => 0.0);
                Debug.Log($"[DanceTravel] {(wide ? "引いた構図" : "いまの大きさ")} {"xyz"[axis]}: 足の滑り 元のモーション {before:F2} m、引いたあと {Slide(feet, contacts, axis, i => offset[i]):F2} m、引く量 {offset.Min():F2}〜{offset.Max():F2} m");
                return offset;
            }
            // 画面に映る幅の、足元での幅に対する割合。引くと、目までの距離が延びるので、1 m ごとに狭くなる割合は小さくなる。
            float Share(int b, int i, double back) => 1f - zoom[i] * (ShrinkPerHeight * tracks[b][i].y + ShrinkPerDepth * (tracks[b][i].z + (float)back));
            float EyeMargin(float share, int i) => wide ? EyeShift * Mathf.Abs(share - PanelWidth) / (new Vector2(ShrinkPerHeight, ShrinkPerDepth).magnitude * zoom[i]) : 0f;
            // 点の表面が画面の端に付く、横の位置。
            float Edge(int b, int i, double back) => HalfWidth / zoom[i] * Share(b, i, back) - Points[b].radius - EyeMargin(Share(b, i, back), i);
            var all = Enumerable.Range(0, wide ? Points.Length : Points.Length - HandPoints).ToArray();
            // 横の位置をどこに寄せても体が画面の幅に収まらないフレームは、足りない幅の分だけ後ろへ下げる。
            float Retreat(int i) => Mathf.Max(0f, all.Max(b => -Edge(b, i, 0) - tracks[b][i].x) - all.Min(b => Edge(b, i, 0) - tracks[b][i].x)) / (2f * HalfWidth * ShrinkPerDepth);
            double[] Depth()
            {
                var retreats = Enumerable.Range(0, count).Select(Retreat).ToArray();
                return Along(2, new (Vector3[], Func<int, float>, Func<int, float>, float)[]
                {
                    (body, _ => -HalfDepth, _ => HalfDepth, FrameWeight),
                    (body, _ => float.NegativeInfinity, i => retreats[i] > 0f ? body[i].z - retreats[i] : float.PositiveInfinity, EdgeWeight),
                    (feet[0], _ => float.NegativeInfinity, _ => FootFront, EdgeWeight), (feet[1], _ => float.NegativeInfinity, _ => FootFront, EdgeWeight),
                });
            }
            // 両足が付いている間に、体を画面に収めるために足が滑る幅の下限が、PullSlide を超える間。
            IEnumerable<Vector2> Pulls(double[] back)
            {
                for (var (i, from) = (0, 0); i <= count; i++)
                {
                    if (i < count && contacts[0][i] && contacts[1][i]) continue;
                    if (i > from)
                    {
                        var span = Enumerable.Range(from, i - from).ToArray();
                        float Foot(int k) => (feet[0][k].x + feet[1][k].x) / 2f;
                        var slide = span.Max(k => all.Max(b => -Edge(b, k, back[k]) - tracks[b][k].x) + Foot(k)) - span.Min(k => all.Min(b => Edge(b, k, back[k]) - tracks[b][k].x) + Foot(k));
                        if (slide > PullSlide) yield return new Vector2(from / Rate - PullLead, i / Rate);
                    }
                    from = i + 1;
                }
            }
            var z = Depth();
            var pulls = wide ? Pulls(z).ToArray() : Array.Empty<Vector2>();
            if (pulls.Length > 0)
            {
                Debug.Log($"[DanceTravel] カメラをさらに引く間（秒）: {string.Join("、", pulls.Select(p => $"{p.x:F2}〜{p.y:F2}"))}");
                var (scale, velocity) = (1f / zoom[0], 0f);
                for (var i = 0; i < count; i++)
                {
                    scale = Mathf.SmoothDamp(scale, 1f / AvatarDance.WideZoomAt(pulls, i / Rate), ref velocity, SrdViewSpaceFit.DanceDamping, float.PositiveInfinity, 1f / Rate);
                    zoom[i] = 1f / scale;
                }
                z = Depth();
            }
            var x = Along(0, all.Select(b => (tracks[b], (Func<int, float>)(i => -Edge(b, i, z[i])), (Func<int, float>)(i => Edge(b, i, z[i])), EdgeWeight)).ToArray());
            return (new[] { ToCurve(x, humanScale), ToCurve(z, humanScale) }, pulls);
        }

        static AnimationCurve ToCurve(double[] offset, float humanScale)
        {
            // AvatarDance が毎フレーム読むので、キーは 0.1 秒ごとにする。
            const int Every = 3;
            return new AnimationCurve(Enumerable.Range(0, (offset.Length - 1) / Every + 1).Select(k => new Keyframe(k * Every / Rate, (float)(-offset[k * Every] / humanScale),
                Tangent(offset, k * Every, humanScale), Tangent(offset, k * Every, humanScale))).ToArray());
        }

        static float Tangent(double[] offset, int i, float humanScale) =>
            (float)(-(offset[Math.Min(i + 1, offset.Length - 1)] - offset[Math.Max(i - 1, 0)]) * Rate / 2.0 / humanScale);

        static double Slide(Vector3[][] feet, bool[][] contacts, int axis, Func<int, double> offset) => feet.Select((foot, f) =>
            Enumerable.Range(0, foot.Length - 1).Where(i => contacts[f][i] && contacts[f][i + 1]).Sum(i => Math.Abs(foot[i + 1][axis] - foot[i][axis] + offset(i + 1) - offset(i)))).Sum();

        // 位置に足す量 o を求める。枠の外に出た点だけを枠の辺へ引くので、出る点が変わらなくなるまで繰り返す。
        static double[] Minimize(int n, double[][] feet, bool[][] contacts, (double[] points, double[] low, double[] high, double weight)[] bounds)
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
                    if (at >= low[i] && at <= high[i]) continue;
                    d0[i] += weight;
                    g[i] += weight * ((at < low[i] ? low[i] : high[i]) - points[i]);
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
