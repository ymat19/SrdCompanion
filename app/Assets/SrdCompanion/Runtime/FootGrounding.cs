using RootMotion.FinalIK;
using UnityEngine;

namespace SrdCompanion
{
    // phone の Outro の間、靴が床より下へ入る分だけ、足を持ち上げる（Item 87 の設計書 6.3.4 節）。
    // Outro は、クッションから床へ降りる間に、クリップが脚の最低点を先にルートの原点まで下げ、Hips を遅れて下げる。AvatarGrounding が
    // Hips を上げて直すと、Hips が世界の座標で 0.28 m から 0.57 m まで跳ねたので、Hips は上げず、HandGrounding と同じく Final IK の
    // LimbIK（脚の 2 骨 IK）で、足だけを持ち上げる。膝の曲げる向きと足首の向きは、アニメーションのまま保つ。
    // 持ち上げる量は足ごとに、その足の靴の最低点が床に入る量にする。靴以外の脚の頂点が靴より下に入る分（AvatarGrounding.Deficit から、
    // 左右の大きいほうを引いた量）は、両足に足す。Hips を上げた分（HipsLift）は、足も上がっているので引く。
    // 寝る動作では、足が掛け布団に隠れないよう、布団の表面まで上げる（起きるときに、左の足首が最大 3.6 cm 沈んだ）。上げない間と、上げる量の
    // 求め方は、手（HandGrounding）と同じ。
    // 実行順は 100（HandGrounding と同じ）。IK の目標は、足の骨の位置から決める。AvatarSeat（-2）が補正を足してルートを動かしたあとに決めないと、
    // 骨の古い位置が目標になり、LimbIK（9997）が足を古い位置へ引いた（phone から work への遷移で 0.07 m。Item 87 のレビュー）。
    // AvatarGrounding（-5）の値はルートの座標なので、ルートを動かしたあとでも使える。
    [DefaultExecutionOrder(100)]
    public sealed class FootGrounding : MonoBehaviour
    {
        [SerializeField] AvatarGrounding grounding;
        [SerializeField] AvatarPlacement placement;
        [SerializeField] HandGrounding handGrounding;

        // 掛け布団の上へ足を上げる速さの上限（m/秒）。足が布団の縁を越えるときに、上げる量が 1 フレームで 0 に落ちて跳ねないようにする。値は、
        // AvatarGrounding が Hips を上げる速さと同じ。
        const float BlanketSpeed = 0.6f;

        sealed class Side
        {
            public LimbIK Ik;
            // 横になると、LimbIK が初期化した時点の曲げる面が合わないので、HandGrounding と同じく、解く直前の姿勢を毎フレーム基準にする。
            public LimbIK LyingIk;
            public Transform[] Bones;
            public float Blanket;
            public Transform Foot;
            public bool Left;
        }

        Side[] sides = System.Array.Empty<Side>();
        Transform root;
        // いま足ごとに持ち上げている目標の量（ルートの座標、m）。
        public float LeftLift { get; private set; }
        public float RightLift { get; private set; }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var animator = avatar.GetComponent<Animator>();
            var list = new System.Collections.Generic.List<Side>();
            foreach (var left in new[] { true, false })
            {
                var upper = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg);
                var lower = animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg);
                var foot = animator.GetBoneTransform(left ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot);
                if (upper == null || lower == null || foot == null) continue;
                LimbIK Chain()
                {
                    var ik = avatar.AddComponent<LimbIK>();
                    ik.solver.SetChain(upper, lower, foot, avatar.transform);
                    ik.solver.goal = left ? AvatarIKGoal.LeftFoot : AvatarIKGoal.RightFoot;
                    ik.solver.bendModifier = IKSolverLimb.BendModifier.Animation;
                    ik.solver.maintainRotationWeight = 1f;
                    ik.solver.IKPositionWeight = 0f;
                    ik.solver.IKRotationWeight = 0f;
                    return ik;
                }
                var lyingIk = Chain();
                lyingIk.solver.bendModifierWeight = 0f;
                lyingIk.solver.OnPreUpdate += () =>
                {
                    if (lyingIk.solver.IKPositionWeight <= 0f) return;
                    lyingIk.solver.SetBendPlaneToCurrent();
                    lyingIk.solver.InitiateBones();
                };
                list.Add(new Side { Ik = Chain(), LyingIk = lyingIk, Foot = foot, Bones = foot.GetComponentsInChildren<Transform>(), Left = left });
            }
            sides = list.ToArray();
            Debug.Log($"[FootGrounding] LimbIK を、左右 {sides.Length} 本の脚に組んだ");
        }

        void LateUpdate()
        {
            if (grounding == null) return;
            var mode = grounding.FootMode;
            var floor = grounding.Floor;
            // Hips を下げた間（靴を履かずに床にいる間）は、床から離れている高さも数える。数えないと、床に着いていない足まで持ち上げる。
            var above = grounding.HipsLift < 0f ? float.NegativeInfinity : 0f;
            var left = float.IsInfinity(grounding.FootLeftLowest) ? 0f : Mathf.Max(above, floor - grounding.FootLeftLowest);
            var right = float.IsInfinity(grounding.FootRightLowest) ? 0f : Mathf.Max(above, floor - grounding.FootRightLowest);
            var extra = Mathf.Max(0f, grounding.Deficit - Mathf.Max(0f, left, right));
            foreach (var side in sides)
            {
                // Hips を上げた分（mode が 1 でない間）は、足も上がっている。
                var lift = mode > 0f ? Mathf.Max(0f, (side.Left ? left : right) + extra - grounding.HipsLift) : 0f;
                // IK の重みは mode（0 か 1。AvatarGrounding.FootMode）そのもの。HandGrounding のように重みを SmoothDamp すると、
                // 足を 0.3 m 持ち上げる Outro の中盤で、重みが遅れて、靴が床より 0.066 m 下に入った。持ち上げる量が 0 のときは、
                // 目標が足の位置なので、重みが 1 でも足は動かない。
                side.Ik.solver.IKPositionWeight = mode;
                if (side.Left) LeftLift = lift * mode;
                else RightLift = lift * mode;
                if (mode > 0f) side.Ik.solver.IKPosition = side.Foot.position + root.TransformVector(Vector3.up * lift);
                // 立っている間は、ベッドの折り返しが床の上に出ているので、ベッドが上がった割合も掛ける。
                var lowest = side.Left ? grounding.FootLeftLowest : grounding.FootRightLowest;
                var over = handGrounding.OverBlanket * placement.BedRaised;
                var blanket = over > 0f && !float.IsInfinity(lowest) ? placement.AboveBlanket(side.Bones, lowest + grounding.HipsLift) * over : 0f;
                side.Blanket = Mathf.MoveTowards(side.Blanket, blanket, BlanketSpeed * Time.deltaTime / root.lossyScale.y);
                side.LyingIk.solver.IKPositionWeight = side.Blanket > 0f ? 1f : 0f;
                if (side.Blanket > 0f) side.LyingIk.solver.IKPosition = side.Foot.position + root.TransformVector(Vector3.up * side.Blanket);
            }
        }
    }
}
