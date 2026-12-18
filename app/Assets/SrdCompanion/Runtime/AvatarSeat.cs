using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 椅子に座る身振り（IMERIS.json の seated）の間だけ、アバターのルートを家具の SeatPoint に置く（Item 64）。
    // 実在の製品のパターンは VRChat の VRC Station（座る位置の Transform に利用者を置き、座る姿勢のアニメーションを再生する）。
    // 置く手段は Unity の ParentConstraint で、座る間だけ constraintActive と weight を 1 にし、立つときは weight を 0 にして
    // At Rest の値（座る前の立っていた位置）に戻す。箱、部屋、家具の根の位置と、端末の画面の構図は SrdViewSpaceFit が受け持つ。
    // 座る間は、AvatarActivity のアクティビティ（seated のもの）とフェーズで決める（Item 74）。
    // SrdViewSpaceFit（-1）が同じフレームで ParentConstraint の At Rest を読むので、それより先に動く。
    [DefaultExecutionOrder(-2)]
    public sealed class AvatarSeat : MonoBehaviour
    {
        // IMERIS.json に seated のアクティビティがあるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSeat;
        [SerializeField] AvatarActivity activity;
        // 作業のモードの机、椅子、ノートパソコン（VRSuya の Working。アバターのルートの子で、同期レイヤーが動かす）。無いビルドもある。
        [SerializeField] Transform workProp;
        [SerializeField] Transform furniture;
        [SerializeField] Transform seatPoint;

        Animator animator;
        Transform root;
        ParentConstraint constraint;
        bool colliderOn;
        bool seated;
        bool releaseNextFrame;
        // 椅子の座面の Collider（SceneBuilder.AddSeatCollider）と、それを足すアバターの VRMSpringBone（エプロンの帯、スカートなど）。
        VRM.VRMSpringBoneColliderGroup seatCollider;
        VRM.VRMSpringBone[] springs;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (!hasSeat) return;
            animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            constraint = avatar.AddComponent<ParentConstraint>();
            constraint.AddSource(new ConstraintSource { sourceTransform = seatPoint, weight = 1f });
            constraint.SetTranslationOffset(0, Vector3.zero);
            constraint.SetRotationOffset(0, Vector3.zero);
            constraint.weight = 0f;
            constraint.locked = true;
            constraint.constraintActive = false;
            seatCollider = (workProp != null ? workProp : furniture).GetComponentInChildren<VRM.VRMSpringBoneColliderGroup>(true);
            springs = avatar.GetComponentsInChildren<VRM.VRMSpringBone>(true);
            // 座る、立つフレームで、ParentConstraint がルートを SeatPoint と立っていた位置の間で 1 フレームで動かす（ELF-MN1 では
            // 位置 0.76 m、向き 20 度）。VRMSpringBone の m_center が空だと、揺れものは世界の座標で前の位置から追うので、エプロンの帯が
            // 前へ水平に跳ねた（Item 64 の画面のレビュー。設計は依頼 20261218T084357Z-d23831f9）。m_center をルートにし、揺れものの
            // 前の位置をルートの座標で持たせる。VRM で m_center を設定してある揺れものは、その値を残す。
            var centered = springs.Where(s => s.m_center == null).ToArray();
            foreach (var spring in centered)
            {
                spring.m_center = root;
                spring.Setup(true);
            }
            Debug.Log($"[AvatarSeat] 座るアクティビティあり、座面の Collider {(seatCollider == null ? "なし" : "あり")}、"
                + $"m_center をルートにした VRMSpringBone {centered.Length}/{springs.Length} 個（{string.Join("、", centered.Select(s => s.m_comment))}）、applyRootMotion {animator.applyRootMotion}");
        }

        void LateUpdate()
        {
            if (constraint == null) return;
            if (releaseNextFrame)
            {
                // weight 0 を前のフレームで書き、Constraint がルートを At Rest に戻したあとで止める。立っている間は Constraint が
                // ルートに書かないので、今後ルートを動かす処理を足しても上書きしない。
                constraint.constraintActive = false;
                releaseNextFrame = false;
            }
            // seated のアクティビティの Intro の始まりで座り、Outro の終わり（次の状態への遷移の始まり）で立つ。
            var wantSeated = activity.Current.seated && !activity.Leaving;
            var sat = wantSeated && !seated;
            if (sat) Sit();
            else if (!wantSeated && seated) Stand();
            // 座面の Collider は、座ってタイピングしている Loop の間だけ足す。Intro と Outro の間は、VRSuya の家具のクリップが椅子を
            // 動かす。
            var wantCollider = seated && activity.CurrentPhase == AvatarActivity.Phase.Loop;
            if (wantCollider != colliderOn) SetSeatCollider(wantCollider);

            // Constraint は、このフレームではもう前の weight で評価し終えている。座る、立つフレームの描画でルートが前の位置に
            // 残らないよう（ローカルの確認で、立つフレームだけ体が 45 度ねじれて描かれた）、同じ値をここでも当てる。
            if (sat) root.SetPositionAndRotation(seatPoint.position, seatPoint.rotation);
        }

        void Sit()
        {
            // Unity の文書のとおり、At Rest は local space の値。
            constraint.translationAtRest = root.localPosition;
            constraint.rotationAtRest = root.localRotation.eulerAngles;
            constraint.weight = 1f;
            constraint.constraintActive = true;
            releaseNextFrame = false;
            seated = true;
        }

        // 座っている Loop の間だけ、座面の Collider を SpringBone に足す。UniVRM 0.x は、無効な GameObject の ColliderGroup も数える
        // （SpringBoneSystem が group の null だけを見る）。家具を立っている位置に重ねて置くので、足したままだと、立っている間に
        // スカートが座面に当たる。
        void SetSeatCollider(bool on)
        {
            colliderOn = on;
            if (seatCollider == null) return;
            foreach (var spring in springs)
            {
                var groups = (spring.ColliderGroups ?? System.Array.Empty<VRM.VRMSpringBoneColliderGroup>()).Where(g => g != seatCollider);
                spring.ColliderGroups = (on ? groups.Append(seatCollider) : groups).ToArray();
            }
        }

        void Stand()
        {
            constraint.weight = 0f;
            root.localPosition = constraint.translationAtRest;
            root.localRotation = Quaternion.Euler(constraint.rotationAtRest);
            releaseNextFrame = true;
            seated = false;
            SetSeatCollider(false);
        }
    }
}
