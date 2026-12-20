using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // クリップが決めた量だけ、アバターのルートを下げ、家具の底を床に付ける（Item 82。phone のビーズクッション）。
    // VRSuya の「モア AFK スマートフォン」の Loop は、クッションの骨（BeanBag_Root）を、アバターのルートから 0.44 m 持ち上げる。
    // 座るアバターの Hips も同じ高さに来るので、アバターのルートが床のままだと、クッションの底が床から 0.44 m 浮いた
    // （ローカルの再生モードで、クッションの頂点を BakeMesh して最低点 0.438 m を測った）。
    // 床は ELF-MN1 の底面に固定する（オーナーの「床だけは常にelfの底面と一致させろ」）ので、床は動かさず、アバターと家具を下げる。
    // 下げる量は、AnimatorBuilder が、クリップの Hips の高さから決めて、Animator のパラメーター（PropDrop）を動かす曲線にする
    // （Item 87）。クッションの骨の高さで毎フレーム決めると、Intro で Hips が 0.15 秒で 0.71 m 持ち上がる間、骨は静止の高さより
    // 下にあって、ルートを下げられず、Hips が世界の座標で 0.28 m から 0.99 m へ跳ねた。パラメーターの値は、Animator が遷移の間に
    // 遷移元と遷移先の曲線を混ぜるので、AvatarActivity の重みとも合う。
    // 靴が床より下に入る分は、AvatarGrounding が Hips を上げる（これより後に動く）。
    [DefaultExecutionOrder(-6)]
    public sealed class PropGrounding : MonoBehaviour
    {
        [SerializeField] TextAsset profile;

        // いまルートを下げている量（m）。床の高さは、この分だけルートの原点より下になる（AvatarGrounding が靴の床を決めるのに使う）。
        public float Lowered => applied;
        // このフレームにルートへ足した位置（世界の座標）。AvatarSeat が、座るアクティビティとの遷移の間、ParentConstraint が毎フレーム
        // 書き戻す At Rest に足して、この量を失わないようにする。
        public Vector3 LastDelta { get; private set; }

        static readonly int DropHash = Animator.StringToHash(AnimatorBuilderNames.PropDropParameter);

        Transform root;
        Animator animator;
        float applied;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var activity = AvatarProfile.Parse(profile.text).Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.groundBone));
            if (activity == null) return;
            animator = avatar.GetComponent<Animator>();
            Debug.Log($"[PropGrounding] アクティビティ {activity.id}、パラメーター {AnimatorBuilderNames.PropDropParameter}");
        }

        void LateUpdate()
        {
            LastDelta = Vector3.zero;
            if (animator == null || animator.runtimeAnimatorController == null) return;
            // パラメーターはルートの座標の長さなので、箱に合わせた倍率を掛ける。
            var shift = Mathf.Max(0f, animator.GetFloat(DropHash)) * root.lossyScale.y;
            if (Mathf.Approximately(shift, applied)) return;
            LastDelta = Vector3.up * (applied - shift);
            root.position += LastDelta;
            applied = shift;
        }
    }
}
