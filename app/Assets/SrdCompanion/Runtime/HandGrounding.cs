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
            public Transform Upper;
            public Transform Lower;
            public Transform Hand;
            public Transform[] Bones;
            public float Weight;
            public float Velocity;
            public float ElbowWeight;
            public float ElbowAngle;
            public float ElbowVelocity;
            public bool Lifted;
            public bool Left;
        }

        Side[] sides = System.Array.Empty<Side>();
        Transform root;
        float blanketWeight;

        // 手と足を掛け布団の上へ持ち上げる割合（0〜1）。FootGrounding も使う。
        public float OverBlanket { get; private set; }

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
                // 合わず、手首を少し上げるだけで肘が布団の中へ回った。寝る間は、解く直前の姿勢を毎フレーム基準にし直す。面だけを渡す
                // 方法は、ひねりの基準が初期化した時点のまま残るので使わない。ほかのアクティビティと LimbIK を分けるのは、
                // 椅子に座る途中で腕がまっすぐ伸びるフレームでは、姿勢から求めた面が裏返り、肘が 1 フレームで 28 cm 動いたため。
                var lyingIk = Chain();
                // 面は RaiseElbow が決める。既定の 1 では、LimbIK がアニメーションの面に戻す。基準を毎フレームし直すので、ひねりは残らない。
                lyingIk.solver.bendModifierWeight = 0f;
                var side = new Side { Ik = Chain(), LyingIk = lyingIk, Upper = upper, Lower = lower, Hand = hand, Bones = hand.GetComponentsInChildren<Transform>(), Left = left };
                lyingIk.solver.OnPreUpdate += () =>
                {
                    if (lyingIk.solver.IKPositionWeight <= 0f) return;
                    lyingIk.solver.SetBendPlaneToCurrent();
                    lyingIk.solver.InitiateBones();
                    // 手首を上げないときの目標は、解く時点の手首にする。LateUpdate の時点の位置では、寝始めのフレームで手首が 1.6 cm ずれた。
                    if (!side.Lifted) lyingIk.solver.IKPosition = hand.position;
                    RaiseElbow(side);
                };
                list.Add(side);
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
            OverBlanket = overBed ? blanketWeight * lying : 0f;
            foreach (var side in sides)
            {
                var lowest = side.Left ? grounding.HandLeftLowest : grounding.HandRightLowest;
                // Hips を上げた分は、手も上がっている。
                var lift = float.IsInfinity(lowest) ? 0f : Mathf.Max(0f, grounding.Floor - (lowest + grounding.HipsLift));
                // Hips を下げたせいで床に入った分。下げる量は少しずつ変わるので、そのまま持ち上げても手首は跳ねない。SmoothTime で遅らせると、
                // 床に付いた手が、その間だけ床に入る。
                var lowered = Mathf.Min(lift, Mathf.Max(0f, -grounding.HipsLift));
                if (overBed && !float.IsInfinity(lowest)) lowered = Mathf.Max(lowered, placement.AboveBlanket(side.Bones, lowest + grounding.HipsLift) * OverBlanket);
                lift = Mathf.Max(lift, lowered);
                side.Weight = Mathf.SmoothDamp(side.Weight, lift > lowered ? 1f : 0f, ref side.Velocity, SmoothTime);
                side.ElbowWeight = OverBlanket;
                var (ik, other) = lying > 0f ? (side.LyingIk, side.Ik) : (side.Ik, side.LyingIk);
                other.solver.IKPositionWeight = 0f;
                // 手が布団より上にあっても、肘だけが沈むフレームがあるので、ベッドで寝る間は、手首を上げないときも解く。
                side.Lifted = lift > 0f;
                ik.solver.IKPositionWeight = side.Lifted || overBed ? 1f : 0f;
                ik.solver.IKPosition = side.Hand.position + root.TransformVector(Vector3.up * (lowered + (lift - lowered) * side.Weight));
            }
        }

        // 手首は動かさず、肩と手首を結ぶ軸のまわりに腕を回して、肘の骨を掛け布団の面まで上げる。腕の太さの分（約 3 cm）まで上げないのは、
        // 体が腕の上に乗っていて、0.5 cm 高くするだけで、上腕が服を突き抜けて見えるため。肘を目標の点へ向ける BendModifier.Goal を
        // 使わないのは、目標の点から曲げる面を求めなおすので、上げ始めるフレームで腕のひねりが変わるため。
        void RaiseElbow(Side side)
        {
            var solver = side.LyingIk.solver;
            var shoulder = side.Upper.position;
            var axis = solver.IKPosition - shoulder;
            var (upper, lower, reach) = ((side.Lower.position - shoulder).magnitude, (side.Hand.position - side.Lower.position).magnitude, axis.magnitude);
            axis /= reach;
            var along = (reach * reach + upper * upper - lower * lower) / (2f * reach);
            var radius = Mathf.Sqrt(Mathf.Max(0f, upper * upper - along * along));
            var bend = Vector3.Cross(axis, solver.bendNormal).normalized;
            var elbow = shoulder + axis * along + bend * radius;
            var raise = placement != null && placement.TryGetBlanketHeight(elbow, out var height)
                ? Mathf.Max(0f, (height - elbow.y) * side.ElbowWeight) : 0f;
            // 軸のまわりに angle だけ回した肘の高さは、中心から radius * top * cos(angle - peak)。
            var side90 = Vector3.Cross(axis, bend).y;
            var (peak, top) = (Mathf.Atan2(side90, bend.y), Mathf.Sqrt(side90 * side90 + bend.y * bend.y));
            var angle = 0f;
            if (raise > 0f && radius * top > 1e-5f)
                angle = (peak - Mathf.Sign(peak) * Mathf.Acos(Mathf.Clamp(bend.y / top + raise / (radius * top), -1f, 1f))) * Mathf.Rad2Deg;
            // 起き上がりで腕が布団を離れるときに、要る角度が 1 フレームで 0 に落ちるので、なめらかに変える。
            side.ElbowAngle = Mathf.SmoothDamp(side.ElbowAngle, angle, ref side.ElbowVelocity, SmoothTime);
            solver.bendNormal = Quaternion.AngleAxis(side.ElbowAngle, axis) * solver.bendNormal;
        }
    }
}
