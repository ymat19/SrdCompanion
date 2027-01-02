using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // ベースのレイヤーの状態が遷移する間か、ある状態の間だけ、IMERIS.json の armArcs に書いた腕を、体の横と前へわずかに回す。遷移は 2 つの姿勢をまっすぐ混ぜるので、
    // 体の前で重ねた手を腰や胸に移す途中で、手と前腕が胴を通る。
    // 遷移の行で回す量は sin²(π × 遷移の進み) で、遷移の両端では 0 なので、遷移元と遷移先の姿勢は変わらない。量の山の位置は、進みを累乗してずらす（peak）。
    // 山を後ろへずらすと、下がり方が Speed の上限に掛かり、遷移のあとも 0.1 秒ほど量が残る。
    // 差分のクリップ（AnimatorBuilder.Fitted）にしないのは、待機はループするので、始めの差分が毎周期に出て、途中から別の状態へ移るときには
    // 効かないためである。DanceArms で直さないのは、体に入ってから回すので、0.5 秒の遷移に間に合わないためである。Animator の遷移には、
    // 重みの曲線も、途中の姿勢も指定できない（AnimatorStateTransition の文書を見た）。
    // 状態の間ずっと回す行（state）も、差分のクリップにしない。上着を着ているときだけ回すので、服で切り替わらないクリップでは作れないためである。
    // DanceArms（9000）が体に入った深さを測る前に回す。
    [DefaultExecutionOrder(8999)]
    public sealed class TransitionArms : MonoBehaviour
    {
        // 量の、1 秒あたりの変化の上限（1 が全部）。遷移が割り込みで途切れて、進みが 0 に戻っても、腕が跳ばない。
        const float Speed = 8f;

        // 肘が真横へ張った姿勢の近くで、肘の回転を減らし始める長さ（m）。真横をまたぐと回す向きが逆になるので、そのままだと肘が跳ぶ。
        const float ElbowFlip = 0.03f;

        [SerializeField] TextAsset profile;
        [SerializeField] AvatarDance dance;

        sealed class Arc
        {
            public int From, To, State;
            public AvatarProfile.ArmArc Setting;
            public float Amount;
        }

        Animator animator;
        Arc[] arcs = System.Array.Empty<Arc>();
        (Transform upper, Transform lower, Transform hand)[] arms;
        SkinnedMeshRenderer[] jackets = System.Array.Empty<SkinnedMeshRenderer>();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            animator = avatar.GetComponent<Animator>();
            static int Hash(string state) => string.IsNullOrEmpty(state) ? 0 : Animator.StringToHash(state);
            var settings = AvatarProfile.Parse(profile.text);
            arcs = settings.armArcs.Select(a => new Arc { From = Hash(a.from), To = Hash(a.to), State = Hash(a.state), Setting = a }).ToArray();
            jackets = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => settings.jacket.meshes.Contains(r.name)).ToArray();
            arms = new[]
            {
                (animator.GetBoneTransform(HumanBodyBones.LeftUpperArm), animator.GetBoneTransform(HumanBodyBones.LeftLowerArm), animator.GetBoneTransform(HumanBodyBones.LeftHand)),
                (animator.GetBoneTransform(HumanBodyBones.RightUpperArm), animator.GetBoneTransform(HumanBodyBones.RightLowerArm), animator.GetBoneTransform(HumanBodyBones.RightHand)),
            };
        }

        void LateUpdate()
        {
            if (animator == null || arcs.Length == 0) return;
            var moving = animator.IsInTransition(0);
            var now = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
            var (from, to, progress) = moving ? (now, animator.GetNextAnimatorStateInfo(0).shortNameHash, Mathf.Clamp01(animator.GetAnimatorTransitionInfo(0).normalizedTime)) : (0, 0, 0f);
            var jacket = false;
            foreach (var cloth in jackets) jacket |= cloth.enabled && cloth.gameObject.activeInHierarchy;
            foreach (var arc in arcs)
            {
                var wanted = 0f;
                if (!string.IsNullOrEmpty(arc.Setting.jacket) && (arc.Setting.jacket == "with") != jacket) wanted = 0f;
                else if (arc.State != 0) wanted = (now == arc.State ? 1f - progress : 0f) + (moving && to == arc.State ? progress : 0f);
                else if (moving && (arc.From == 0 || arc.From == from) && (arc.To == 0 || arc.To == to))
                {
                    var wave = Mathf.Sin(Mathf.PI * Mathf.Pow(progress, Mathf.Log(0.5f) / Mathf.Log(arc.Setting.peak)));
                    wanted = wave * wave;
                }
                // 遷移が替わっても、前の遷移の量は Speed で 0 に戻しながら足し続けるので、腕が跳ばない。
                arc.Amount = Mathf.MoveTowards(arc.Amount, wanted, Speed * Time.deltaTime);
                // 踊る間も、下の Animator では待機が切り替わり続けるので、踊りの重みの分だけ減らす。
                var share = arc.Amount * (1f - dance.Share);
                if (share <= 0f) continue;
                Turn(0, arc.Setting.left, share);
                Turn(1, arc.Setting.right, share);
            }
        }

        void Turn(int side, AvatarProfile.ArmTurn turn, float share)
        {
            var (upper, lower, hand) = arms[side];
            var body = animator.transform;
            var outward = side == 0 ? -body.right : body.right;
            if (turn.open != 0f) upper.rotation = Quaternion.AngleAxis((side == 0 ? -turn.open : turn.open) * share, body.forward) * upper.rotation;
            if (turn.forward != 0f) upper.rotation = Quaternion.AngleAxis(-turn.forward * share, body.right) * upper.rotation;
            if (turn.elbow == 0f) return;
            // 肘は、肩と手首を結ぶ軸のまわりに外へ回す。手の位置と向きは変わらない。
            var rotation = hand.rotation;
            var axis = (hand.position - upper.position).normalized;
            var sign = Mathf.Clamp(Vector3.Dot(Vector3.Cross(axis, lower.position - upper.position), outward) / ElbowFlip, -1f, 1f);
            upper.rotation = Quaternion.AngleAxis(sign * turn.elbow * share, axis) * upper.rotation;
            hand.rotation = rotation;
        }
    }
}
