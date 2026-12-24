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

        [SerializeField] AvatarGrounding grounding;

        sealed class Side
        {
            public LimbIK Ik;
            public Transform Hand;
            public float Weight;
            public float Velocity;
            public bool Left;
        }

        Side[] sides = System.Array.Empty<Side>();
        Transform root;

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
                var ik = avatar.AddComponent<LimbIK>();
                ik.solver.SetChain(upper, lower, hand, avatar.transform);
                ik.solver.goal = left ? AvatarIKGoal.LeftHand : AvatarIKGoal.RightHand;
                // 曲げる向きと手首の向きは、アニメーションのまま。
                ik.solver.bendModifier = IKSolverLimb.BendModifier.Animation;
                ik.solver.maintainRotationWeight = 1f;
                ik.solver.IKPositionWeight = 0f;
                ik.solver.IKRotationWeight = 0f;
                list.Add(new Side { Ik = ik, Hand = hand, Left = left });
            }
            sides = list.ToArray();
            Debug.Log($"[HandGrounding] LimbIK を {sides.Length} 本組んだ");
        }

        void LateUpdate()
        {
            if (grounding == null) return;
            foreach (var side in sides)
            {
                var lowest = side.Left ? grounding.HandLeftLowest : grounding.HandRightLowest;
                // Hips を上げた分は、手も上がっている。
                var lift = float.IsInfinity(lowest) ? 0f : Mathf.Max(0f, grounding.Floor - (lowest + grounding.HipsLift));
                // Hips を下げたせいで床に入った分。下げる量は少しずつ変わるので、そのまま持ち上げても手首は跳ねない。SmoothTime で遅らせると、
                // 床に付いた手が、その間だけ床に入る。
                var lowered = Mathf.Min(lift, Mathf.Max(0f, -grounding.HipsLift));
                side.Weight = Mathf.SmoothDamp(side.Weight, lift > lowered ? 1f : 0f, ref side.Velocity, SmoothTime);
                side.Ik.solver.IKPositionWeight = lift > 0f ? 1f : 0f;
                side.Ik.solver.IKPosition = side.Hand.position + root.TransformVector(Vector3.up * (lowered + (lift - lowered) * side.Weight));
            }
        }
    }
}
