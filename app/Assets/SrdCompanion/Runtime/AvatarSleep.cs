using ChatdollKit;
using ChatdollKit.Model;
using Unity.Cinemachine;
using UnityEngine;

namespace SrdCompanion
{
    // 会話が無い間の寝る動き（Item 69）。ChatdollKit の AIAvatar は、会話が終わって idleTimeout の秒数が経つと Sleep のモードに
    // なる（AIAvatar.UpdateMode）。ChatdollKit の作者（uezo）の README は、そのモードを待機のアニメーションの切り替えに使う方法として、
    // ModelController.AddIdleAnimation の mode "sleep" を挙げている。Sleep のモードの間だけ、ModelController.ChangeIdlingModeAsync で
    // 待機のモードを "sleep" にし、出たら "normal" に戻す。"sleep" の待機は、立っている待機と寝るクリップの抽選（AvatarGestures）。
    // 寝るクリップを再生している間（横になっている間）だけ、ELF-MN1 では、SrdViewSpaceFit が、寝ている範囲を箱（部屋）に収める
    // 倍率にする。端末の画面でも、
    // Skybox の空中に横たわらないよう、同じ部屋（Room.prefab）を同じ計算で置く。カメラは、座っている間（AvatarSeat、Item 64）と
    // 同じく、Cinemachine の Group Framing（既定値）で、寝ているアバターを画面の中心に撮る。箱の全体を収める構図（前の設計）では、
    // 縦長の画面の下端にアバターが小さく映り、見た目のレビューで不合格だった（sockeye、1e2099a）。
    // 箱の寸法と見る人の位置は、接続していない間はプラグインから得られないので、SceneBuilder がビルドのときに、Sony の
    // プラグインの Portrait の既定の寸法（SRDSettings の DefaultBodyBoundsList）と、PortraitSRDisplayManager のプレハブの
    // WatcherAnchor から読んで渡す。
    // ルートは回さない。回すと、AvatarLookAt の Final IK の LookAtController（maxRootAngle の既定値 45 度）が、見る人との角度が
    // 45 度に収まるまでルートを戻した（Item 69 のログ）。
    public sealed class AvatarSleep : MonoBehaviour
    {
        public const string SleepMode = "sleep";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] ModelController modelController;
        // IMERIS.json の sleepMixes があるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSleep;
        // 寝るクリップの Animator の状態の名前（IMERIS.json の sleepMixes の name）。SceneBuilder が渡す。
        [SerializeField] string[] sleepStates;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] CameraFraming framing;
        [SerializeField] Camera screenCamera;
        // 端末の画面で寝ている間のカメラ。CinemachineBrain は AvatarSeat と共用する。
        [SerializeField] CinemachineBrain brain;
        [SerializeField] AvatarSeat seat;
        [SerializeField] CinemachineCamera sleepCamera;
        [SerializeField] CinemachineTargetGroup targetGroup;
        // アバターのルートの座標での、寝るクリップの 1 周の範囲。SceneBuilder がビルドのときに数える。
        [SerializeField] Bounds sleepExtent;
        // アバターのルートの座標での、寝るクリップを通した足の最低点の高さ。寝ている間は、端末の画面の部屋の床をこの高さに置く。
        [SerializeField] float sleepGround;
        // 寝るモードの抱き枕（VRSuya の Sleeping）。AvatarBootstrap がアバターのルートの子に置き、AnimatorBuilder の同期レイヤーが
        // 動かす。無いビルドもある。
        [SerializeField] Transform sleepProp;
        // 端末の画面の部屋。screenPresence は PortraitSRDManager とその Presence に当たり（向きと倍率）、子に部屋と見る人を置く。
        [SerializeField] Transform screenPresence;
        [SerializeField] RoomFaces screenRoom;
        [SerializeField] Transform screenWatcher;
        // screenPresence の中の箱（Sony の Portrait の既定の寸法の DisplayEdges を囲む箱）。
        [SerializeField] Vector3 boxMin;
        [SerializeField] Vector3 boxMax;

        Transform avatarRoot;
        Animator animator;
        int[] sleepHashes;
        bool ready;
        bool sleeping;
        bool lying;
        bool connected;
        bool onScreen;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (!hasSleep) return;
            avatarRoot = avatar.transform;
            animator = avatar.GetComponent<Animator>();
            sleepHashes = System.Array.ConvertAll(sleepStates, Animator.StringToHash);
            // 頭（寝顔）、腰、両手（抱き枕を抱く腕）、両足（足先が画面の端で切れないように）。重み 1、半径 0 は AvatarSeat と同じ。
            foreach (var bone in new[] { HumanBodyBones.Head, HumanBodyBones.Hips, HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot })
                targetGroup.AddMember(animator.GetBoneTransform(bone), 1f, 0f);
            ready = true;
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。
        public void OnDisplayConnectionChanged(bool value)
        {
            connected = value;
        }

        void Update()
        {
            if (!ready) return;
            var nowSleeping = aiAvatar.Mode == AIAvatar.AvatarMode.Sleep;
            if (nowSleeping != sleeping)
            {
                sleeping = nowSleeping;
                Debug.Log($"[AvatarSleep] 待機のモード: {(sleeping ? SleepMode : "normal")}");
                _ = modelController.ChangeIdlingModeAsync(sleeping ? SleepMode : "normal");
            }
            // 寝る状態にいるか、寝る状態へ遷移している間を、横になっている間とする。座る身振りの AvatarSeat と違い、寝る状態から
            // 抜ける遷移の間も横になっているとする。話しかけられて Loop から抜けるとき、0.5 秒のクロスフェードの間はまだ床の上に
            // いるので、遷移の始まりで立っている構図に戻すと、端末の画面にアバターが映らなかった（Item 69 のレビュー）。
            var inTransition = animator.IsInTransition(0);
            var current = System.Array.IndexOf(sleepHashes, animator.GetCurrentAnimatorStateInfo(0).shortNameHash) >= 0;
            var next = inTransition && System.Array.IndexOf(sleepHashes, animator.GetNextAnimatorStateInfo(0).shortNameHash) >= 0;
            var nowLying = current || next;
            if (nowLying != lying)
            {
                lying = nowLying;
                Debug.Log($"[AvatarSleep] 横になっている: {lying}");
                fit.SetSleeping(lying);
                // 抱き枕は家具の Furniture の子ではないので、SrdViewSpaceFit と AvatarSeat が家具に当てる環境光が届かない。
                // その時に使っている部屋から、床と同じ環境光を当てる。
                if (lying && sleepProp != null) (connected ? fit.Room : screenRoom).LightFurniture(sleepProp);
            }
        }

        // カメラは、AvatarSeat（DefaultExecutionOrder -2）の LateUpdate のあとで切り替える。座る身振りから寝るクリップへの
        // クロスフェードでは、同じフレームで AvatarSeat が CinemachineBrain を止め、CameraFraming に戻すので、先に切り替えると
        // 寝ている間のカメラが上書きされる。
        void LateUpdate()
        {
            if (!ready) return;
            var wantOnScreen = lying && !connected;
            if (wantOnScreen && !onScreen)
            {
                EnterScreen();
                onScreen = true;
            }
            else if (!wantOnScreen && onScreen)
            {
                sleepCamera.gameObject.SetActive(false);
                // 寝るクリップから座る身振りへ移ったときは、AvatarSeat が同じ Brain と部屋で撮っている。
                if (!seat.OnScreen)
                {
                    screenPresence.gameObject.SetActive(false);
                    brain.enabled = false;
                    framing.Restore();
                }
                onScreen = false;
            }
        }

        // ELF-MN1 で寝ている間と同じく、寝ている範囲が箱に収まる倍率で部屋を置く。カメラの初めの位置は、ELF-MN1 を見る人の既定の
        // 位置（screenWatcher）にし、腰へ向ける。向きと距離は Rotation Composer と Group Framing が決める。
        void EnterScreen()
        {
            var scale = PlaceScreenRoom(screenPresence, screenRoom, screenWatcher, boxMin, boxMax, boxMax - boxMin, sleepExtent, avatarRoot.localToWorldMatrix, sleepGround);
            var start = screenWatcher.position;
            var aim = animator.GetBoneTransform(HumanBodyBones.Hips).position;
            sleepCamera.transform.SetPositionAndRotation(start, Quaternion.LookRotation(aim - start));
            sleepCamera.Lens = LensSettings.FromCamera(screenCamera);
            sleepCamera.gameObject.SetActive(true);
            brain.enabled = true;
            Debug.Log($"[AvatarSleep] 端末の画面の部屋: 倍率 {scale:F2}、カメラの初めの位置 {start:F3}");
        }

        // 端末の画面の部屋（screenPresence の子の Room.prefab）を、extent（toWorld の座標）が box の大きさの箱に収まる倍率で置き、
        // 倍率を返す。SrdViewSpaceFit.Arrange と同じく、PortraitSRDManager の向き（Y 軸で 180 度）で、範囲の足元を箱の床の中ほどに
        // 重ねる。AvatarSeat（Item 64）も、座っている間に同じ部屋を同じ計算で置く。
        public static float PlaceScreenRoom(Transform screenPresence, RoomFaces screenRoom, Transform screenWatcher, Vector3 boxMin, Vector3 boxMax, Vector3 box, Bounds extent, Matrix4x4 toWorld, float groundY)
        {
            var frame = Quaternion.Euler(0f, 180f, 0f);
            var (scale, feet, _) = SrdViewSpaceFit.FitInBox(frame, extent, toWorld, box, groundY);
            var boxFloor = new Vector3((boxMin.x + boxMax.x) / 2f, boxMin.y, (boxMin.z + boxMax.z) / 2f);
            screenPresence.rotation = frame;
            screenPresence.localScale = Vector3.one * scale;
            screenPresence.position = frame * feet - frame * (boxFloor * scale);
            screenPresence.gameObject.SetActive(true);
            screenRoom.Fit(screenWatcher, boxMin, boxMax, scale);
            return scale;
        }
    }
}
