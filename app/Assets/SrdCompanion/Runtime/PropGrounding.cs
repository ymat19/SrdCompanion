using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 家具のクリップが持ち上げる分だけ、アバターのルートを下げ、家具の底を床に付ける（Item 82。phone のビーズクッション）。
    // VRSuya の「モア AFK スマートフォン」の Loop は、クッションの骨（BeanBag_Root）を、アバターのルートから 0.44 m 持ち上げる。
    // 座るアバターの Hips も同じ高さに来るので、アバターのルートが床のままだと、クッションの底が床から 0.44 m 浮いた
    // （ローカルの再生モードで、クッションの頂点を BakeMesh して最低点 0.438 m を測った）。
    // 床は ELF-MN1 の底面に固定する（オーナーの「床だけは常にelfの底面と一致させろ」）ので、床は動かさず、アバターと家具を下げる。
    // 下げる量は 2 つの値を、Animator のパラメーター PropHips で混ぜる（Item 87）。
    //   PropDrop: クリップが決めた量（Intro の後半と Loop）。Intro の区間を飛ばす遷移（AnimatorBuilder.AddSequence）の間も、
    //             Animator が姿勢と同じ割合で混ぜるので、足が床に入る区間でルートを下げ続けない。
    //   Hips の高さ（Outro）: Outro に入ったフレームの Hips の高さ（座っていた高さ）を目標にし、クリップの Hips がそこへ下がる量だけ、
    //             下げる量を減らす。増やさない。Hips が上がる Outro の後半（立ち上がり）で、ルートを下げ直さないため。
    //             PropDrop を Outro の曲線にする案と、Outro を 2 つの状態に分ける案は、遷移の間に Animator が混ぜる muscle の足の高さと、
    //             直線の PropDrop が合わず、AvatarGrounding が Hips を最大 0.136〜0.31 m 持ち上げたので採らなかった。
    // 靴が床より下に入る分は、Outro の間は FootGrounding が足の IK で持ち上げ、それ以外は AvatarGrounding が Hips を上げる（どちらもこれより後に動く）。
    [DefaultExecutionOrder(-6)]
    public sealed class PropGrounding : MonoBehaviour
    {
        [SerializeField] TextAsset profile;

        // いまルートを下げている量（m）。床の高さは、この分だけルートの原点より下になる（AvatarGrounding が靴の床を決めるのに使う）。
        public float Lowered => applied;
        // 下げる量を Hips の高さで決める割合（0〜1）。1 の間（phone の Outro）、AvatarGrounding は Hips を上げず、FootGrounding が足を持ち上げる。
        public float HipsMode { get; private set; }

        static readonly int DropHash = Animator.StringToHash(AnimatorBuilderNames.PropDropParameter);
        static readonly int HipsHash = Animator.StringToHash(AnimatorBuilderNames.PropHipsParameter);

        Transform root;
        Transform hips;
        Animator animator;
        float applied;
        // Hips の高さで決める量の状態（ルートの座標）。目標の高さと、前のフレームの量。
        bool hipsActive;
        float hipsTarget;
        float hipsShift;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var activity = AvatarProfile.Parse(profile.text).Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.groundBone));
            if (activity == null) return;
            animator = avatar.GetComponent<Animator>();
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            Debug.Log($"[PropGrounding] アクティビティ {activity.id}、パラメーター {AnimatorBuilderNames.PropDropParameter}、{AnimatorBuilderNames.PropHipsParameter}");
        }

        void LateUpdate()
        {
            if (animator == null || animator.runtimeAnimatorController == null) return;
            // パラメーターと Hips の高さは、ルートの座標の長さなので、箱に合わせた倍率を掛ける。ルートを下げても、ルートの座標の値は変わらない。
            var scale = root.lossyScale.y;
            HipsMode = Mathf.Clamp01(animator.GetFloat(HipsHash));
            var fromHips = 0f;
            if (HipsMode > 0f)
            {
                // Animator が書いたままの Hips の高さ（AvatarGrounding が上げる前。実行順 -5 より先）。
                var height = root.InverseTransformPoint(hips.position).y;
                if (!hipsActive)
                {
                    (hipsActive, hipsShift) = (true, applied / scale);
                    hipsTarget = height - hipsShift;
                }
                hipsShift = Mathf.Clamp(height - hipsTarget, 0f, hipsShift);
                fromHips = hipsShift;
            }
            else hipsActive = false;
            var shift = Mathf.Lerp(Mathf.Max(0f, animator.GetFloat(DropHash)), fromHips, HipsMode) * scale;
            if (Mathf.Approximately(shift, applied)) return;
            root.position += Vector3.up * (applied - shift);
            applied = shift;
        }
    }
}
