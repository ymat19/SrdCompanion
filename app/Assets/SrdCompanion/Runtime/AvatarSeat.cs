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
        // SceneBuilder が IMERIS.json の seated の身振りから書く。空なら何もしない。
        [SerializeField] string[] seatedStates;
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
        bool seated;
        bool releaseNextFrame;
        bool connected;
        // 端末の画面に家具を出し、Cinemachine で撮っている間。
        bool onScreen;
        // 椅子の座面の Collider（SceneBuilder.AddSeatCollider）と、それを足すアバターの VRMSpringBone（エプロンの帯、スカートなど）。
        VRM.VRMSpringBoneColliderGroup seatCollider;
        VRM.VRMSpringBone[] springs;
        // 端末の画面に出す部屋（Room.prefab の複製）と、そのスポットを向ける点。最初に座ったときに作る。
        RoomFaces screenRoom;
        Transform screenRoomWatcher;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (seatedStates.Length == 0) return;
            animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            seatedHashes = seatedStates.Select(Animator.StringToHash).ToArray();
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
            seatCollider = furniture.GetComponentInChildren<VRM.VRMSpringBoneColliderGroup>(true);
            springs = avatar.GetComponentsInChildren<VRM.VRMSpringBone>(true);
            Debug.Log($"[AvatarSeat] 座る身振り: {string.Join("、", seatedStates)}、Head の Radius {radius:F3} m、座面の Collider {(seatCollider == null ? "なし" : "あり")}");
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
            SetSeatCollider(true);
        }

        // 座っている間だけ、座面の Collider を SpringBone に足す。UniVRM 0.x は、無効な GameObject の ColliderGroup も数える
        // （SpringBoneSystem が group の null だけを見る）。端末の画面では、家具を立っている位置に重ねて置くので、足したままだと
        // 立っている間にスカートが座面に当たる。
        void SetSeatCollider(bool on)
        {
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
            ShowScreenRoom(start);
            seatedCamera.Lens = LensSettings.FromCamera(brain.GetComponent<Camera>());
            seatedCamera.gameObject.SetActive(true);
            brain.enabled = true;
            screen.SetCaptionAnchor(keyboardPoint);
            onScreen = true;
        }

        // 端末の画面にも、ELF-MN1 と同じ Room.prefab の床と壁を、座っている間だけ出す。部屋の無い Skybox を背にすると、カメラが
        // 見下ろすほど Skybox の下の半球が単色に映り、見下ろさないと机の下の脚が宙に浮いて映った（croaker の見た目のレビュー）。
        // 寸法は、ELF-MN1 の座っている間の部屋（View Space の箱 × SRDViewSpaceScale。ローカルの確認で幅 1.7、高さ 3.2、奥行 1.5 m）に
        // そろえた。奥の壁は、カメラから見てアバターの向こう側に置く。
        void ShowScreenRoom(Vector3 cameraAt)
        {
            var floor = new Vector3(keyboardPoint.position.x, seatPoint.position.y, keyboardPoint.position.z);
            var away = Vector3.ProjectOnPlane(floor - cameraAt, Vector3.up).normalized;
            if (screenRoom == null)
            {
                var anchor = new GameObject("ScreenRoom").transform;
                screenRoom = Instantiate(room, anchor);
                screenRoom.gameObject.SetActive(true);
                screenRoomWatcher = new GameObject("ScreenRoomWatcher").transform;
                screenRoomWatcher.SetParent(anchor, false);
            }
            var root = screenRoom.transform.parent;
            root.SetPositionAndRotation(floor, Quaternion.LookRotation(away));
            root.gameObject.SetActive(true);
            screenRoomWatcher.position = cameraAt;
            screenRoom.Fit(screenRoomWatcher, new Vector3(-0.9f, 0f, -0.75f), new Vector3(0.9f, 3.2f, 0.75f), 1f);
        }

        void LeaveScreen(bool hideFurniture)
        {
            if (screenRoom != null) screenRoom.transform.parent.gameObject.SetActive(false);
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
