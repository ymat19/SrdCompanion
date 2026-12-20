using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 家具のクリップが持ち上げる分だけ、アバターのルートを下げ、家具の底を床に付ける（Item 82。phone のビーズクッション）。
    // VRSuya の「モア AFK スマートフォン」の Loop は、クッションの骨（BeanBag_Root）を、アバターのルートから 0.44 m 持ち上げる。
    // 座るアバターの Hips も同じ高さに来るので、アバターのルートが床のままだと、クッションの底が床から 0.44 m 浮いた
    // （ローカルの再生モードで、クッションの頂点を BakeMesh して最低点 0.438 m を測った）。
    // 床は ELF-MN1 の底面に固定する（オーナーの「床だけは常にelfの底面と一致させろ」）ので、床は動かさず、アバターと家具を下げる。
    // 家具の骨が持ち上がった量に合わせて毎フレーム下げるので、Intro と Outro でも、クッションの底は床に付いたままになる。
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

        Transform root;
        Transform bone;
        float rest;
        float limit;
        float applied;

        // AvatarBootstrap.AvatarReady から受ける。Animator が最初に評価する前なので、骨は家具のプレハブの位置にある。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var activity = AvatarProfile.Parse(profile.text).Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.groundBone));
            var path = activity?.groundBone;
            limit = activity?.loopDrop ?? 0f;
            bone = path == null ? null : root.Find(path);
            if (bone == null) return;
            rest = root.InverseTransformPoint(bone.position).y;
            Debug.Log($"[PropGrounding] 骨 {path}、静止の高さ {rest:F3} m");
        }

        void LateUpdate()
        {
            LastDelta = Vector3.zero;
            if (bone == null) return;
            // ルートの子の座標で測るので、ルートを下げても値は変わらない。
            var shift = Mathf.Clamp(root.InverseTransformPoint(bone.position).y - rest, 0f, limit) * root.lossyScale.y;
            if (Mathf.Approximately(shift, applied)) return;
            LastDelta = Vector3.up * (applied - shift);
            root.position += LastDelta;
            applied = shift;
        }
    }
}
