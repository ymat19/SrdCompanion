using UnityEngine;

namespace SrdCompanion
{
    // 両手で持つ長い物（ほうき）。物の原点は床に着く先、+Y が柄。柄を両手の握る点に通し、先が床より下に入る分だけ、柄に沿って引き上げる。
    // 穂は幅があり、柄が傾くと先より角が下がるので、角が床に着く高さにする。
    // クリップが transform の localPosition.y と localRotation に書いた値は、手の中のずれ（柄に沿って持ち上げる長さと、柄の向きからの回転）として読む。
    // ほかの持ち物と同じ ParentConstraint で片手に固定しないのは、CMU の記録の人と IMERIS で腕の長さが違い、もう片方の手が柄から
    // 最大 10 cm 離れ、先が床に入るため。体の動きを変える IK は使わない。
    [DefaultExecutionOrder(26000)]
    public sealed class TwoHandProp : MonoBehaviour
    {
        Transform root, hand, otherHand;
        Vector3 grip, otherGrip;
        float length;
        Vector3 halfSize;
        Vector3 axis, otherAxis;
        float shown;

        public void Setup(Transform root, Animator animator, AvatarProfile.PropConstraint def)
        {
            this.root = root;
            hand = animator.GetBoneTransform(System.Enum.Parse<HumanBodyBones>(def.bone));
            otherHand = animator.GetBoneTransform(System.Enum.Parse<HumanBodyBones>(def.otherBone));
            (grip, otherGrip, length) = (def.positionOffset, def.otherOffset, def.length);
            (axis, otherAxis) = (def.shaftAxis.normalized, def.otherShaftAxis.normalized);
            // 柄は穂より細いので、メッシュの幅と厚さは、穂の幅と厚さである。
            halfSize = Vector3.Scale(GetComponentInChildren<MeshFilter>().sharedMesh.bounds.extents, transform.localScale);
        }

        void OnEnable() => shown = 0f;

        // 手首だけを回して、手の中の柄の軸を、柄の向きに合わせる。CMU の記録は手首の向きの誤差が大きく、そのままでは柄が手首を通り抜ける。
        // 腕と体の動きは変えない。両手が柄から離れる遷移の間は、合わせない。
        void Turn(Transform hand, Vector3 axis, Vector3 shaft)
        {
            var from = hand.TransformDirection(axis);
            var weight = shown * Mathf.InverseLerp(90f, 60f, Vector3.Angle(from, shaft));
            hand.rotation = Quaternion.Slerp(Quaternion.identity, Quaternion.FromToRotation(from, shaft), weight) * hand.rotation;
        }

        void LateUpdate()
        {
            // Animator が書いた値を、下の SetPositionAndRotation が上書きする前に読む。
            var (lift, offset) = (transform.localPosition.y, transform.localRotation);
            shown = Mathf.MoveTowards(shown, 1f, Time.deltaTime / 0.3f);
            // 手首を回すと握る点も動き、柄の向きが変わるので、2 回合わせる。
            for (var i = 0; i < 2; i++)
            {
                var along = (otherHand.TransformPoint(otherGrip) - hand.TransformPoint(grip)).normalized;
                Turn(hand, axis, along);
                Turn(otherHand, otherAxis, along);
            }
            var at = root.InverseTransformPoint(hand.TransformPoint(grip));
            var other = root.InverseTransformPoint(otherHand.TransformPoint(otherGrip));
            var shaft = (other - at).normalized;
            var turn = Quaternion.LookRotation(Vector3.ProjectOnPlane(Vector3.forward, shaft), shaft) * offset;
            // ずれの回転は、両手の間の中ほどを中心にする。手から離れる長さが、両手で同じになる。
            shaft = turn * Vector3.up;
            var tip = (at + other) / 2f - shaft * (length + Vector3.Distance(at, other) / 2f);
            var corner = tip.y - Mathf.Abs((turn * Vector3.right).y) * halfSize.x - Mathf.Abs((turn * Vector3.forward).y) * halfSize.z;
            // 柄が横になる遷移の途中では、引き上げない（床との交点が遠くなる）。
            if (corner < 0f && shaft.y > 0.5f) tip -= shaft * (corner / shaft.y);
            tip += shaft * lift;
            transform.SetPositionAndRotation(root.TransformPoint(tip), root.rotation * turn);
        }
    }
}
