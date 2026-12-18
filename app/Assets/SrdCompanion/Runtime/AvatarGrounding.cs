using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // アクティビティのクリップで靴が床（ルートの高さ）より下に入る分だけ、Hips の骨を上げる（Item 75、靴の点滅）。
    // VRSuya の Drinking と Sleeping のクリップを IMERIS に当てると、靴の最低点が床より 1.9〜4.0 cm 下に入り、床の面を上下に
    // またいで点滅した。床は ELF-MN1 の底面に固定する（オーナーの「床だけは常にelfの底面と一致させろ」）ので、床は動かさない。
    // Unity の Foot IK（ステートの m_IKOnFeet）を使わないのは、VRSuya の VRSuya_AFK_ActionLayer.controller でも Drinking と
    // Sleeping のステートでは無効で、同じクリップの手の IK のゴールは IMERIS に合わなかった（指先が 30 cm 下がった）ため。
    // 上げる量は、SceneBuilder がビルド時に、ステートごとに正規化時間の曲線として数える。家具と小道具（抱き枕など）は動かさない。
    // VRMSpringBone と LookAtIK（どちらも LateUpdate）より先に動く。
    [DefaultExecutionOrder(-5)]
    public sealed class AvatarGrounding : MonoBehaviour
    {
        [SerializeField] string[] states = System.Array.Empty<string>();
        [SerializeField] AnimationCurve[] lifts = System.Array.Empty<AnimationCurve>();

        Animator animator;
        Transform root;
        Transform hips;
        int[] hashes = System.Array.Empty<int>();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            hashes = states.Select(Animator.StringToHash).ToArray();
            Debug.Log($"[AvatarGrounding] Hips を上げるステート: {string.Join("、", states.Select((s, i) => $"{s}（最大 {lifts[i].keys.Max(k => k.value) * 100f:F1} cm）"))}");
        }

        float Lift(AnimatorStateInfo info)
        {
            var i = System.Array.IndexOf(hashes, info.shortNameHash);
            if (i < 0) return 0f;
            var t = info.loop ? info.normalizedTime - Mathf.Floor(info.normalizedTime) : Mathf.Clamp01(info.normalizedTime);
            return Mathf.Max(0f, lifts[i].Evaluate(t));
        }

        void LateUpdate()
        {
            if (hips == null) return;
            var lift = Lift(animator.GetCurrentAnimatorStateInfo(0));
            // 遷移の間は、前後のステートのうち大きい方だけ上げ、どちらの姿勢でも靴を床より下に入れない。
            if (animator.IsInTransition(0)) lift = Mathf.Max(lift, Lift(animator.GetNextAnimatorStateInfo(0)));
            if (lift > 0f) hips.position += root.TransformVector(Vector3.up * lift);
        }
    }
}
