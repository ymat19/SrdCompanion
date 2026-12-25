using RootMotion.FinalIK;
using UnityEngine;

namespace SrdCompanion
{
    // 座る途中と立ち上がる途中に、指先が床より下へ入る分だけ、手首を持ち上げる（Item 82。work の Intro で、左手の指先が 0.10 m 入った）。
    // Hips を上げて直すと、短い間（約 0.08 秒）のために全身が跳ねるので、Final IK の LimbIK（腕の 2 骨 IK。AvatarLookAt の LookAtIK と
    // 同じ Final IK の部品）で、手首だけを動かす。VRChat の Animator の Foot IK や Grounder（足を地面に付ける IK）と同じく、
    // アニメーションのあとに、目標の位置を足して解く。手首の向きは、アニメーションのまま保つ。
    // 床との差は、AvatarGrounding が、毎フレーム BakeMesh した手の頂点から求めた値（Hips を上げる前の高さ）で、Hips を上げた分を足して使う。
    [DefaultExecutionOrder(-4)]
    public sealed class HandGrounding : MonoBehaviour
    {
        // 手首の持ち上げを、入れる、外すときの時間（秒）。急に切り替えると、手首が跳ねる。
        const float SmoothTime = 0.04f;
        // 寝る Loop では、左手が抱き枕の下に回り、指先が枕の縁から出る。布団の上へ持ち上げると、指が枕の側面を抜けるので、Loop と、
        // Loop に出入りする遷移の間は持ち上げない。遷移の前後で、持ち上げる割合を変える時間（秒）。
        const float BlanketFadeSeconds = 0.3f;

        [SerializeField] AvatarGrounding grounding;
        [SerializeField] AvatarPlacement placement;
        [SerializeField] AvatarActivity activity;

        sealed class Side
        {
            public LimbIK Ik;
            public LimbIK LyingIk;
            public Transform Hand;
            public Transform[] Bones;
            public float Weight;
            public float Velocity;
            public bool Left;
        }

        Side[] sides = System.Array.Empty<Side>();
        Transform root;
        float blanketWeight;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var animator = avatar.GetComponent<Animator>();
            var list = new System.Collections.Generic.List<Side>();
            foreach (var left in new[] { true, false })
            {
                var upper = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                var lower = animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                var hand = animator.GetBoneTransform(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                if (upper == null || lower == null || hand == null) continue;
                LimbIK Chain()
                {
                    var ik = avatar.AddComponent<LimbIK>();
                    ik.solver.SetChain(upper, lower, hand, avatar.transform);
                    ik.solver.goal = left ? AvatarIKGoal.LeftHand : AvatarIKGoal.RightHand;
                    // 曲げる向きと手首の向きは、アニメーションのまま。
                    ik.solver.bendModifier = IKSolverLimb.BendModifier.Animation;
                    ik.solver.maintainRotationWeight = 1f;
                    ik.solver.IKPositionWeight = 0f;
                    ik.solver.IKRotationWeight = 0f;
                    return ik;
                }
                // LimbIK は、曲げる面と腕のひねりの基準を、初期化した時点の姿勢（立つ姿勢）から決める。横になると、この面が実際の肘の位置と
                // 合わず、手首を少し上げるだけで肘が布団の中へ回った。寝る間は、解く直前の姿勢を毎フレーム基準にし直す。bendModifierWeight を
                // 0 にして面だけを渡す方法は、ひねりの基準が初期化した時点のまま残るので使わない。ほかのアクティビティと LimbIK を分けるのは、
                // 椅子に座る途中で腕がまっすぐ伸びるフレームでは、姿勢から求めた面が裏返り、肘が 1 フレームで 28 cm 動いたため。
                var lyingIk = Chain();
                lyingIk.solver.OnPreUpdate += () =>
                {
                    if (lyingIk.solver.IKPositionWeight <= 0f) return;
                    lyingIk.solver.SetBendPlaneToCurrent();
                    lyingIk.solver.InitiateBones();
                };
                list.Add(new Side { Ik = Chain(), LyingIk = lyingIk, Hand = hand, Bones = hand.GetComponentsInChildren<Transform>(), Left = left });
            }
            sides = list.ToArray();
            Debug.Log($"[HandGrounding] LimbIK を、左右 {sides.Length} 本の腕に組んだ");
        }

        void LateUpdate()
        {
            if (grounding == null) return;
            // ベッドが出ているかだけで決めない。ベッドは、縁に座るアクティビティの間も出ていて、膝の上の手や、ベッドを離れる途中の手まで、
            // 掛け布団の高さへ持ち上がる。
            var lying = 0f;
            foreach (var (a, weight) in activity.Weights) if (a.lying) lying += weight;
            var overBed = lying > 0f && placement != null && placement.BedShown;
            // 寝る遷移では、このフレームの中でベッドが動く。既定では、Collider の位置は次の物理の更新まで古い。
            if (overBed) Physics.SyncTransforms();
            var looping = overBed && (activity.CurrentPhase == AvatarActivity.Phase.Loop || activity.EnteringLoop || activity.LeavingLoop);
            blanketWeight = Mathf.MoveTowards(blanketWeight, looping ? 0f : 1f, Time.deltaTime / BlanketFadeSeconds);
            foreach (var side in sides)
            {
                var lowest = side.Left ? grounding.HandLeftLowest : grounding.HandRightLowest;
                // Hips を上げた分は、手も上がっている。
                var lift = float.IsInfinity(lowest) ? 0f : Mathf.Max(0f, grounding.Floor - (lowest + grounding.HipsLift));
                // Hips を下げたせいで床に入った分。下げる量は少しずつ変わるので、そのまま持ち上げても手首は跳ねない。SmoothTime で遅らせると、
                // 床に付いた手が、その間だけ床に入る。
                var lowered = Mathf.Min(lift, Mathf.Max(0f, -grounding.HipsLift));
                if (overBed && !float.IsInfinity(lowest)) lowered = Mathf.Max(lowered, AboveBlanket(side, lowest + grounding.HipsLift) * blanketWeight * lying);
                lift = Mathf.Max(lift, lowered);
                side.Weight = Mathf.SmoothDamp(side.Weight, lift > lowered ? 1f : 0f, ref side.Velocity, SmoothTime);
                var (ik, other) = lying > 0f ? (side.LyingIk, side.Ik) : (side.Ik, side.LyingIk);
                other.solver.IKPositionWeight = 0f;
                ik.solver.IKPositionWeight = lift > 0f ? 1f : 0f;
                ik.solver.IKPosition = side.Hand.position + root.TransformVector(Vector3.up * (lowered + (lift - lowered) * side.Weight));
            }
        }

        // 手（最低点の高さ lowest。ルートの座標）を、掛け布団の表面まで上げる量。AvatarGrounding.Floor を使わないのは、寝る間の Floor が
        // 布団の表面より 5〜6.5 cm 低く、手が布団に隠れるため。布団は枕の側が高いので、最も高い面に手の最低点をそろえると、手が 2 cm
        // 浮いた。骨ごとに表面との差を求め、骨から皮膚までの厚みは、最も低い骨の値を使う。
        float AboveBlanket(Side side, float lowest)
        {
            var (sunk, lowestBone) = (float.NegativeInfinity, float.PositiveInfinity);
            foreach (var bone in side.Bones)
            {
                var position = bone.position;
                lowestBone = Mathf.Min(lowestBone, position.y);
                if (placement.TryGetBlanketHeight(position, out var height)) sunk = Mathf.Max(sunk, height - position.y);
            }
            return float.IsInfinity(sunk) ? 0f : Mathf.Max(0f, (sunk + lowestBone - root.position.y) / root.lossyScale.y - lowest);
        }
    }
}
