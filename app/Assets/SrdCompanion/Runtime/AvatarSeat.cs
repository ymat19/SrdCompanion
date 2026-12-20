using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 椅子に座る身振り（IMERIS.json の seated）の間だけ、アバターのルートを家具の SeatPoint に置く（Item 64）。
    // 実在の製品のパターンは VRChat の VRC Station（座る位置の Transform に利用者を置き、座る姿勢のアニメーションを再生する）。
    // 置く手段は Unity の ParentConstraint で、座るアクティビティの間だけ constraintActive にし、weight は AvatarActivity の重み
    // （ベースのレイヤーの遷移の進み）にする。At Rest の値（座る前の立っていた位置）から SeatPoint まで、姿勢（Animator の遷移）と
    // 同じ割合で動く（Item 87。weight を 0 と 1 で切り替えると、遷移の始まりの 1 フレームで、ルートが 0.76 m、45 度動いた）。
    // 箱、部屋、家具の根の位置と、端末の画面の構図は SrdViewSpaceFit が受け持つ。
    // 座る間は、AvatarActivity のアクティビティ（seated のもの）とフェーズで決める（Item 74）。
    // SrdViewSpaceFit（-1）が同じフレームで ParentConstraint の At Rest を読むので、それより先に動く。
    [DefaultExecutionOrder(-2)]
    public sealed class AvatarSeat : MonoBehaviour
    {
        // IMERIS.json に seated のアクティビティがあるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSeat;
        [SerializeField] AvatarActivity activity;
        // 座るアクティビティと、座らないアクティビティ（phone の向きと高さ、寝る高さ）の間の遷移では、どちらもルートを動かす。
        // 座らない側の補正は、前のフレームとの差だけをルートに足す（AvatarPlacement、PropGrounding）ので、ParentConstraint が毎フレーム
        // ルートを書き直すと、足した量が失われた（phone の向き -45 度が、遷移のあと -1 度になった）。この 2 つが足した量を、At Rest に足す。
        [SerializeField] AvatarPlacement placement;
        [SerializeField] PropGrounding propGrounding;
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
            // 座る、立つ間に、ParentConstraint がルートを SeatPoint と立っていた位置の間で動かす（ELF-MN1 では
            // 位置 0.76 m、向き 20 度）。VRMSpringBone の m_center が空だと、揺れものは世界の座標で前の位置から追うので、エプロンの帯が
            // 前へ水平に跳ねた（このときは weight を 1 フレームで切り替えていた）（Item 64 の画面のレビュー。設計は依頼 20261218T084357Z-d23831f9）。m_center をルートにし、揺れものの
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
            // seated のアクティビティの Intro へ入る遷移の始まりから、Outro から出る遷移の終わりまで、重みの分だけ座る。
            var weight = 0f;
            foreach (var (a, w) in activity.Weights) if (a.seated) weight += w;
            weight = Mathf.Clamp01(weight);
            // 座り始めるフレームの量は、Sit が At Rest に写す、ルートの姿勢に入っている。
            var followOffsets = constraint.constraintActive;
            if (weight > 0f && !seated) Sit();
            else if (weight <= 0f && seated) Stand();
            if (seated) constraint.weight = weight;
            if (followOffsets) FollowRootOffsets();
            // 座面の Collider は、座ってタイピングしている Loop の間だけ足す。Intro と Outro の間は、VRSuya の家具のクリップが椅子を
            // 動かす。
            var wantCollider = seated && activity.Current.seated && activity.CurrentPhase == AvatarActivity.Phase.Loop;
            if (wantCollider != colliderOn) SetSeatCollider(wantCollider);
        }

        // AvatarPlacement と PropGrounding が、このフレームにルートへ足した量を、At Rest に足す（立っていた姿勢が、その分だけ動いたことにする）。
        void FollowRootOffsets()
        {
            var move = (placement != null ? placement.LastDelta.position : Vector3.zero) + (propGrounding != null ? propGrounding.LastDelta : Vector3.zero);
            var yaw = placement != null ? placement.LastDelta.yaw : 0f;
            if (move == Vector3.zero && yaw == 0f) return;
            var parent = root.parent;
            constraint.translationAtRest += parent != null ? parent.InverseTransformVector(move) : move;
            var turn = Quaternion.AngleAxis(yaw, Vector3.up);
            var local = Quaternion.Euler(constraint.rotationAtRest);
            constraint.rotationAtRest = (parent != null ? Quaternion.Inverse(parent.rotation) * turn * parent.rotation * local : turn * local).eulerAngles;
        }

        void Sit()
        {
            // Unity の文書のとおり、At Rest は local space の値。
            constraint.translationAtRest = root.localPosition;
            constraint.rotationAtRest = root.localRotation.eulerAngles;
            constraint.weight = 0f;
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
            releaseNextFrame = true;
            seated = false;
            SetSeatCollider(false);
        }
    }
}
