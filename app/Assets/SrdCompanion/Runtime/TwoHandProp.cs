using UnityEngine;

namespace SrdCompanion
{
    // 両手で持つ長い物（ほうき）。物の原点は床に着く先、+Y が柄。柄を両手の握る点に通し、先が床より下に入る分だけ、柄に沿って引き上げる。
    // 穂は幅があり、柄が傾くと先より角が下がるので、角が床に着く高さにする。
    // ほかの持ち物と同じ ParentConstraint で片手に固定しないのは、CMU の記録の人と IMERIS で腕の長さが違い、もう片方の手が柄から
    // 最大 10 cm 離れ、先が床に入るため。体の動きを変える IK は使わない。
    [DefaultExecutionOrder(26000)]
    public sealed class TwoHandProp : MonoBehaviour
    {
        Transform root, hand, otherHand;
        Vector3 grip, otherGrip;
        float length;
        Vector3 halfSize;

        public void Setup(Transform root, Animator animator, AvatarProfile.PropConstraint def)
        {
            this.root = root;
            hand = animator.GetBoneTransform(System.Enum.Parse<HumanBodyBones>(def.bone));
            otherHand = animator.GetBoneTransform(System.Enum.Parse<HumanBodyBones>(def.otherBone));
            (grip, otherGrip, length) = (def.positionOffset, def.otherOffset, def.length);
            // 柄は穂より細いので、メッシュの幅と厚さは、穂の幅と厚さである。
            halfSize = Vector3.Scale(GetComponentInChildren<MeshFilter>().sharedMesh.bounds.extents, transform.localScale);
        }

        void LateUpdate()
        {
            var at = root.InverseTransformPoint(hand.TransformPoint(grip));
            var shaft = (root.InverseTransformPoint(otherHand.TransformPoint(otherGrip)) - at).normalized;
            var tip = at - shaft * length;
            var turn = Quaternion.LookRotation(Vector3.ProjectOnPlane(Vector3.forward, shaft), shaft);
            var corner = tip.y - Mathf.Abs((turn * Vector3.right).y) * halfSize.x - Mathf.Abs((turn * Vector3.forward).y) * halfSize.z;
            // 柄が横になる遷移の途中では、引き上げない（床との交点が遠くなる）。
            if (corner < 0f && shaft.y > 0.5f) tip -= shaft * (corner / shaft.y);
            transform.SetPositionAndRotation(root.TransformPoint(tip), root.rotation * turn);
        }
    }
}
