using System.Linq;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 椅子に座る身振り（IMERIS.json の seated）の間だけ、アバターのルートを家具の SeatPoint に置く（Item 64）。
    // 実在の製品のパターンは VRChat の VRC Station（座る位置の Transform に利用者を置き、座る姿勢のアニメーションを再生する）。
    // 置く手段は Unity の ParentConstraint で、座る間だけ constraintActive と weight を 1 にし、立つときは weight を 0 にして
    // At Rest の値（座る前の立っていた位置）に戻す。ELF-MN1 の側の箱と家具は SrdViewSpaceFit が受け持つ。ELF-MN1 を接続して
    // いない間は、端末の画面に家具と部屋を出し、Cinemachine の Group Framing で、斜め前の上から撮る（リファレンスは App Store の
    // gogh の画面）。
    // 状態は、StateMachineBehaviour ではなく、AvatarLookAt と同じく毎フレーム shortNameHash で読む。ChatdollKit の
    // ModelController は CrossFade で身振りを替え、Unity の文書は、割り込みのときに OnStateExit をいつ呼ぶかを書いていない。
    // SrdViewSpaceFit（-1）が同じフレームで weight を読んで箱を移すので、それより先に動く。
    [DefaultExecutionOrder(-2)]
    public sealed class AvatarSeat : MonoBehaviour
    {
        // SceneBuilder が IMERIS.json の seated の身振りから書く。空なら何もしない。Intro と Outro のある身振りは、Intro、Loop、
        // Outro の 3 つの状態を書く。loopStates は、そのうち座ってタイピングしている Loop の状態。
        [SerializeField] string[] seatedStates;
        [SerializeField] string[] loopStates;
        // 作業のモードの机、椅子、ノートパソコン（VRSuya の Working。アバターのルートの子で、同期レイヤーが動かす）。無いビルドもある。
        [SerializeField] Transform workProp;
        [SerializeField] Transform furniture;
        [SerializeField] Transform seatPoint;
        // 座っている間の端末の画面のカメラの見下ろしの角度。App Store の gogh の掲載の 1 枚目に合わせて決めた値で、既製品の既定値ではない。
        const float SeatedCameraPitch = 30f;
        // 座った姿勢の Head の骨の高さに Head の Radius を足した点（家具の根の子）。高さだけを使う。
        [SerializeField] Transform cameraPoint;
        // 座った姿勢の両手の中ほど（家具の根の子）。字幕の帯の上端の線と、カメラの見下ろしの中心の基準にする。
        [SerializeField] Transform keyboardPoint;
        // 座った姿勢の、Head の骨から頭の上端の頂点までの距離（家具の根の座標）。
        [SerializeField] float headRadius;
        [SerializeField] RoomFaces room;
        [SerializeField] CameraFraming framing;
        [SerializeField] CompanionScreen screen;
        [SerializeField] CinemachineBrain brain;
        [SerializeField] CinemachineCamera seatedCamera;
        [SerializeField] CinemachineTargetGroup targetGroup;

        Animator animator;
        Transform root;
        ParentConstraint constraint;
        int[] seatedHashes;
        int[] loopHashes;
        bool colliderOn;
        bool seated;
        bool releaseNextFrame;
        bool connected;
        // 端末の画面に家具を出し、Cinemachine で撮っている間。
        bool onScreen;
        // 椅子の座面の Collider（SceneBuilder.AddSeatCollider）と、それを足すアバターの VRMSpringBone（エプロンの帯、スカートなど）。
        VRM.VRMSpringBoneColliderGroup seatCollider;
        VRM.VRMSpringBone[] springs;
        // 端末の画面の部屋。AvatarSleep（Item 69）と同じ、SceneBuilder が置いた Room.prefab の 2 つ目のインスタンスと、
        // Sony のプラグインの Portrait の既定の箱の寸法、見る人の既定の位置（WatcherAnchor）である。
        [SerializeField] Transform screenPresence;
        [SerializeField] RoomFaces screenRoom;
        [SerializeField] Transform screenWatcher;
        [SerializeField] Vector3 boxMin;
        [SerializeField] Vector3 boxMax;
        // 座る身振りの範囲（家具の根の座標。SrdViewSpaceFit と同じ値）。
        [SerializeField] Bounds seatedExtent;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (seatedStates.Length == 0) return;
            animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            seatedHashes = seatedStates.Select(Animator.StringToHash).ToArray();
            loopHashes = loopStates.Select(Animator.StringToHash).ToArray();
            constraint = avatar.AddComponent<ParentConstraint>();
            constraint.AddSource(new ConstraintSource { sourceTransform = seatPoint, weight = 1f });
            constraint.SetTranslationOffset(0, Vector3.zero);
            constraint.SetRotationOffset(0, Vector3.zero);
            constraint.weight = 0f;
            constraint.locked = true;
            constraint.constraintActive = false;
            // Group Framing は、アバターの範囲（頭、両手、腰）の中ほどを画面の中心に置く。キーボードは入れない（オーナーの
            // 「キャラは常に画面の中心だ」）。
            var radius = headRadius * furniture.lossyScale.x;
            targetGroup.AddMember(animator.GetBoneTransform(HumanBodyBones.Head), 1f, radius);
            foreach (var bone in new[] { HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.Hips })
                targetGroup.AddMember(animator.GetBoneTransform(bone), 1f, 0f);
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
            Debug.Log($"[AvatarSeat] 座る身振り: {string.Join("、", seatedStates)}、Head の Radius {radius:F3} m、座面の Collider {(seatCollider == null ? "なし" : "あり")}、"
                + $"m_center をルートにした VRMSpringBone {centered.Length}/{springs.Length} 個（{string.Join("、", centered.Select(s => s.m_comment))}）、applyRootMotion {animator.applyRootMotion}");
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。家具とカメラは、SrdViewSpaceFit と呼ばれる順序に依存しないよう、
        // 次の LateUpdate で切り替える。
        public void OnDisplayConnectionChanged(bool value)
        {
            connected = value;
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
            var inTransition = animator.IsInTransition(0);
            var current = seatedHashes.Contains(animator.GetCurrentAnimatorStateInfo(0).shortNameHash);
            var next = inTransition && seatedHashes.Contains(animator.GetNextAnimatorStateInfo(0).shortNameHash);
            // seated の状態にいるか、seated の状態へ遷移している間。seated の状態から遷移し始めたら立つ。
            var wantSeated = next || (current && !inTransition);
            var sat = wantSeated && !seated;
            if (sat) Sit();
            else if (!wantSeated && seated) Stand();
            // 座面の Collider は、座ってタイピングしている Loop の間だけ足す。Intro と Outro の間は、VRSuya の家具のクリップが椅子を
            // 動かす。椅子が動く間に Collider を足すと、エプロンの帯がはじかれ、座面の外へ水平に伸びた（Item 64 の見た目のレビュー）。
            // Intro と Outro の無い座る身振りは、座っている間ずっと足す。
            var inLoop = loopHashes.Length == 0
                || (loopHashes.Contains(animator.GetCurrentAnimatorStateInfo(0).shortNameHash) && (!inTransition || loopHashes.Contains(animator.GetNextAnimatorStateInfo(0).shortNameHash)));
            var wantCollider = seated && inLoop;
            if (wantCollider != colliderOn) SetSeatCollider(wantCollider);

            var wantOnScreen = seated && !connected;
            if (wantOnScreen && !onScreen) EnterScreen();
            else if (!wantOnScreen && onScreen) LeaveScreen(hideFurniture: !connected);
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
            // 家具の木はアバターの子で、Furniture の子ではないので、SrdViewSpaceFit と EnterScreen が家具に当てる環境光が届かない。
            if (workProp != null) room.LightFurniture(workProp);
        }

        // 座っている間（Intro と Outro のある身振りでは Loop の間）だけ、座面の Collider を SpringBone に足す。UniVRM 0.x は、無効な GameObject の ColliderGroup も数える
        // （SpringBoneSystem が group の null だけを見る）。端末の画面では、家具を立っている位置に重ねて置くので、足したままだと
        // 立っている間にスカートが座面に当たる。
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

        // 家具を、SeatPoint が立っていた位置に重なり、椅子（SeatPoint の向き）がアバターの右を向くように置く。家具の並びは
        // ELF-MN1 と同じ（家具の根の +X に椅子、机）で、家具の根の向きを立っていた向きにすると、SeatPoint は根の +X を向く。
        void EnterScreen()
        {
            var parent = root.parent;
            var position = parent == null ? constraint.translationAtRest : parent.TransformPoint(constraint.translationAtRest);
            var rotation = Quaternion.Euler(constraint.rotationAtRest);
            if (parent != null) rotation = parent.rotation * rotation;
            furniture.rotation = rotation;
            furniture.position += position - seatPoint.position;
            room.LightFurniture(furniture);
            furniture.gameObject.SetActive(true);

            // 初めの位置は、立っている間のカメラの方位から、群の中ほど（キーボードと頭の上端の中間の高さ）を SeatedCameraPitch 度
            // 見下ろす点にする。向きと距離は Rotation Composer と Group Framing が決めるので、ここで決まるのは見下ろす角度だけである。
            // 机の奥の端の真上（前の設計）からは、ほぼ真上から頭頂を撮り、顔が見えなかった（croaker の見た目のレビュー）。
            var aim = keyboardPoint.position + Vector3.up * (cameraPoint.position.y - keyboardPoint.position.y) * 0.5f;
            var flat = Vector3.ProjectOnPlane(brain.transform.position - aim, Vector3.up);
            var pitch = SeatedCameraPitch * Mathf.Deg2Rad;
            var start = aim + (flat.normalized * Mathf.Cos(pitch) + Vector3.up * Mathf.Sin(pitch)) * flat.magnitude;
            seatedCamera.transform.SetPositionAndRotation(start, Quaternion.LookRotation(aim - start));
            // ELF-MN1 で座っている間と同じく、座る身振りの範囲が箱に収まる倍率で部屋を置く。
            AvatarSleep.PlaceScreenRoom(screenPresence, screenRoom, screenWatcher, boxMin, boxMax, boxMax - boxMin, seatedExtent, furniture.localToWorldMatrix, 0f);
            seatedCamera.Lens = LensSettings.FromCamera(brain.GetComponent<Camera>());
            seatedCamera.gameObject.SetActive(true);
            brain.enabled = true;
            screen.SetCaptionAnchor(keyboardPoint);
            onScreen = true;
        }

        void LeaveScreen(bool hideFurniture)
        {
            screenPresence.gameObject.SetActive(false);
            brain.enabled = false;
            seatedCamera.gameObject.SetActive(false);
            framing.Restore();
            // 接続したときは、家具の位置と有効は SrdViewSpaceFit.Arrange が決める。
            if (hideFurniture) furniture.gameObject.SetActive(false);
            screen.SetCaptionAnchor(null);
            onScreen = false;
        }
    }
}
