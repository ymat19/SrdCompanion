using System.Collections.Generic;
using System.Linq;
using SRD.Core;
using UnityEngine;
using UnityEngine.Animations;
using VRM;

namespace SrdCompanion
{
    // ELF-MN1 に出すアバターの全体を、Sony の文書（Spatial Clipping）の "Basically you should arrange the objects so that
    // they do not come out of the Spatial Reality Display View Space." のとおり、プラグインの Gizmo が描く View Space の
    // 箱に収める。手段は Sony の「Spatial Reality Display View Space Scaling」の、SRDViewSpaceScale による View Space の
    // 大きさの調整である。箱の手前の面より手前に出た所は、Spatial Clipping をオンにすると切られ、断面が見える（ビルド 338）。
    // 余白の取り方は Sony の文書に無い。箱の中を部屋にしたので、足を床（箱の下の面）に立たせ、頭の上に背の高さの
    // Headroom の分の壁を見せる（品質ゲートの合格の条件 3。Gatebox の筒の中の頭上の余白に合わせた 5〜10% の上端）。
    // 幅と奥行きは中ほどに置く。
    // 揺れもの（SpringBone）と LookAtIK が回す分は、設定値から上限を導くと物理的に起きない向きまで含んで数倍に
    // なり、使えなかった。その分は含めない。範囲はビルドのときに SceneBuilder が数えて渡す。実行時に数えると、iPad で 6.7 秒、
    // 画面が止まった（ビルド 341）。
    // アクティビティ（Item 74。AvatarActivity）に入るときは、Intro の始まりから Loop の範囲を収める倍率へ向かい、出るときは、
    // Outro の始まりから次の状態（次のアクティビティの Loop か、立っている状態）の倍率へ向かう。Intro と Outro の間に全部の範囲を収める倍率を挟むと、引いてから寄る動きになった
    // （オーナーの「最初から最終的な状態に向かって遷移して欲しい」）。倍率は範囲の幅と高さだけで決め、奥行では決めない
    // （箱は奥行が最も小さく、奥行で決めると、前後に動く飲むモードが小さく映った）。横になる Loop の範囲は、SceneBuilder が頭から膝までにする。
    // 部屋は世界に固定し、箱（View Space）はそれをのぞく窓として、位置と倍率を動かす。部屋の壁は、全部のアクティビティの範囲と、
    // Loop の間の家具と小道具の範囲の外側に置くので、窓から出た家具や脚は、壁を突き抜けずに部屋の中へ続く。箱の手前の面は、
    // Loop で表示する物の最も手前の点に合わせる（Sony の文書の Spatial Clipping）。遷移の途中でそれより前へ出る物は、箱を動かさずに
    // 面の上に平らに描く（KeepShoesInView、SrdFrontViews）。対象は箱の横の
    // 中ほどに置き、箱の底はいつも部屋の床に置く（オーナーの「床だけは常にelfの底面と一致させろ」）。倍率と中ほどは
    // Mathf.SmoothDamp で変え、smoothTime は Cinemachine の CinemachineGroupFraming の Damping の既定値を使う。座る、立つフレームも
    // 同じである。SeatPoint を立っていた位置に重ねてあり（Arrange）、ルートの位置は動かないので、中ほどを 1 フレームで移すと、部屋だけがずれて見える。
    // 端末の画面（ELF-MN1 を接続していない間）にも、同じ計算で ELF-MN1 と同じ内容を映す（Item 74 の設計の 5 節。オーナーの
    // 「スマホモードもelfと同じ内容を表示するようにできないのか」）。対象は、接続しているときは PortraitSRDManager、接続していない
    // ときは端末の画面の部屋（screenPresence。Sony のプラグインの Portrait の既定の箱の寸法）である。端末の画面のカメラは、
    // 見る人の既定の位置（WatcherAnchor）に置き、そこからパネル（箱の手前の下の辺と奥の上の辺を結ぶ面）の 4 隅を通る、中心の
    // ずれた視錐台で描く（Unity の Camera.projectionMatrix の文書の PerspectiveOffCenter の例）。
    // マネージャーの LateUpdate（既定の順序 0）が、同じフレームで Presence の位置と大きさから SRD のカメラを決めるので、
    // それより先に動く。
    [DefaultExecutionOrder(-1)]
    public sealed class SrdViewSpaceFit : MonoBehaviour
    {
        const float Headroom = 0.1f;
        // CinemachineGroupFraming の `public float Damping = 2f;`（Tooltip "How aggressively the camera tries to frame the group."）。
        const float Damping = 2f;
        // 踊り始める前の、立つ構図へ動く時間と、踊る間に引く時間。踊りは構図が止まってから始めるので（Settled）、待つ時間を短くする。
        public const float DanceDamping = 1f;
        // 構図が目標に着いたとみなす差（m と、倍率の比）。
        const float SettledDistance = 0.001f;
        // 端末の画面のカメラの描く範囲の手前と奥（世界の m。倍率が 1 のとき）。箱の中だけを描くので、Unity の Camera の既定値
        // （0.3 と 1000）では手前の床が切れる。倍率に比例させる。
        const float ScreenNear = 0.01f;
        const float ScreenFar = 20f;

        [SerializeField] PortraitSRDManager manager;

        // アバターのルートの座標での、立っている待機と身振りの 1 周の範囲。
        [SerializeField] Bounds extent;

        // ELF-MN1 の中の部屋（奥の壁と床）。SceneBuilder が Presence の子に置く。
        [SerializeField] RoomFaces room;

        // 椅子の SeatPoint を持つ家具の根（シーンのルート。世界に固定）。座るアクティビティの範囲は、この座標で数える。
        [SerializeField] Transform furniture;

        // Intro、Loop、Outro のあるアクティビティごとの範囲（SceneBuilder がビルドのときに数える）。seated のものは家具の根の座標、
        // ほかはアバターのルートの座標。
        [SerializeField] string[] activityIds = System.Array.Empty<string>();
        [SerializeField] Bounds[] activityExtents = System.Array.Empty<Bounds>();
        [SerializeField] Bounds[] activityLoopExtents = System.Array.Empty<Bounds>();
        [SerializeField] bool[] activitySeated = System.Array.Empty<bool>();
        // AvatarProfile.Activity.framing。0 のアクティビティは、Solve の既定の枠。
        [SerializeField] float[] activityFramingWidth = System.Array.Empty<float>();
        [SerializeField] float[] activityFramingTop = System.Array.Empty<float>();
        // 家具と小道具の Loop の間の範囲（activityExtents と同じ座標）。無いアクティビティは大きさ 0。
        [SerializeField] Bounds[] activityPropLoopExtents = System.Array.Empty<Bounds>();
        // 自動の構図の対象。立つ待機と身振り、アクティビティの Loop の間に、顔の中心と両手の骨が通る点（activityLoopExtents と同じ座標）。
        [System.Serializable]
        public struct FramingPoints
        {
            public Vector3[] face, hands;
            // Loop の始めの 2 秒（Damping）の間の、靴の頂点の外側の点。
            public Vector3[] shoes;
            // 体と服の左右の端。AvatarProfile.Activity.centerBody が true のアクティビティだけが持つ。
            public Vector3[] body;
        }
        [SerializeField] AvatarGrounding grounding;
        [SerializeField] FramingPoints standPoints;
        [SerializeField] FramingPoints[] activityPoints = System.Array.Empty<FramingPoints>();
        // AvatarProfile.Activity.posture。同じ姿勢のアクティビティは、同じ構図で映す。
        [SerializeField] string[] activityPostures = System.Array.Empty<string>();

        [SerializeField] AvatarActivity activity;
        [SerializeField] CompanionScreen screen;
        [SerializeField] AvatarRoutine routine;
        [SerializeField] WorkLog work;
        ElfInfo info;
        ResourceRequest infoRequest;
        // 寝る間とスマホの間に、アバターのルートを動かす（AvatarPlacement）。立っていた姿勢は、動かした分を戻した値にする。
        [SerializeField] AvatarPlacement placement;

        // 端末の画面の部屋。screenPresence は PortraitSRDManager とその Presence に当たり（向きと倍率）、子に部屋と見る人を置く。
        [SerializeField] Transform screenPresence;
        [SerializeField] RoomFaces screenRoom;
        [SerializeField] Transform screenWatcher;
        [SerializeField] Vector3 screenBoxMin;
        [SerializeField] Vector3 screenBoxMax;
        [SerializeField] Camera screenCamera;

        // いま使っている部屋（ELF-MN1 か端末の画面）。
        public RoomFaces Room => connected ? room : screenRoom;
        public bool OnElf => connected;
        public SrdFrontViews FrontViews { get; private set; }

        Transform avatar;
        // AvatarSeat がアバターのルートに付ける。座っている間は At Rest の値が立っていた位置である。
        ParentConstraint seat;

        // Arrange が決め、LateUpdate が毎フレーム使う値。LateUpdate では割り当てをしないよう、範囲の計算は Arrange でだけ行う。
        bool arranged;
        bool connected;
        Transform target;
        Transform presence;
        Transform watcher;
        Vector3 boxMin;
        Vector3 boxMax;
        Quaternion frame;
        float unit;
        Vector3 boxFloor;
        float standingScale;
        Vector3 standingFeet;
        // 壁紙の 1 枚の大きさを決める、立つ待機の倍率（StandingWidthFraming をかける前の値）。
        float wallpaperScale;
        // activityIds と同じ順に、Loop の範囲の倍率と中ほど。
        float[] loopScales = System.Array.Empty<float>();
        Vector3[] loopFeet = System.Array.Empty<Vector3>();
        int arrangedIndex = -1;
        // frame の座標での範囲（m）。
        Vector3 boxSize;
        Vector3 standMin, standMax;
        Vector3[] fullMin, fullMax, loopMin, loopMax;
        float[] propLoopMinZ = System.Array.Empty<float>();
        float boxStandingScale;
        float standGround;
        // TargetScale と TargetFeet が同じフレームで同じ Solve を 2 回行わないよう、そのフレームの結果を持つ。
        (float scale, Vector3 feet) targeted;
        int targetFrame = -1;
        float scale;
        float scaleVelocity;
        Vector3 feet;
        Vector3 feetVelocity;
        float shadowTarget;
        float shadowDistancePerScale;
        AvatarProfile.Activity litActivity;

        // 利用者が操作した視点（Item 89 の 3.9）。部屋とアバターは動かさず、カメラ（箱と見る人）だけを、アバターの頭の高さの点を中心に、
        // 左右 orbitYaw、上下 orbitPitch だけ回す。出典と、Cinemachine を使わない理由は、Place のコメント。
        // zoom は 1 で自動の構図、panX と panY は frame の座標での箱の移動量。値は保存しない（アプリを開き直すと自動の構図）。
        // 指に追従させるため、操作したフレームは SmoothDamp を掛けない（接続した直後に Damping を掛けないのと同じ扱い）。
        const float MinZoom = 0.5f;
        // 立つ姿勢で、頭が画面の高さの約 6 割になるまで寄れる。
        const float MaxZoom = 3.6f;
        // 上下の範囲は、Unity の Starter Assets（Third Person Controller）の既定値 TopClamp = 70、BottomClamp = -30 と同じ。負が見上げる向き。
        const float MaxPitch = 70f;
        const float MinPitch = -30f;
        // カメラ（見る人の位置）を、床からこの高さ（m）より下に置かない（Cinemachine Decollider の Terrain Resolution と同じ扱い）。
        // 床の格子と重ならず、床すれすれから見上げる構図になる値として、試作で決めた（出典の数値は無い）。
        const float CameraFloorMargin = 0.08f;
        // 部屋の大きさとスポットの向きを決める候補（FixRoom）に足す、上下の傾き。8d2a8e2 の値のまま。変えると、操作していない自動の構図のスポットの
        // 向きが変わるので、MaxPitch とは分けて持つ。
        const float RoomFitPitch = 60f;
        float orbitYaw;
        float orbitPitch;
        float zoom = 1f;
        float panX;
        float panY;
        bool snapView;
        // 指を離したときのログに出す、操作の間の Reframe の最大の時間とフレーム数。
        float reframeMaxMs;
        int gestureFrames;
        Transform headBone;
        readonly Vector3[] occlusionPoints = new Vector3[2];
        Vector3 standPosition;
        Matrix4x4 standingMatrix;
        bool wallpaperFixed;

        // 視点を操作した。回した、傾けた、ズームした、動かしたのどれかが、自動の構図と違う間は true。
        public bool ViewModified => orbitYaw != 0f || orbitPitch != 0f || zoom != 1f || panX != 0f || panY != 0f;
        public event System.Action ViewModifiedChanged;

        void Start()
        {
            manager.OnSRDManagerReadyEvent.AddListener(Apply);
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。
        public void OnDisplayConnectionChanged(bool value)
        {
            if (value) return;
            connected = false;
            arranged = false;
            // 部屋は世界に固定し、マネージャーの子から外してあるので、マネージャーと一緒には無効にならない。
            room.gameObject.SetActive(false);
            ShowInfo();
            if (avatar != null) ArrangeScreen();
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
            if (FrontViews == null) FrontViews = gameObject.AddComponent<SrdFrontViews>();
            FrontViews.Info = info;
            FrontViews.Fit(avatarObject);
            seat = null;
            if (manager.IsConnectionActive) Apply();
            else ArrangeScreen();
        }

        void Apply()
        {
            // 同じ OnSRDManagerReadyEvent で先に SrdDisplaySwitch.OnReady が切断していたら、部屋を当てない。
            if (avatar == null || !manager.IsConnectionActive) return;
            var (min, max) = ViewSpaceBox();
            Arrange(manager.Presence, min, max, DefaultWatcher(manager.Presence));
        }

        Transform defaultWatcher;

        // ELF-MN1 の見る人の既定の位置（プレハブの WatcherAnchor。端末の画面と同じ screenWatcher の値）を、Presence の子に置く。
        // SRDCameras.WatcherCameraObject を使わないのは、それが WatcherAnchor の子で、顔の追跡はアンカーの方を動かすため、
        // localPosition がいつも原点になるからである。見る人がパネルの面上にいる計算になり、Solve の倍率が 0 から NaN になって、
        // ELF-MN1 も端末の画面も描けなくなった（ビルド 528）。
        Transform DefaultWatcher(Transform p)
        {
            if (defaultWatcher == null) defaultWatcher = new GameObject("DefaultWatcher").transform;
            defaultWatcher.SetParent(p, false);
            var toPresence = Quaternion.Inverse(p.localRotation);
            defaultWatcher.SetLocalPositionAndRotation(toPresence * screenWatcher.localPosition / p.localScale.x, toPresence * screenWatcher.localRotation);
            return defaultWatcher;
        }

        void ArrangeScreen()
        {
            screenPresence.gameObject.SetActive(true);
            screenPresence.rotation = YawRotation();
            screenPresence.localScale = Vector3.one;
            Arrange(screenPresence, screenBoxMin, screenBoxMax, screenWatcher);
        }

        // presence と箱を、Apply の中で求めずに引数で受ける。エディタでは接続できず Apply が戻るので、ローカルで ELF-MN1 の部屋を
        // 描いて確認するときは、プレハブの Presence と機器の寸法で、リフレクションで呼ぶ。見る人には、実機と同じ DefaultWatcher に
        // その Presence を渡した値を渡す（プレハブの WatcherAnchor を渡した確認では、ビルド 528 の NaN を見つけられなかった）。
        void Arrange(Transform arrangedPresence, Vector3 min, Vector3 max, Transform arrangedWatcher)
        {
            connected = arrangedPresence != screenPresence;
            srdCameras = connected ? new SRDCameras(manager) : null;
            if (connected) FrontViews.Arrange(srdCameras.LeftEyeCamera, srdCameras.RightEyeCamera);
            presence = arrangedPresence;
            watcher = arrangedWatcher;
            (boxMin, boxMax) = (min, max);
            screenPresence.gameObject.SetActive(!connected);
            if (connected)
            {
                // プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、UniVRM 0.x のアバターは +Z を向くので、
                // マネージャーを Y 軸で 180 度回す。Presence はマネージャーの子で、向きと大きさは機器ごとの補正。
                manager.transform.rotation = YawRotation();
                target = manager.transform;
                frame = YawRotation() * presence.localRotation;
                unit = presence.localScale.x;
            }
            else
            {
                target = screenPresence;
                frame = YawRotation();
                unit = 1f;
            }
            var box = (boxMax - boxMin) * unit;
            boxFloor = new Vector3((boxMin.x + boxMax.x) / 2f, boxMin.y, (boxMin.z + boxMax.z) / 2f) * unit;
            // 立った範囲と家具の位置は、つながるたびに立っていた位置から求める。座っている間は、アバターのルートが椅子にあるので、
            // AvatarSeat が座る前に書いた ParentConstraint の At Rest の値を使う。
            var (standingPosition, standRotation) = StandingPose();
            standPosition = standingPosition;
            var standing = Matrix4x4.TRS(standPosition, standRotation, avatar.lossyScale);
            standingMatrix = standing;
            Vector3 size;
            (standingScale, standingFeet, size) = FitInBox(frame, extent, standing, box, 0f);
            Debug.Log($"[SRD] {(connected ? "ELF-MN1" : "端末の画面")}の箱に合わせた: 箱 {box * standingScale:F3} m（倍率 {standingScale:F2}、Presence の中の箱 {boxMax - boxMin:F4}）、"
                + $"アバターの範囲 {size:F3} m（ビルド時に数えた範囲 {extent.size:F3} m）");
            if (furniture != null)
            {
                // 家具の根（SeatPoint の親）は、立っていた向きにし、SeatPoint を立っていた位置に重ねる。座る、立つフレームに、
                // ルートが横へ動かないようにするためである。座るアクティビティの家具（VRSuya の Working）はアバターのルートの子なので、
                // 座っている間は SeatPoint に付いて描かれる。
                furniture.rotation = standRotation;
                var seatPoint = furniture.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "SeatPoint");
                furniture.position += standPosition - (seatPoint != null ? seatPoint.position : furniture.position);
            }
            boxSize = box;
            headBone = avatar.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Head);
            boxStandingScale = standingScale;
            standGround = standingFeet.y;
            wallpaperFixed = false;
            var (propMin, propMax) = Reframe(true);
            // 接続した直後は、前の状態が無いので Damping を掛けない（CinemachineGroupFraming の
            // `var damping = vcam.PreviousStateIsValid && deltaTime >= 0 ? Damping : 0;`）。
            arrangedIndex = CurrentIndex();
            targetFrame = -1;
            scale = TargetScale();
            feet = TargetFeet();
            shadowTarget = scale;
            (scaleVelocity, feetVelocity) = (0f, Vector3.zero);
            if (furniture != null) furniture.gameObject.SetActive(arrangedIndex >= 0 && activitySeated[arrangedIndex]);
            Place();
            FixRoom(propMin, propMax, true);
            litActivity = null;
            LightProp();
            FitShadows(presence, watcher, boxMin, boxMax, ShadowResolution.High);
            // Shadow Distance は、見る人から箱の最も遠い角までか、広げる前の部屋の対角線のうち長い方の 2 倍にし、倍率に比例させる。
            QualitySettings.shadowDistance = Mathf.Max(QualitySettings.shadowDistance, 2f * Vector3.Distance(litMin, litMax));
            shadowDistancePerScale = QualitySettings.shadowDistance / scale;
            arranged = true;
        }

        // frame の向きに依存する計算（立つ範囲、アクティビティの範囲、家具と小道具の範囲、箱の倍率と中ほど）。視点を回して frame が替わるたびに、
        // もう一度行う。壁紙の 1 枚の大きさは、回しても変わらないよう、最初の 1 回だけ決める。
        (Vector3 propMin, Vector3 propMax) Reframe(bool log)
        {
            var count = activityIds.Length;
            (standMin, standMax) = InFrame(frame, Corners(extent).Select(standingMatrix.MultiplyPoint3x4));
            if (!wallpaperFixed)
            {
                (wallpaperScale, _) = Solve(standMin, standMax, standMin.z);
                wallpaperFixed = true;
            }
            (standingScale, standingFeet) = Solve(standMin, standMax, standMin.z, StandingWidthFraming, StandingTopLimit);
            if (fullMin == null || fullMin.Length != count) (fullMin, fullMax, loopMin, loopMax) = (new Vector3[count], new Vector3[count], new Vector3[count], new Vector3[count]);
            if (propLoopMinZ.Length != count) propLoopMinZ = new float[count];
            var (propMin, propMax) = (Vector3.positiveInfinity, Vector3.negativeInfinity);
            if (loopScales.Length != count) (loopScales, loopFeet) = (new float[count], new Vector3[count]);
            for (var i = 0; i < count; i++)
            {
                var toWorld = activitySeated[i] ? furniture.localToWorldMatrix : standingMatrix;
                (fullMin[i], fullMax[i]) = InFrame(frame, Corners(activityExtents[i]).Select(toWorld.MultiplyPoint3x4));
                (loopMin[i], loopMax[i]) = InFrame(frame, Corners(activityLoopExtents[i]).Select(toWorld.MultiplyPoint3x4));
                propLoopMinZ[i] = float.PositiveInfinity;
                if (i < activityPropLoopExtents.Length && activityPropLoopExtents[i].size != Vector3.zero)
                {
                    var (pMin, pMax) = InFrame(frame, Corners(activityPropLoopExtents[i]).Select(toWorld.MultiplyPoint3x4));
                    propLoopMinZ[i] = pMin.z;
                    (propMin, propMax) = (Vector3.Min(propMin, pMin), Vector3.Max(propMax, pMax));
                }
                (loopScales[i], loopFeet[i]) = Solve(loopMin[i], loopMax[i], Mathf.Min(loopMin[i].z, propLoopMinZ[i]), FramingWidth(i), FramingTop(i));
                if (log) Debug.Log($"[SRD] {activityIds[i]} の倍率: Intro と Loop の間 {loopScales[i]:F2}（立つの {loopScales[i] / standingScale:F3} 倍）、範囲 {fullMax[i] - fullMin[i]:F3} m");
            }
            CollectPostures();
            return (propMin, propMax);
        }

        // frame と部屋は回さない。左右の回転は、カメラだけを動かす（Place）。
        Quaternion YawRotation() => Quaternion.Euler(0f, 180f, 0f);

        void LateUpdate()
        {
            if (!arranged || avatar == null) return;
            var index = CurrentIndex();
            if (index != arrangedIndex)
            {
                arrangedIndex = index;
                if (furniture != null && Seated) furniture.gameObject.SetActive(true);
                QualitySettings.shadowDistance = shadowDistancePerScale * Mathf.Max(scale, TargetScale());
                LightProp();
            }
            if (snapView)
            {
                snapView = false;
                gestureFrames++;
                targetFrame = -1;
                (scale, feet) = (TargetScale(), TargetFeet());
                (scaleVelocity, feetVelocity) = (0f, Vector3.zero);
            }
            var targetScale = TargetScale();
            if (targetScale != shadowTarget)
            {
                // 倍率を変える途中で影が切れないよう、いまと行き先の倍率のうち大きい方で当てる。
                shadowTarget = targetScale;
                QualitySettings.shadowDistance = shadowDistancePerScale * Mathf.Max(scale, targetScale);
            }
            var targetFeet = TargetFeet();
            var damping = routine.Dancing ? DanceDamping : Damping;
            if (feet != targetFeet)
            {
                feet = Vector3.SmoothDamp(feet, targetFeet, ref feetVelocity, damping);
                if ((feet - targetFeet).sqrMagnitude < 1e-10f) (feet, feetVelocity) = (targetFeet, Vector3.zero);
            }
            if (scale != targetScale)
            {
                scale = Mathf.SmoothDamp(scale, targetScale, ref scaleVelocity, damping);
                if (Mathf.Approximately(scale, targetScale))
                {
                    (scale, scaleVelocity) = (targetScale, 0f);
                    QualitySettings.shadowDistance = shadowDistancePerScale * targetScale;
                }
            }
            if (connected && Seated && TargetIndex == arrangedIndex)
            {
                // 机が出る前に着くよう、手前の面だけは、中ほどと倍率より先に、座る構図の位置へ動かす（KeepShoesInView と同じ LeadDamping）。
                var lead = Front(targetFeet, targetScale) + feet.z - Front(feet, scale);
                if (lead < feet.z) (feet.z, feetVelocity.z) = (Mathf.SmoothDamp(feet.z, lead, ref leadVelocity, LeadDamping), 0f);
            }
            clipping = Seated && TargetIndex == arrangedIndex && (clipping || Mathf.Abs(Front(feet, scale) - Front(targetFeet, targetScale)) < ClipDistance);
            manager.IsSpatialClippingActive = clipping;
            // 回している間も動かすと、回転の中心（頭）が揺れる飲むモードで、箱が前後に行き来した。
            // 踊る間は、体と足が画面に収まるように動きの側を合わせてある（AvatarDance）。振り付けの手足を追うと、部屋が左右に揺れる。
            if (!routine.Performing && connected && !Seated && zoom <= 1f && panX == 0f && panY == 0f && orbitYaw == 0f && orbitPitch == 0f) KeepShoesInView();
            // ズーム、移動、回転の操作中は、操作の処理（ApplyView と Place）に任せる。
            if (!routine.Performing && zoom == 1f && panX == 0f && panY == 0f && orbitYaw == 0f && orbitPitch == 0f && (scale != targetScale || feet != targetFeet)) KeepInView();
            Place();
            // 座るアクティビティを終え、倍率が戻り終わったら家具を隠す。
            if (furniture != null && furniture.gameObject.activeSelf && !(arrangedIndex >= 0 && activitySeated[arrangedIndex]) && scale == targetScale)
                furniture.gameObject.SetActive(false);
        }

        // 立つ構図で止まっているか。
        public bool Settled => arranged && arrangedIndex < 0 && TargetIndex < 0
            && (feet - TargetFeet()).magnitude < SettledDistance && Mathf.Abs(scale / TargetScale() - 1f) < SettledDistance;

        bool Seated => arrangedIndex >= 0 && activitySeated[arrangedIndex];

        // 座る間、手前の面より前を切るか。箱が座る構図に着いてから切る。座り始めから切ると、箱が着くまで（約 6 秒）のうち始めの
        // 約 3 秒、手前の面より前にある机の脚と天板が切れて見える。着くまでと、立ち始めてからは、ほかの動作と同じく、SrdFrontViews が面の上に平らに描く。
        bool clipping;
        // 箱の手前の面が、座る構図の位置からこの距離（m）まで近づいたら、着いたとみなす。
        const float ClipDistance = 0.005f;
        float Front(Vector3 center, float size) => center.z - boxSize.z * size / 2f;

        // 構図が向かう先のアクティビティの番号。Outro の間は、次のアクティビティ。
        int TargetIndex => arrangedIndex >= 0 && (activity.Leaving || activity.CurrentPhase == AvatarActivity.Phase.Outro)
            ? System.Array.IndexOf(activityIds, activity.Next.id) : arrangedIndex;

        // いまのアクティビティの番号（activityIds の中）。立っているときは -1。
        int CurrentIndex() => activity.Ready ? System.Array.IndexOf(activityIds, activity.Current.id) : -1;

        // 倍率と箱の位置を、パネルに映る範囲で決める（Item 74 の設計の 5 節。CinemachineGroupFraming と同じ、画面上の枠取り）。
        // 対象の範囲の 8 隅を、見る人の既定の位置からパネル（箱の手前の下の辺から奥の上の辺までの面）へ投影し、その範囲を
        // パネルの横の中ほどに置き、幅か高さの大きい方が FramingSize になる倍率にする。投影は倍率と位置で変わるので、繰り返して求める
        // （bakekujira の試作で 40 回で収束した）。箱の手前の面は、nearestZ（表示している物の最も手前の点）より手前に出さない。
        // CinemachineGroupFraming の `public float FramingSize = 0.8f;`。
        const float FramingSize = 0.8f;
        // 立つ待機だけ、幅の枠と上端を、FramingSize の値より外へ広げる。範囲は身振り全部（腕を広げる Idle で幅 0.71 m、立った体は
        // 0.5 m）の手前の角を投影した範囲なので、体より大きく映る。FramingSize の枠のままだと、立った体がパネルの高さの 61% に
        // 収まった（オーナーの「平常時の立ち姿が小さすぎる」、ビルド 555）。Replika や Tolan のように、立った体がパネルの高さの
        // 大半を占めるまで寄る。腕を広げる身振りの手前の角は、パネルの横の辺と上の辺に触れる。頭の上には、パネルの高さの 14% の壁が映る。値は
        // Replika と Tolan の構図に倣った経験値で、出典の数値は無い。
        const float StandingWidthFraming = 1.3f;
        const float StandingTopLimit = 0.98f;
        bool solveFailureLogged;
        float FramingWidth(int i) => i < activityFramingWidth.Length && activityFramingWidth[i] > 0f ? activityFramingWidth[i] : FramingSize;
        float? FramingTop(int i) => i < activityFramingTop.Length && activityFramingTop[i] > 0f ? activityFramingTop[i] : null;
        // 箱の底（ELF-MN1 の底面）は、いつも部屋の床（standGround）に置く（オーナーの「床だけは常にelfの底面と一致させろ」）。
        // CinemachineGroupFraming のように対象を縦の中ほどへ動かすと、箱の底が床より下に出て、床の下が見えた。縦は動かさない代わりに、
        // 対象の上端を、中ほどに置いたときと同じ高さ（FramingSize の余白の半分だけ上の辺から下）に収める。
        (float scale, Vector3 feet) Solve(Vector3 min, Vector3 max, float nearestZ, float widthFraming = FramingSize, float? topLimitOverride = null)
        {
            var s = boxStandingScale;
            var f = new Vector3((min.x + max.x) / 2f, standGround, (min.z + max.z) / 2f);
            var topLimit = topLimitOverride ?? 1f - (1f - FramingSize) / 2f;
            var w = watcher.localPosition * unit;
            var a = new Vector3(boxMin.x, boxMin.y, boxMin.z) * unit;
            var b = new Vector3(boxMax.x, boxMin.y, boxMin.z) * unit;
            var c = new Vector3(boxMin.x, boxMax.y, boxMax.z) * unit;
            for (var n = 0; n < 40; n++)
            {
                f.z = (min.z + max.z) / 2f;
                var front = f.z - boxSize.z * s / 2f;
                if (nearestZ < front) f.z -= front - nearestZ;
                var o = f - boxFloor * s;
                var eye = o + w * s;
                var (pa, pb, pc) = (o + a * s, o + b * s, o + c * s);
                var (vr, vu) = (pb - pa, pc - pa);
                var normal = Vector3.Cross(vr, vu);
                var (uMin, uMax, vMin, vMax) = (float.PositiveInfinity, float.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity);
                for (var i = 0; i < 8; i++)
                {
                    var p = new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
                    var d = p - eye;
                    var q = eye + d * (Vector3.Dot(pa - eye, normal) / Vector3.Dot(d, normal));
                    var u = Vector3.Dot(q - pa, vr) / vr.sqrMagnitude;
                    var v = Vector3.Dot(q - pa, vu) / vu.sqrMagnitude;
                    (uMin, uMax, vMin, vMax) = (Mathf.Min(uMin, u), Mathf.Max(uMax, u), Mathf.Min(vMin, v), Mathf.Max(vMax, v));
                }
                var fill = Mathf.Max(uMax - uMin, vMax - vMin);
                s *= Mathf.Pow(Mathf.Max(fill / widthFraming, vMax / topLimit), 0.6f);
                f.x += ((uMin + uMax) / 2f - 0.5f) * boxSize.x * s * 0.8f;
            }
            if (float.IsFinite(s) && s > 0f && float.IsFinite(f.x) && float.IsFinite(f.y) && float.IsFinite(f.z)) return (s, f);
            // NaN を SRDViewSpaceScale と部屋に渡すと、ELF-MN1 も端末の画面も何も描かなくなる。箱に合わせた倍率で描き続ける。
            if (!solveFailureLogged) Debug.LogError($"[SRD] 倍率を求められなかった（倍率 {s}、位置 {f}、見る人 {w}）。箱に合わせた倍率 {boxStandingScale:F2} にする");
            solveFailureLogged = true;
            return (boxStandingScale, new Vector3((min.x + max.x) / 2f, standGround, (min.z + max.z) / 2f));
        }

        (float scale, Vector3 feet) Targeted()
        {
            if (targetFrame == Time.frameCount) return targeted;
            targetFrame = Time.frameCount;
            var index = TargetIndex;
            (float scale, Vector3 feet) auto;
            float centerZ, nearestZ;
            if (index < 0)
            {
                auto = (standingScale, standingFeet);
                (centerZ, nearestZ) = ((standMin.z + standMax.z) / 2f, standMin.z);
            }
            else
            {
                auto = (loopScales[index], loopFeet[index]);
                (centerZ, nearestZ) = ((loopMin[index].z + loopMax[index].z) / 2f, Mathf.Min(loopMin[index].z, propLoopMinZ[index]));
            }
            // 上の auto は、全身の構図で、回したときに引く先になる。自動の構図は、姿勢ごとに 1 つに固定する（Framing）。
            var whole = auto;
            auto = Framing(index);
            // 利用者がズームアウトを重ねても、部屋を用意してある範囲（MinZoom）より引かない。
            if (routine.PerformingWide) auto = PullBack(auto, Mathf.Max(routine.PerformingShare, MinZoom / zoom), centerZ, nearestZ);
            // 回している間は、回した角度に応じて、全身の構図へ線形に近づける（設計書 item91 の 6.2）。寄った構図は、頭が上の辺の近くにあり、
            // 見下ろす角度が浅いので、回すと体の手前の部分が頭を隠した。t は 0 から連続して増えるので、回し始めに構図は跳ばない。
            // 45 度で全身の構図になる。45 度は試作で決めた値で、出典の数値は無い。全身の構図の方が寄っているときは、自動の構図のまま。
            // 上下の角度で距離を変える点は、Cinemachine 3.1 の CinemachineOrbitalFollow の Orbit Style の Three Ring と同じ考え方。
            var yawDegrees = Mathf.Min(orbitYaw, 360f - orbitYaw);
            var blend = Mathf.Clamp01(Mathf.Max(yawDegrees, Mathf.Abs(orbitPitch)) / OrbitBlendDegrees);
            if (blend > 0f && whole.scale > auto.scale) auto = (Mathf.Lerp(auto.scale, whole.scale, blend), Vector3.Lerp(auto.feet, whole.feet, blend));
            targeted = ApplyView(auto, centerZ, nearestZ);
            return targeted;
        }

        // 左右と上下に回すときの中心（設計書 item91 の 6.1）。顔の中心の x と z、頭の骨の高さの点。自動の構図は、箱の中ほどが顔と手の中ほどへ動くので、
        // 箱の中ほど（feet.x、feet.z）を中心にすると、中心が頭から外れ、回すと顔が画面の外へ出た。three.js の OrbitControls の target を、
        // 対象の頭に置くのと同じ。
        Vector3 OrbitPivot()
        {
            if (headBone == null) return new Vector3(feet.x, HeadHeight(), feet.z);
            var face = FacePosition();
            return new Vector3(face.x, HeadHeight(), face.z);
        }

        // 自動の構図の値。App Store の製品の画面と、立体ディスプレイの製品の写真で、頭の上の余白と頭の大きさを実測して決めた（2026-12-22）。
        // 髪の先が最も高くなる身振りで、画面の上端から 12% 空ける。立つ待機では 13.5% 空き、全身を映す製品の中央値と同じになる（Traicy 11.6〜14.1%、
        // Hey Lin 13.5%、Larc 14%、Tolan 22%、Gatebox の筒の窓 21%）。端末の画面では、ヘッダーの下端からも TopMarginScreen だけ空ける。
        // 座る姿勢と横になる姿勢は、立つ構図の 1.33 倍より大きくは映さない。頭の大きさは画面の高さの約 21% になり、腰から上を映す Hey Lin の 22% を越えない。
        // 頭の上の余白は、最も低く座る game で 30% になり、机に向かう姿を映す Chill with You（30〜33%）と同じになる。
        const float TopMargin = 0.12f;
        const float TopMarginScreen = 0.035f;
        const float SideMargin = 0.05f;
        const float HandRadius = 0.06f;
        const float PostureCap = 1.33f;
        // 顔の円の上端から髪の先までの長さ（立つ範囲の高さに対する比）。IMERIS を描いた画素の上端で測った。
        const float HairTopRatio = 0.013f;
        const float OrbitBlendDegrees = 45f;
        // 端末の画面で、描く領域の上端から見出しの下端までの割合。CompanionScreen が知らせる。ELF-MN1 に接続している間は使わない。
        float screenTopInset;
        public float ScreenTopInset
        {
            get => screenTopInset;
            set
            {
                // 描く領域の大きさが初めて決まったとき（0 から変わったとき）は、構図を目標へ即座に合わせる。起動直後は、Arrange の時点の値（0）で
                // 求めた構図から SmoothDamp で寄るので、数秒、引いた構図が映った（CinemachineGroupFraming の PreviousStateIsValid が偽のときに Damping を
                // 掛けないのと同じ扱い）。以降の変化（端末を回したとき）は、なめらかに動かす。
                if (screenTopInset == 0f && value != 0f) snapView = true;
                if (screenTopInset != value) framings = null;
                screenTopInset = value;
            }
        }
        // 端末の画面で、PlaceScreenCamera が視野を、描く領域の縦横比へ広げる比。
        float Widen => !connected && ScreenViewAspect > 0f ? ScreenViewAspect / ScreenPanelAspect : 1f;

        // 箱（倍率 s、位置 f）で、frame の座標の点を、見る人の既定の位置からパネルへ投影する関数。戻り値は描く領域の座標（左下が 0、右上が 1）で、
        // 端末の画面では、PlaceScreenCamera が広げた視野の座標に直す。
        System.Func<Vector3, (float u, float v)> Projector(float s, Vector3 f)
        {
            var o = f - boxFloor * s;
            var eye = o + watcher.localPosition * unit * s;
            var pa = o + new Vector3(boxMin.x, boxMin.y, boxMin.z) * unit * s;
            var pb = o + new Vector3(boxMax.x, boxMin.y, boxMin.z) * unit * s;
            var pc = o + new Vector3(boxMin.x, boxMax.y, boxMax.z) * unit * s;
            var (vr, vu) = (pb - pa, pc - pa);
            var normal = Vector3.Cross(vr, vu);
            var widen = Widen;
            return p =>
            {
                var d = p - eye;
                var q = eye + d * (Vector3.Dot(pa - eye, normal) / Vector3.Dot(d, normal));
                var u = Vector3.Dot(q - pa, vr) / vr.sqrMagnitude;
                var v = Vector3.Dot(q - pa, vu) / vu.sqrMagnitude;
                return widen >= 1f ? (0.5f + (u - 0.5f) / widen, v) : (u, 0.5f + (v - 0.5f) * widen);
            };
        }

        // 姿勢が替わり、構図が次の姿勢へ動いている途中だけ、顔と手が領域から出る分を直す（Position Composer の Hard Limits）。体は約 1 秒で
        // 立ち上がるが、構図は Damping の 2 秒で動くので、直さないと、床から立つときに頭がヘッダーに重なる。構図が止まっている間は呼ばない。
        // 横は Hard Limits のようにすぐには直さず、速さに上限を付ける。phone の Intro は、横へ倒れ込んで 0.7 秒で戻るので、すぐに直すと、
        // カメラが 0.5 秒で領域の幅の 6 割を往復した。上限は、寝る姿勢から立つときの構図の速さ（毎秒 0.19）に近い経験値で、出典の数値は無い。
        const float KeepInViewSpeed = 0.25f;
        void KeepInView()
        {
            var face = FacePosition();
            var r = Mathf.Max(FaceHalfWidth, FaceHalfHeight);
            var topHard = connected ? 1f : 1f - ScreenTopInset;
            for (var n = 0; n < 4; n++)
            {
                var top = Projector(scale, feet)(face + Vector3.up * HeadTop).v;
                if (top <= topHard) break;
                (scale, scaleVelocity) = (scale * top / topHard, 0f);
            }
            var project = Projector(scale, feet);
            var animator = avatar.GetComponent<Animator>();
            var (left, right) = (project(face + Vector3.left * r).u, project(face + Vector3.right * r).u);
            foreach (var bone in new[] { HumanBodyBones.LeftHand, HumanBodyBones.RightHand })
            {
                var hand = Quaternion.Inverse(frame) * animator.GetBoneTransform(bone).position;
                left = Mathf.Min(left, project(hand + Vector3.left * HandRadius).u);
                right = Mathf.Max(right, project(hand + Vector3.right * HandRadius).u);
            }
            var outside = Mathf.Min(left, 0f) + Mathf.Max(right - 1f, 0f);
            if (outside == 0f) return;
            var step = KeepInViewSpeed * Time.deltaTime;
            (feet.x, feetVelocity.x) = (feet.x + Mathf.Clamp(outside, -step, step) * boxSize.x * scale * Mathf.Max(Widen, 1f), 0f);
        }

        // ELF-MN1 で、靴が、見る人の目とパネルの下の辺を通る面より下に出て、画面の下の辺で切れないよう、箱を手前へ出す（Item 95）。足は約 0.3 秒で
        // 0.26 m 前へ出るが、構図は Damping の 2 秒で動く。
        // 手前の面より前へ出たアバターと、持っている物は、切らずに見せる。箱を手前へ出して全部を収める方法を採らないのは、本を持って立つだけで
        // 部屋とアバターが動き、飲むモードでは表示する範囲が行き来したため。部屋と家具は、飛び出しが長く続かないよう、手前の面で切る（SceneBuilder.ClipAtFront）。
        // 手前へ出た部分は、SrdFrontView が面の上に平らに描く。IsSpatialClippingActive をオンにするのは、机が見る人の目の前まで飛ぶ、
        // 座るアクティビティで、箱が着いたあとだけである。
        // 測った靴の位置だけを追うと、箱が足と同じ速さで急に動くので、入るときは、Loop の靴の位置へ LeadDamping で先に動かす。
        // 足が出る前に着くよう、Damping より短くする。
        const float LeadDamping = 0.3f;
        float leadVelocity;
        // 見る人の目が、既定の位置より高いとき（度）の分の余裕。
        const float EyeMargin = 10f;
        void KeepShoesInView()
        {
            // 高さ 1 m の点が、手前の面より前へ出てよい長さ。
            var eye = (watcher.localPosition - new Vector3(0f, boxMin.y, boxMin.z)) * unit;
            var perHeight = 1f / Mathf.Tan(Mathf.Atan2(eye.y, -eye.z) + EyeMargin * Mathf.Deg2Rad);
            var down = new Vector3(0f, -perHeight, -1f);
            // 靴の点 p が下の辺で切れない、手前の面の最も奥の位置は、p.z + (p.y - 床) * perHeight である。
            float CenterZ(float reach) => -reach - standGround * perHeight + boxSize.z * scale / 2f;
            var (z, lead) = (feet.z, feet.z);
            var index = TargetIndex;
            if (index >= 0 && activityPoints[index].shoes is { Length: > 0 } points)
            {
                var toFrame = Matrix4x4.Rotate(Quaternion.Inverse(frame)) * standingMatrix;
                lead = CenterZ(points.Max(p => Vector3.Dot(toFrame.MultiplyPoint3x4(p), down)));
            }
            if (lead < feet.z) z = Mathf.SmoothDamp(feet.z, lead, ref leadVelocity, LeadDamping);
            else leadVelocity = 0f;
            if (grounding.ShoeReach(frame * down) is float reach) z = Mathf.Min(z, CenterZ(reach));
            // 手前へ向かう速度は残す。0 にすると、Loop の構図へ向かう動きが止まる。
            if (z < feet.z) (feet.z, feetVelocity.z) = (z, Mathf.Min(feetVelocity.z, 0f));
        }

        // 姿勢ごとの構図の対象（frame の座標）。0 番が立つ姿勢、i + 1 番が activityIds の i 番。
        struct Posture
        {
            public Vector3[] Face, Hands, Body;
            // 体と、家具と小道具の範囲。
            public Vector3 BodyMin, BodyMax;
            public float NearZ, FarZ;
        }
        const string StandPosture = "stand";
        Posture[] postures = System.Array.Empty<Posture>();
        // postures と同じ順の構図。描く領域の大きさか箱が替わったら、null にして求め直す。
        (float scale, Vector3 feet)[] framings;

        string PostureOf(int i) => i < activityPostures.Length && !string.IsNullOrEmpty(activityPostures[i]) ? activityPostures[i] : activityIds[i];

        void CollectPostures()
        {
            Posture Of(FramingPoints points, Matrix4x4 toWorld, Vector3 bodyMin, Vector3 bodyMax, Bounds props)
            {
                var toFrame = Matrix4x4.Rotate(Quaternion.Inverse(frame)) * toWorld;
                var (nearZ, farZ) = (bodyMin.z, bodyMax.z);
                if (props.size != Vector3.zero)
                {
                    var (propMin, propMax) = InFrame(frame, Corners(props).Select(toWorld.MultiplyPoint3x4));
                    (bodyMin, bodyMax, nearZ) = (Vector3.Min(bodyMin, propMin), Vector3.Max(bodyMax, propMax), Mathf.Min(nearZ, propMin.z));
                }
                return new Posture
                {
                    Face = points.face.Select(toFrame.MultiplyPoint3x4).ToArray(), Hands = points.hands.Select(toFrame.MultiplyPoint3x4).ToArray(),
                    Body = points.body.Select(toFrame.MultiplyPoint3x4).ToArray(),
                    BodyMin = bodyMin, BodyMax = bodyMax, NearZ = nearZ, FarZ = farZ,
                };
            }
            var own = activityIds.Select((_, i) => (key: PostureOf(i), posture: Of(activityPoints[i], activitySeated[i] ? furniture.localToWorldMatrix : standingMatrix,
                    loopMin[i], loopMax[i], activityPropLoopExtents[i])))
                .Prepend((key: StandPosture, posture: Of(standPoints, standingMatrix, standMin, standMax, default))).ToArray();
            var merged = own.GroupBy(o => o.key, o => o.posture).ToDictionary(g => g.Key, g => new Posture
            {
                Face = g.SelectMany(q => q.Face).ToArray(), Hands = g.SelectMany(q => q.Hands).ToArray(), Body = g.SelectMany(q => q.Body).ToArray(),
                BodyMin = g.Select(q => q.BodyMin).Aggregate(Vector3.Min), BodyMax = g.Select(q => q.BodyMax).Aggregate(Vector3.Max), NearZ = g.Min(q => q.NearZ), FarZ = g.Max(q => q.FarZ),
            });
            postures = own.Select(o => merged[o.key]).ToArray();
            framings = null;
        }

        // 自動の構図。姿勢ごとに 1 つで、同じ姿勢の間は、腕や頭がどう動いてもカメラを動かさない。Cinemachine の State-Driven Camera（アニメーションの
        // 状態にカメラを割り当て、別のカメラの状態に替わったときだけ切り替える）と同じ方式である。CinemachineGroupFraming のように、対象のいまの範囲へ
        // 毎フレーム合わせると、腰に手を当てる、胸に手を当てる、だけでカメラが横に 103 px 動いた（オーナーの「いちいちカメラ動くのはおかしいだろ」）。
        (float scale, Vector3 feet) Framing(int index)
        {
            if (framings == null)
            {
                framings = new (float, Vector3)[postures.Length];
                framings[0] = SolvePosture(postures[0], 0f);
                for (var n = 1; n < postures.Length; n++) framings[n] = SolvePosture(postures[n], framings[0].scale / PostureCap);
                Debug.Log($"[SRD] 姿勢ごとの構図（倍率）: 立つ {framings[0].scale:F2}、{string.Join("、", activityIds.Select((id, i) => $"{id} {framings[i + 1].scale:F2}"))}");
            }
            return framings[index + 1];
        }

        // 箱の手前の面を nearestZ より手前に出さない範囲で、centerZ に近い奥行きの中ほど。
        float BoxCenterZ(float s, float centerZ, float nearestZ) => Mathf.Min(centerZ, nearestZ + boxSize.z * s / 2f);

        // 見る人の既定の位置からパネルへ対象を投影し、頭の上端が TopMargin の余白に、顔と両手が左右の辺の内側に収まる最小の倍率と、箱の位置を、
        // 60 回の繰り返しで求める。床（箱の底）は、部屋の床（standGround）に置く。
        (float scale, Vector3 feet) SolvePosture(Posture posture, float minScale)
        {
            var (centerZ, nearestZ) = ((posture.NearZ + posture.FarZ) / 2f, posture.NearZ);
            var faceRadius = Mathf.Max(FaceHalfWidth, FaceHalfHeight);
            // ビルド時の範囲は、靴底が床の下に出ている。実行時は AvatarGrounding がその分だけ体を持ち上げるので、頭も同じだけ高くする。
            var hair = Vector3.up * (HeadTop + Mathf.Max(0f, standGround - standMin.y));
            var tops = posture.Face.Select(p => p + hair).ToArray();
            var sides = posture.Face.SelectMany(p => new[] { p + Vector3.left * faceRadius, p + Vector3.right * faceRadius })
                .Concat(posture.Hands.SelectMany(p => new[] { p + Vector3.left * HandRadius, p + Vector3.right * HandRadius })).ToArray();
            var body = new Bounds();
            body.SetMinMax(posture.BodyMin, posture.BodyMax);
            (float min, float max) Across(System.Func<Vector3, (float u, float v)> project, IEnumerable<Vector3> points)
            {
                var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
                foreach (var p in points)
                {
                    var u = project(p).u;
                    (min, max) = (Mathf.Min(min, u), Mathf.Max(max, u));
                }
                return (min, max);
            }
            var topLimit = 1f - (connected ? TopMargin : Mathf.Max(TopMargin, ScreenTopInset + TopMarginScreen));
            var s = boxStandingScale;
            var f = new Vector3(sides.Average(p => p.x), standGround, centerZ);
            for (var n = 0; n < 60; n++)
            {
                f.z = BoxCenterZ(s, centerZ, nearestZ);
                var project = Projector(s, f);
                var (uMin, uMax) = Across(project, sides);
                s = Mathf.Max(minScale, s * Mathf.Pow(Mathf.Max(uMax - uMin, tops.Max(p => project(p).v) / topLimit), 0.6f));
                f.x += ((uMin + uMax) / 2f - 0.5f) * boxSize.x * s * 0.8f * Mathf.Max(Widen, 1f);
            }
            // 体と小道具の全部が画面の幅に入る姿勢は、足も切れないよう、左右に余白（SideMargin まで）を取れる位置へ横に動かす。入らない姿勢（横になる、
            // 机に向かう）は、顔と手を中ほどに置いたままにする。
            for (var n = 0; n < 8; n++)
            {
                var (uMin, uMax) = Across(Projector(s, f), Corners(body));
                var margin = Mathf.Min(SideMargin, (1f - (uMax - uMin)) / 2f);
                if (margin < 0f) break;
                f.x += (Mathf.Min(uMin - margin, 0f) + Mathf.Max(uMax - (1f - margin), 0f)) * boxSize.x * s * 0.8f * Mathf.Max(Widen, 1f);
            }
            // 前かがみで腰が顔と手の横へ出る動作（窓拭き）は、上の 2 つの方法では上着の端が切れるので、体と服の左右の端を中央に置く。倍率には使わない。
            // Body はビルドのときに全部の服を重ねて測った値で、実際に着る服より広く、倍率に使うとアバターが小さく映る。
            for (var n = 0; n < 8 && posture.Body.Length > 0; n++)
            {
                var project = Projector(s, f);
                var ((bodyMin, bodyMax), (uMin, uMax)) = (Across(project, posture.Body), Across(project, sides));
                f.x += Mathf.Clamp((bodyMin + bodyMax) / 2f - 0.5f, uMax - 1f, Mathf.Max(uMin, uMax - 1f)) * boxSize.x * s * 0.8f * Mathf.Max(Widen, 1f);
            }
            if (float.IsFinite(s) && s > 0f && float.IsFinite(f.x) && float.IsFinite(f.z)) return (s, f);
            return (boxStandingScale, new Vector3(0f, standGround, centerZ));
        }

        // 床を箱の底（部屋の床）に置いたまま、箱を 1 / share 倍に大きくする。
        (float scale, Vector3 feet) PullBack((float scale, Vector3 feet) auto, float share, float centerZ, float nearestZ)
        {
            var s = auto.scale / share;
            return (s, new Vector3(auto.feet.x, standGround, BoxCenterZ(s, centerZ, nearestZ)));
        }

        // 自動の構図に、ズームと移動を当てる（Item 89）。zoom が 1 より大きいときは、顔の中心（頭の骨の実際の位置から求める）へ向けて寄り、
        // 顔の全体が、パネルの上下左右に切れずに収まるようにする。箱の床を上げる高さと、箱の横の位置を、顔の位置から決める。
        // 立つ、座る、寝るなど、姿勢で顔のパネル上の高さが違い、自動の構図の高さのまま大きくすると、顔が上か下で切れた。
        // 1 より小さいときは、床を箱の底（部屋の床）に置いたまま、箱を大きくする（オーナーの「床だけは常にelfの底面と一致させろ」）。
        // 手前の面の調整は Solve と同じ。
        const float ZoomFaceTarget = 0.6f;
        const float ZoomEdge = 0.05f;
        (float scale, Vector3 feet) ApplyView((float scale, Vector3 feet) auto, float centerZ, float nearestZ)
        {
            if (zoom == 1f && panX == 0f && panY == 0f) return auto;
            var s = auto.scale / zoom;
            var f = auto.feet;
            if (zoom >= 1f)
            {
                f.z = centerZ;
                var front0 = f.z - boxSize.z * s / 2f;
                if (nearestZ < front0) f.z -= front0 - nearestZ;
                if (zoom > 1f) FitFace(auto, ref f, s);
                // 箱の床を、部屋の床より下げない（下げると床の下が映る。設計書 3.4.1。オーナーの「床だけは常にelfの底面と一致させろ」）。
                f.y = Mathf.Max(f.y, standGround);
            }
            else (s, f) = PullBack(auto, zoom, centerZ, nearestZ);
            f.x += panX;
            f.y += panY;
            return (s, f);
        }

        // 顔が、パネルの上下左右に切れずに収まるよう、箱の位置 f の x と y を、顔を実際に投影した位置から決める（Solve と同じ、見る人からパネルへの投影）。
        // 自動の構図での顔の中心を、ズームが大きいほど、パネルの横の中ほどと、縦の中ほどより少し上（ZoomFaceTarget）へ寄せ、顔の全体が
        // ZoomEdge の余白の内側に入るよう、縦と横の位置を動かす。顔の位置は、頭の骨が実際にある位置から求めるので、姿勢ごとの値は持たない。
        void FitFace((float scale, Vector3 feet) auto, ref Vector3 f, float s)
        {
            var face = FacePosition();
            var (u0, v0, _, _) = FaceInPanel(face, auto.scale, auto.feet);
            var k = 1f - 1f / zoom;
            var targetU = Mathf.Lerp(u0, 0.5f, k);
            var targetV = Mathf.Lerp(v0, ZoomFaceTarget, k);
            for (var n = 0; n < 8; n++)
            {
                var (u, v, halfU, halfV) = FaceInPanel(face, s, f);
                var goalU = Mathf.Clamp(targetU, ZoomEdge + halfU, 1f - ZoomEdge - halfU);
                var goalV = Mathf.Clamp(targetV, ZoomEdge + halfV, 1f - ZoomEdge - halfV);
                f.x += (u - goalU) * boxSize.x * s * 0.8f;
                f.y += (v - goalV) * boxSize.y * s * 0.8f;
            }
        }

        // 顔（中心 face、半分の幅 FaceHalfWidth、半分の高さ FaceHalfHeight。frame の座標）を、箱の位置 f、倍率 s で、見る人からパネルへ投影した、中心の (u, v) と、半分の幅と高さ。
        (float u, float v, float halfU, float halfV) FaceInPanel(Vector3 face, float s, Vector3 f)
        {
            var w = watcher.localPosition * unit;
            var origin = f - boxFloor * s;
            var eye = origin + w * s;
            var pa = origin + boxMin * unit * s;
            var pb = origin + new Vector3(boxMax.x, boxMin.y, boxMin.z) * unit * s;
            var pc = origin + new Vector3(boxMin.x, boxMax.y, boxMax.z) * unit * s;
            var (vr, vu) = (pb - pa, pc - pa);
            var normal = Vector3.Cross(vr, vu);
            var (uMin, uMax, vMin, vMax) = (float.PositiveInfinity, float.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity);
            for (var i = 0; i < 4; i++)
            {
                // 顔は、幅より高さが大きい（髪を含む）。奥行きの方向は、見る人から見て重ならないので数えない。
                var p = face + (i / 2 == 0 ? Vector3.right * FaceHalfWidth : Vector3.up * FaceHalfHeight) * (i % 2 == 0 ? 1f : -1f);
                var d = p - eye;
                var q = eye + d * (Vector3.Dot(pa - eye, normal) / Vector3.Dot(d, normal));
                var pu = Vector3.Dot(q - pa, vr) / vr.sqrMagnitude;
                var pv = Vector3.Dot(q - pa, vu) / vu.sqrMagnitude;
                (uMin, uMax, vMin, vMax) = (Mathf.Min(uMin, pu), Mathf.Max(uMax, pu), Mathf.Min(vMin, pv), Mathf.Max(vMax, pv));
            }
            return ((uMin + uMax) / 2f, (vMin + vMax) / 2f, (uMax - uMin) / 2f, (vMax - vMin) / 2f);
        }

        // 顔の中心（frame の座標）。頭の骨の位置から、頭の骨の上向きに少し上げる。寝ていても、頭の骨が実際にある向きで求まる。
        Vector3 FacePosition()
        {
            if (headBone == null) return new Vector3(0f, standGround, 0f);
            return Quaternion.Inverse(frame) * (headBone.position + headBone.up * (FaceCenterOffset * (standMax.y - standMin.y)));
        }

        // 顔の大きさ（髪を含む。m）と、頭の骨から顔の中心までの距離を、立つ範囲の高さに対する比で決める（姿勢ごとの値は持たない）。
        const float FaceHalfWidthRatio = 0.06f;
        const float FaceHalfHeightRatio = 0.08f;
        const float FaceCenterOffset = 0.045f;
        // 顔の中心から髪の先までの高さ。
        float HeadTop => FaceHalfHeight + HairTopRatio * (standMax.y - standMin.y);
        float FaceHalfWidth => FaceHalfWidthRatio * (standMax.y - standMin.y);
        float FaceHalfHeight => FaceHalfHeightRatio * (standMax.y - standMin.y);

        // Head の骨のいまの高さ（frame の座標）。
        float HeadHeight() => headBone != null ? (Quaternion.Inverse(frame) * headBone.position).y : standGround;

        float TargetScale() => Targeted().scale;

        Vector3 TargetFeet() => Targeted().feet;

        // 部屋を世界に固定する（Item 74 の設計の 5 節）。全部のアクティビティの範囲と、Loop の間の家具と小道具の範囲の外側に、
        // Headroom と同じ余白（身長の 10%）で壁を置く。窓（箱）の全部の位置と倍率について、見る人の既定の位置から見える範囲の外に、
        // 奥の壁の上端、床の手前の端、奥の壁と床の左右の端を置く。左右の壁は置かない（RoomFaces）。そのうえで、奥の壁と床を、
        // 上と左右へ、最も大きい窓の SpaceAroundWindows 倍まで広げる。窓が想定より引いても、壁と床の端が見えないようにするため
        // である（オーナーの「上と左右に十分な空間が広がってるようにすれば底面さえ固定すればどれだけカメラを引いても破綻しないはずだ」）。
        const float SpaceAroundWindows = 10f;
        void FixRoom(Vector3 propMin, Vector3 propMax, bool log)
        {
            var (min, max) = (standMin, standMax);
            for (var i = 0; i < activityIds.Length; i++) (min, max) = (Vector3.Min(min, fullMin[i]), Vector3.Max(max, fullMax[i]));
            if (propMin.x <= propMax.x) (min, max) = (Vector3.Min(min, propMin), Vector3.Max(max, propMax));
            var margin = Headroom * (standMax.y - standMin.y);
            var back = max.z + margin;
            var front = min.z - margin;
            var top = max.y + margin;
            var (left, right) = (min.x - margin, max.x + margin);
            var w = watcher.localPosition * unit;
            var candidates = new List<(float scale, Vector3 feet)> { (standingScale, standingFeet) };
            var largestWindow = 0f;
            for (var i = 0; i < activityIds.Length; i++) candidates.Add((loopScales[i], loopFeet[i]));
            // 利用者が操作した視点（Item 89）の窓も、壁と床の端が見えないよう、候補に足す。ズームアウトの最小（MinZoom）は、窓が 1 / MinZoom 倍になり、
            // 上下の回転は、8d2a8e2 の最大（RoomFitPitch）で、窓が頭の高さを中心に傾く。両方を重ねた窓も含める。
            var headY = standGround + 0.9f * (standMax.y - standGround);
            var tiltRotation = Quaternion.AngleAxis(RoomFitPitch, Vector3.right);
            foreach (var (candidateScale, candidateFeet) in candidates.ToArray())
            {
                foreach (var wide in new[] { 1f, 1f / MinZoom })
                {
                  // 移動の左右の端と上の端の窓は、候補に足さない。足すと、アバターが動く範囲（litMin、litMax）が変わり、スポットの向きが変わって、
                  // 操作していない自動の構図の光が変わった。板の広がり（reach）が、移動の端（高々、立つ範囲の高さ）より十分大きいので、足さなくても覆える。
                  foreach (var pan in new[] { Vector3.zero })
                  {
                    foreach (var tilted in new[] { false, true })
                    {
                        var (s, f) = (candidateScale * wide, candidateFeet + pan);
                        var pivot = new Vector3(f.x, headY, f.z);
                        Vector3 Turn(Vector3 p) => tilted ? pivot + tiltRotation * (p - pivot) : p;
                        var origin = f - boxFloor * s;
                        largestWindow = Mathf.Max(largestWindow, Mathf.Max(boxSize.x, boxSize.y) * s);
                        front = Mathf.Min(front, Mathf.Min(Turn(origin + new Vector3(0f, boxMin.y, boxMin.z) * unit * s).z, min.z) - margin);
                        // 箱を床より下げた窓では、パネルの下の辺を通る視線が、箱の手前の面より手前で床に当たる。床を見る人の足元まで延ばす。
                        var eye = Turn(origin + w * s);
                        front = Mathf.Min(front, eye.z);
                        var edge = Turn(origin + new Vector3(0f, boxMax.y, boxMax.z) * unit * s);
                        var t = (back - eye.z) / (edge.z - eye.z);
                        top = Mathf.Max(top, eye.y + t * (edge.y - eye.y) + margin);
                        // パネルの左右の辺を通る視線が奥の壁に当たる点より外に、奥の壁と床の左右の端を置く。辺の上の点は、見る人に近い手前の下の角ほど
                        // 奥の壁で外へ広がるので、手前の下と奥の上の両方の角で求める。
                        foreach (var corner in new[] { new Vector2(boxMin.y, boxMin.z), new Vector2(boxMax.y, boxMax.z) })
                        {
                            var leftPoint = Turn(origin + new Vector3(boxMin.x, corner.x, corner.y) * unit * s);
                            var rightPoint = Turn(origin + new Vector3(boxMax.x, corner.x, corner.y) * unit * s);
                            var kLeft = (back - eye.z) / (leftPoint.z - eye.z);
                            var kRight = (back - eye.z) / (rightPoint.z - eye.z);
                            left = Mathf.Min(left, eye.x + kLeft * (leftPoint.x - eye.x) - margin);
                            right = Mathf.Max(right, eye.x + kRight * (rightPoint.x - eye.x) + margin);
                        }
                    }
                  }
                }
            }
            (litMin, litMax) = (new Vector3(left, standGround, front), new Vector3(right, top, back));
            var reach = SpaceAroundWindows * largestWindow;
            (roomMin, roomMax) = (new Vector3(left - reach, standGround, front), new Vector3(right + reach, top + reach, back));
            room.gameObject.SetActive(connected);
            screenRoom.gameObject.SetActive(!connected);
            var fixedRoom = Room.transform;
            fixedRoom.SetParent(null, true);
            fixedRoom.SetPositionAndRotation(Vector3.zero, frame);
            fixedRoom.localScale = Vector3.one;
            var tilesPerMeter = Room.WallpaperTilesAcross / (boxSize.x * wallpaperScale);
            ShowInfo();
            Room.Fit(watcher, roomMin, roomMax, litMin, litMax, tilesPerMeter);
            if (log) Debug.Log($"[SRD] 部屋を置いた（frame の座標、m）: {roomMin:F3}〜{roomMax:F3}（広げる前 {litMin:F3}〜{litMax:F3}）、余白 {margin:F3}、壁紙 1 枚 {1f / tilesPerMeter:F3} m");
        }

        void ShowInfo()
        {
            if (info != null) info.gameObject.SetActive(connected);
            else if (connected && infoRequest == null)
            {
                infoRequest = ElfInfo.LoadAsync();
                infoRequest.completed += _ =>
                {
                    var prefab = (GameObject)infoRequest.asset;
                    infoRequest = null;
                    if (prefab == null)
                    {
                        Debug.LogError("[SRD] 時計と字幕を読み込めなかった。次に接続したときに、もう一度読み込む");
                        return;
                    }
                    info = ElfInfo.Create(prefab, screen, routine, work);
                    FrontViews.Info = info;
                    ShowInfo();
                    // SrdFrontViews は、接続したときにシーンの Renderer を集める。そのあとに増えた時計を、集め直して含める。
                    if (connected) FrontViews.Arrange(srdCameras.LeftEyeCamera, srdCameras.RightEyeCamera);
                };
            }
        }

        Vector3 roomMin, roomMax;
        // アバターが動く範囲と、どの窓からも見える範囲を覆う部屋（上と左右へ広げる前）。スポットと影の距離は、これで決める。
        Vector3 litMin, litMax;

        // アクティビティが替わったフレームで、その家具の木に、いまの部屋の床と同じ環境光を当てる。家具の木はアバターの子で、部屋の
        // 子ではないので、部屋の光が届かない。
        void LightProp()
        {
            var current = activity.Ready ? activity.Current : null;
            if (current == litActivity) return;
            litActivity = current;
            if (current != null)
                foreach (var root in current.props)
                {
                    var prop = avatar.Find(root);
                    if (prop != null) Room.LightFurniture(prop);
                }
            if (furniture != null) Room.LightFurniture(furniture);
        }

        // 立っていた位置（世界の座標）。座っている間は ParentConstraint の At Rest の値で、Unity の文書のとおり local space
        // の値なので、ルートの親があれば親の座標から換算する（Item 64 の設計のレビューの失うもの 15）。
        (Vector3 position, Quaternion rotation) StandingPose()
        {
            if (seat == null) avatar.TryGetComponent(out seat);
            if (seat == null || !seat.constraintActive) return placement != null ? placement.StandingPose() : (avatar.position, avatar.rotation);
            var position = seat.translationAtRest;
            var rotation = Quaternion.Euler(seat.rotationAtRest);
            var parent = avatar.parent;
            return parent == null ? (position, rotation) : (parent.TransformPoint(position), parent.rotation * rotation);
        }

        // いまの倍率で、いまの中ほどを箱の床の面の中ほどに重ねる。端末の画面では、カメラを見る人の位置に合わせる。
        void Place()
        {
            if (connected)
            {
                manager.SRDViewSpaceScale = scale;
                // マネージャーは SRDViewSpaceScale を次の Update で自分の大きさに当てる。部屋の光と影は世界の座標で決めるので、
                // ここで先に同じ値を当てる。
                manager.transform.localScale = Vector3.one * scale;
            }
            else target.localScale = Vector3.one * scale;
            target.position = frame * feet - frame * (boxFloor * scale);
            target.rotation = YawRotation();
            if (orbitYaw != 0f || orbitPitch != 0f)
            {
                // カメラ（箱と見る人）を、頭の高さの点を中心に、左右 orbitYaw、上下 orbitPitch だけ回す。Cinemachine 3.1 の CinemachineOrbitalFollow
                // （対象の周りの球面を動く FreeLook）と、three.js の OrbitControls（場面は動かさず、カメラが対象の周りを動く）と同じ動き。部屋は動かさない。
                // Cinemachine を使わない理由: このアプリのカメラは ELF-MN1 の箱（PortraitSRDManager の位置、向き、大きさ）で、端末の画面のカメラも、
                // その箱から中心のずれた視錐台で描く（PlaceScreenCamera）。Cinemachine は Camera の Transform を動かす（CinemachineBrain）ので、箱を直接は
                // 動かせない。また、manifest.json に無い。
                var pivot = frame * OrbitPivot();
                var orbit = Quaternion.AngleAxis(orbitYaw, Vector3.up) * Quaternion.AngleAxis(orbitPitch, frame * Vector3.right);
                target.SetPositionAndRotation(pivot + orbit * (target.position - pivot), orbit * target.rotation);
                // 見上げてカメラが床より下へ行くときは、角度を止めずに、カメラを頭へ向かって床の上まで寄せる（Cinemachine Decollider の Terrain Resolution、
                // Unreal Engine の USpringArmComponent の bDoCollisionTest でアームを縮めるのと同じ）。毎フレーム元の距離から求めるので、角度を戻すと距離も戻る。
                var eye = watcher.position;
                var floorY = (frame * new Vector3(0f, standGround, 0f)).y + CameraFloorMargin;
                if (eye.y < floorY && pivot.y > floorY)
                    target.position += (floorY - eye.y) / (pivot.y - eye.y) * (pivot - eye);
            }
            // カメラが奥の壁の裏へ動いたら、壁を隠す（The Sims 4 の Walls Cutaway と同じ。カメラと人物の間の壁だけを隠す）。
            Room?.UpdateCutaway(watcher.position);
            // カメラを回している間、カメラとアバターの間に入った家具を薄くする（RoomFaces.UpdateOcclusion）。自動の構図（回していない間）は、元のままにする。
            if (Room != null && headBone != null)
            {
                occlusionPoints[0] = headBone.position;
                occlusionPoints[1] = Vector3.Lerp(headBone.position, avatar.position, 0.4f);
                Room.UpdateOcclusion(watcher.position, occlusionPoints, orbitYaw != 0f || orbitPitch != 0f);
            }
            // 接続している間も、端末の画面のカメラは ELF-MN1 の構図で置く（描かない。CompanionScreen が、タップを当てるのに使う）。
            PlaceScreenCamera();
            // ELF-MN1 の部屋と家具だけを、箱の手前の面で切る（SceneBuilder.ClipAtFront）。ちょうど面で切ると、パネルの下の辺の 1 列で床が欠けて、空が映る。
            var front = new Plane(target.forward, presence.TransformPoint(boxMin - RoomFrontMargin * Vector3.forward));
            Shader.SetGlobalVector(RoomFront, connected ? new Vector4(front.normal.x, front.normal.y, front.normal.z, front.distance) : Vector4.zero);
            if (connected)
            {
                PlaceEyeNear();
                FrontViews.Place(front, clipping);
                if (info == null) return;
                info.Place(watcher.position, presence.TransformPoint(boxMin), presence.TransformPoint(new Vector3(boxMax.x, boxMin.y, boxMin.z)),
                    presence.TransformPoint(new Vector3(boxMin.x, boxMax.y, boxMax.z)), front, clipping,
                    new Plane(frame * Vector3.back, frame * roomMax), new Plane(frame * Vector3.up, frame * roomMin));
                info.FaceClock((srdCameras.LeftEyeCamera.transform.position + srdCameras.RightEyeCamera.transform.position) / 2f);
            }
        }

        // 端末の画面のカメラを、見る人の既定の位置から、パネル（箱の手前の下の辺から奥の上の辺までの面）を通る中心のずれた視錐台に
        // する。接続していない間は端末の画面の部屋、接続している間（Item 89）は ELF-MN1 の Presence と見る人と箱で置くので、
        // ELF-MN1 と同じ構図で描く。（Robert Kooima の Generalized Perspective Projection。Unity の Camera.projectionMatrix の文書の PerspectiveOffCenter と
        // 同じ行列を Matrix4x4.Frustum で作る）。
        void PlaceScreenCamera()
        {
            var pa = presence.TransformPoint(new Vector3(boxMin.x, boxMin.y, boxMin.z));
            var pb = presence.TransformPoint(new Vector3(boxMax.x, boxMin.y, boxMin.z));
            var pc = presence.TransformPoint(new Vector3(boxMin.x, boxMax.y, boxMax.z));
            var vr = (pb - pa).normalized;
            var vu = (pc - pa).normalized;
            var vn = Vector3.Cross(vu, vr).normalized;
            var eye = watcher.position;
            if (Vector3.Dot(vn, eye - pa) < 0f) vn = -vn;
            var (va, vb, vc) = (pa - eye, pb - eye, pc - eye);
            var distance = -Vector3.Dot(va, vn);
            var world = scale * unit;
            var near = ScreenNear * world;
            near = NearInsideRoom(near, eye, -vn);
            var far = ScreenFar * world;
            var k = near / distance;
            screenCamera.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(-vn, vu));
            var camRight = screenCamera.transform.right;
            var camUp = screenCamera.transform.up;
            var l = Mathf.Min(Vector3.Dot(camRight, va), Vector3.Dot(camRight, vb)) * k;
            var r = Mathf.Max(Vector3.Dot(camRight, va), Vector3.Dot(camRight, vb)) * k;
            var b = Vector3.Dot(camUp, va) * k;
            var t = Vector3.Dot(camUp, vc) * k;
            // アバターを描く領域の縦横比（ScreenViewAspect）が、パネルと違うときは、パネルの構図の中心を変えずに、視野を広げる（領域が横に広ければ
            // 左右、縦に長ければ上下）。ELF-MN1 のパネルと同じ構図を、左右に灰色の余白を作らず、領域いっぱいに描く（Item 89）。
            if (ScreenViewAspect > 0f)
            {
                var widen = ScreenViewAspect / ScreenPanelAspect;
                if (widen >= 1f)
                {
                    var (cx, hw) = ((l + r) / 2f, (r - l) / 2f * widen);
                    (l, r) = (cx - hw, cx + hw);
                }
                else
                {
                    var (cy, hh) = ((b + t) / 2f, (t - b) / 2f / widen);
                    (b, t) = (cy - hh, cy + hh);
                }
            }
            screenCamera.nearClipPlane = near;
            screenCamera.farClipPlane = far;
            screenCamera.projectionMatrix = Matrix4x4.Frustum(l, r, b, t, near, far);
        }

        // 寝室の手前の壁より手前は描かない（RoomFaces.FrontClipPoint）。near の面を、カメラの向きに垂直なまま、その壁の点まで進める。
        // 回している間は使わない（回すと、手前の壁の位置がカメラの横や後ろになり、アバターを切る）。
        float NearInsideRoom(float near, Vector3 eye, Vector3 forward) => Room != null && Room.HasFrontClip && orbitYaw == 0f && orbitPitch == 0f
            ? Mathf.Max(near, Vector3.Dot(Room.transform.TransformPoint(Room.FrontClipPoint) - eye, forward)) : near;

        SRDCameras srdCameras;

        // ELF-MN1 の左右の目のカメラの near。プラグインの既定値の 0.01 のままだと、Spatial Clipping がオフの間、デプスの精度が足りず、
        // 壁に掛けた絵が壁に埋もれて欠けた。目から箱の手前の面までの半分に進める。
        const float EyeNearShare = 0.5f;
        void PlaceEyeNear()
        {
            var near = srdCameras.WatcherCamera.nearClipPlane;
            var front = presence.TransformPoint(boxMin);
            foreach (var eye in new[] { srdCameras.LeftEyeCamera, srdCameras.RightEyeCamera })
                eye.nearClipPlane = manager.IsSpatialClippingActive ? near : Mathf.Max(near, EyeNearShare * Vector3.Dot(front - eye.transform.position, eye.transform.forward));
        }

        // 実寸の m。パネルの 1 画素より大きい値にする。3 mm では、世界の寸法で約 4 cm になり、面のすぐ手前にある家具の板が映った。
        const float RoomFrontMargin = 0.0003f;
        static readonly int RoomFront = Shader.PropertyToID("_SrdRoomFront");

        // 画面を暗くして内装を替える間（RoomChange）に、次のアクティビティの構図へ、動かさずに替える。
        public void SnapView() => snapView = arranged;

        // 左右に deltaDegrees 回す（指を右へ動かしたら、アバターの正面が右へ回る向き）。360 度、制限なし。
        public void Orbit(float deltaDegrees)
        {
            if (!arranged) return;
            var before = ViewModified;
            orbitYaw = Mathf.Repeat(orbitYaw + deltaDegrees, 360f);
            snapView = true;
            NotifyViewModified(before);
        }

        // 上下の回転。見下ろす向きが正で、MinPitch〜MaxPitch 度。見上げてカメラが床より下へ行くときは、Place が床の上へ寄せる。
        public void Tilt(float deltaDegrees)
        {
            if (!arranged) return;
            var before = ViewModified;
            orbitPitch = Mathf.Clamp(orbitPitch + deltaDegrees, MinPitch, MaxPitch);
            snapView = true;
            NotifyViewModified(before);
        }

        // 描くのに使う左右の目の位置（世界の座標）。端末の画面では、どちらも見る人の位置。
        public (Vector3 left, Vector3 right) Eyes => connected
            ? (srdCameras.LeftEyeCamera.transform.position, srdCameras.RightEyeCamera.transform.position) : (watcher.position, watcher.position);
        // 操作で回した視点の向き。見る人の頭の動きと、踊る顔を追う動きでは変わらない。
        public Vector3 OrbitDirection => Quaternion.AngleAxis(orbitYaw, Vector3.up) * Quaternion.AngleAxis(orbitPitch, Vector3.right) * Vector3.forward;
        // 操作で決めたズームと移動。
        public Vector3 OrbitFraming => new Vector3(zoom, panX, panY);

        // 構図の中心（箱の底）から左右の目までの、世界の向きのベクトル。上下に傾ける操作（orbitPitch）と移動の操作（panX）を戻し、ELF-MN1 の実寸の m で
        // 返す。左右に回した角度と、見る人の頭の位置だけで決まり、ズーム、傾き、構図の大きさ、踊る顔を追う動きでは変わらない。
        public (Vector3 left, Vector3 right) LevelEyes
        {
            get
            {
                // Place は orbitYaw * orbitPitch の順に回すので、傾きの軸は、左右に回したあとの presence.right になる。
                var level = Quaternion.AngleAxis(-orbitPitch, presence.right);
                var center = target.position - presence.right * panX;
                var (left, right) = Eyes;
                return (level * (left - center) / scale, level * (right - center) / scale);
            }
        }

        public float Zoom
        {
            get => zoom;
            set
            {
                if (!arranged) return;
                var before = ViewModified;
                zoom = Mathf.Clamp(value, MinZoom, MaxZoom);
                snapView = true;
                NotifyViewModified(before);
            }
        }

        // 2 本指のドラッグ。dx、dy は指の位置の平均の動き（dy は下向きが正。領域の高さ viewHeight と同じ単位）。指を右へ動かすと、
        // アバターが右へ動いて見える。下へは動かさない（箱の底が部屋の床より下になり、床の下が見えるため）。
        public void Pan(float dx, float dy, float viewHeight)
        {
            if (!arranged || viewHeight <= 0f) return;
            var before = ViewModified;
            var panelHeight = new Vector2(boxSize.y, boxSize.z).magnitude * scale;
            panX = Mathf.Clamp(panX - dx / viewHeight * panelHeight, -boxSize.x * scale / 2f, boxSize.x * scale / 2f);
            panY = Mathf.Clamp(panY + dy / viewHeight * panelHeight, 0f, standMax.y - standGround);
            snapView = true;
            NotifyViewModified(before);
        }

        // 回転、ズーム、移動を、自動の構図に戻す。倍率と中ほどは、SmoothDamp で戻す（向きが替わるときは、frame の座標が替わるので、すぐに替える）。
        public void ResetView()
        {
            var before = ViewModified;
            Debug.Log($"[SRD] 視点を戻した: 戻す前は 左右 {orbitYaw:F0} 度、上下 {orbitPitch:F0} 度、ズーム {zoom:F2}、移動 ({panX:F2}, {panY:F2}) m");
            (orbitYaw, orbitPitch, zoom, panX, panY) = (0f, 0f, 1f, 0f, 0f);
            snapView = true;
            NotifyViewModified(before);
        }

        // 回す前の見る人の位置。回した視点の見る人の位置 eye から、Place の回転の逆を当てた点。AvatarLookAt が、アバターの見る先にする
        // （アバターは、カメラを回しても、自動の構図の見る人の方を見る）。
        public Vector3 NeutralViewpoint(Vector3 eye)
        {
            if (!arranged || orbitYaw == 0f && orbitPitch == 0f) return eye;
            var pivot = frame * OrbitPivot();
            var orbit = Quaternion.AngleAxis(orbitYaw, Vector3.up) * Quaternion.AngleAxis(orbitPitch, frame * Vector3.right);
            return pivot + Quaternion.Inverse(orbit) * (eye - pivot);
        }

        // 指を離したときに、操作の間の Reframe の最大の時間とフレーム数を、1 行のログに出す。
        public void EndViewGesture()
        {
            if (gestureFrames == 0) return;
            Debug.Log($"[SRD] 視点を操作した: 左右 {orbitYaw:F0} 度、上下 {orbitPitch:F0} 度、ズーム {zoom:F2}、移動 ({panX:F2}, {panY:F2}) m、Reframe 最大 {reframeMaxMs:F2} ms、{gestureFrames} フレーム");
            (reframeMaxMs, gestureFrames) = (0f, 0);
        }

        void NotifyViewModified(bool before)
        {
            if (before == ViewModified) return;
            ViewModifiedChanged?.Invoke();
        }

        // アバターを描く領域の縦横比（幅 / 高さ）。0 のときは、パネルと同じ。CompanionScreen が、RenderTexture の大きさから知らせる。
        float screenViewAspect;
        public float ScreenViewAspect
        {
            get => screenViewAspect;
            set
            {
                if (screenViewAspect == 0f && value != 0f) snapView = true;
                if (screenViewAspect != value) framings = null;
                screenViewAspect = value;
            }
        }

        // パネルの縦横比（幅 / 高さ）。CompanionScreen が、カメラの描く RenderTexture をこの比で作る。
        public float ScreenPanelAspect
        {
            get
            {
                // 接続している間は、ELF-MN1 の箱（DisplayEdges の寸法）。端末の画面の RenderTexture も、ELF-MN1 のパネルと同じ比になる。
                var (min, max) = arranged && connected ? (boxMin, boxMax) : (screenBoxMin, screenBoxMax);
                var height = new Vector2(max.y - min.y, max.z - min.z).magnitude;
                return height > 0f ? (max.x - min.x) / height : 0.5f;
            }
        }

        // View Space の箱（Presence の中の座標）。DisplayEdges の 4 隅は Presence の子で、手前の下の辺と奥の上の辺なので、
        // それを囲む箱が Gizmo の箱になる。4 隅は OnSRDManagerReadyEvent の前に、機器の寸法で置かれる。
        (Vector3 min, Vector3 max) ViewSpaceBox()
        {
            var edges = manager.DisplayEdges;
            return MinMax(new[] { edges.LeftUp, edges.LeftBottom, edges.RightUp, edges.RightBottom }.Select(t => t.localPosition));
        }

        // 影は、品質の設定（iOS は Medium）の既定のままだと硬く、影の地図が Shadow Distance（20m）に広がって、
        // 部屋の大きさでは縁がギザギザになる（R1）。柔らかい影を許し、解像度を High に上げ（Very High と見比べて縁の差が無く、影の地図が 1/4 で済む）、Shadow Distance を、見る人の
        // 既定の位置から箱のいちばん遠い角までの 2 倍（見る人が離れても部屋が影の範囲から出ないため）に縮める。
        public static void FitShadows(Transform presence, Transform watcher, Vector3 boxMin, Vector3 boxMax, ShadowResolution resolution)
        {
            var farthest = Corners(new Bounds((boxMin + boxMax) / 2f, boxMax - boxMin))
                .Max(corner => Vector3.Distance(watcher.position, presence.TransformPoint(corner)));
            QualitySettings.shadows = ShadowQuality.All;
            QualitySettings.shadowResolution = resolution;
            QualitySettings.shadowCascades = 1;
            QualitySettings.shadowDistance = 2f * farthest;
            Debug.Log($"[SRD] 部屋の影: Shadow Distance {QualitySettings.shadowDistance:F1} m、解像度 {QualitySettings.shadowResolution}");
        }

        // extent（toWorld の座標の範囲）を、frame の向きの箱 box（大きさ）に収める倍率と、足元（範囲の下の面の中ほど。frame の
        // 座標）と、範囲の大きさ。立っている範囲と同じく、上には Headroom の余白を取る。端末の画面で寝ている間の部屋
        // （AvatarSleep）も、同じ計算で ELF-MN1 と同じ構図にする。
        public static (float scale, Vector3 feet, Vector3 size) FitInBox(Quaternion frame, Bounds extent, Matrix4x4 toWorld, Vector3 box, float groundY)
        {
            var (min, max) = InFrame(frame, Corners(extent).Select(toWorld.MultiplyPoint3x4));
            var size = max - min;
            var scale = Mathf.Max(size.x / box.x, size.y * (1f + Headroom) / box.y);
            // 床の高さ（groundY。toWorld の座標の y）は、範囲の下端ではない。寝る範囲は表示していない服も含めて数えるので、下端は
            // 体より 0.2 m 低く、下端に床を合わせると、アバターが床から浮き、影が体から離れた手前に落ちた（Item 69）。
            // 寝ている間は、寝るクリップを通した足の最低点を渡す。ルートの高さ（0）では、靴の頂点の一部が床より下に入り、
            // 床の面と重なった（Item 69、靴の点滅）。座っている間は、家具の根の高さ（0）を渡す。
            var ground = (Quaternion.Inverse(frame) * toWorld.MultiplyPoint3x4(new Vector3(0f, groundY, 0f))).y;
            return (scale, new Vector3((min.x + max.x) / 2f, ground, (min.z + max.z) / 2f), size);
        }

        static (Vector3 min, Vector3 max) InFrame(Quaternion rotation, IEnumerable<Vector3> worldPoints)
        {
            var toFrame = Quaternion.Inverse(rotation);
            return MinMax(worldPoints.Select(p => toFrame * p));
        }

        static (Vector3 min, Vector3 max) MinMax(IEnumerable<Vector3> points)
        {
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            foreach (var p in points)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            return (min, max);
        }

        static IEnumerable<Vector3> Corners(Bounds b)
        {
            for (var i = 0; i < 8; i++)
            {
                yield return new Vector3(
                    (i & 1) == 0 ? b.min.x : b.max.x,
                    (i & 2) == 0 ? b.min.y : b.max.y,
                    (i & 4) == 0 ? b.min.z : b.max.z);
            }
        }

        // 範囲を数える前に、アバターのメッシュを軽くする。数えるのは頂点の位置だけなのに、SkinnedMeshRenderer.BakeMesh は、法線と接線も
        // 毎フレーム計算し、設定で省けない。形とボーンが同じ色違いの服は、頂点が同じ位置に来るので、1 着だけ残す。
        // 描画には使えなくなるので、数えたあとに破棄するアバターだけに使う。
        public static void PrepareForMeasure(GameObject avatarObject)
        {
            var kept = new List<SkinnedMeshRenderer>();
            foreach (var renderer in avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>().Where(r => r.enabled && r.sharedMesh != null))
            {
                var mesh = renderer.sharedMesh;
                (mesh.normals, mesh.tangents) = (null, null);
                // BlendShape があると、重みしだいで形が変わるので、残す。
                if (mesh.blendShapeCount == 0 && kept.Any(k => SameShape(k, renderer))) renderer.enabled = false;
                else kept.Add(renderer);
            }
        }

        static bool SameShape(SkinnedMeshRenderer a, SkinnedMeshRenderer b) =>
            a.sharedMesh.blendShapeCount == 0 && a.sharedMesh.vertexCount == b.sharedMesh.vertexCount && a.transform.localToWorldMatrix == b.transform.localToWorldMatrix
            && a.bones.SequenceEqual(b.bones) && a.sharedMesh.vertices.SequenceEqual(b.sharedMesh.vertices)
            && a.sharedMesh.boneWeights.SequenceEqual(b.sharedMesh.boneWeights) && a.sharedMesh.bindposes.SequenceEqual(b.sharedMesh.bindposes);

        // Animator の全部のクリップを、クリップ自身のフレームごとに AnimationClip.SampleAnimation で姿勢にし、
        // SkinnedMeshRenderer.BakeMesh の頂点で、アバターのルートの座標の範囲を取る。数えている間は Animator を止める。
        // Renderer.bounds は、SkinnedMeshRenderer では読み込んだときの値のままなので使わない（Unity の
        // Renderer.localBounds の文書）。ローカルの試験で、SampleAnimation は Humanoid の待機のクリップでも姿勢を動かし、
        // 手の動く幅が、Animator で 1 周動かしたときと同じだった。
        // skip のクリップ（椅子に座って再生する身振り。AvatarProfile.Motion.seated）は数えない。SampleAnimation は
        // ModelImporter の Bake Into Pose を反映せず、座るクリップを元のルートの位置のまま数えて、範囲が大きく広がった（Item 64）。
        // 座った姿勢は MeasureSeated で数える。
        // ビルドのときに SceneBuilder が呼ぶ。
        public static Bounds MeasureAnimation(GameObject avatarObject, string label = "", ICollection<AnimationClip> skip = null)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var points = new List<Vector3>();
            animator.enabled = false;
            try
            {
                // 同じクリップが待機と身振りの両方に使われていても、1 回だけ数える。
                foreach (var clip in animator.runtimeAnimatorController.animationClips.Distinct())
                {
                    if (skip != null && skip.Contains(clip)) continue;
                    var clipPoints = new List<Vector3>();
                    var frames = Mathf.CeilToInt(clip.length * clip.frameRate);
                    for (var frame = 0; frame <= frames; frame++)
                    {
                        clip.SampleAnimation(avatarObject, Mathf.Min(frame / clip.frameRate, clip.length));
                        var (min, max) = BakedRange(avatarObject, root);
                        clipPoints.Add(min);
                        clipPoints.Add(max);
                    }
                    // どのクリップが範囲を広げているかを、あとで配置を調整するときに読めるよう、クリップごとに出す。
                    var (clipMin, clipMax) = MinMax(clipPoints);
                    Debug.Log($"[SRD] クリップの範囲{label}: {clip.name} {clipMax - clipMin:F3} m（最小 {clipMin:F3}、最大 {clipMax:F3}）");
                    points.AddRange(clipPoints);
                }
            }
            finally
            {
                animator.enabled = true;
            }
            var (lower, upper) = MinMax(points);
            var bounds = new Bounds();
            bounds.SetMinMax(lower, upper);
            return bounds;
        }

        // 座る身振りを、アバターのルートを seatPoint に置いて、Animator のステート（身振りの名前）で 1 周再生し、
        // SkinnedMeshRenderer.BakeMesh の頂点の範囲を、家具の根（furniture）の座標で取る。MeasureAnimation の SampleAnimation は
        // Bake Into Pose を反映しないので、Animator.Play と Animator.Update で再生する（Item 64 のローカルの検証）。ルートの
        // 位置は実行時に ParentConstraint が seatPoint に固定するので、ここでは Root Motion を当てない。
        // 戻り値の bounds は座ったアバターだけの範囲で、家具は数えない。机と椅子は、箱に収まらなければ見切れてよい（オーナーの
        // 「机なんて見切れてたって良い」。家具を数えると、ELF-MN1 の倍率が既定の 1.848 倍になり、カメラが引きすぎた）。
        // head は Head の骨、knees は左右の LowerLeg の骨の位置の中ほどで、poseStates の状態（座って作業している Loop）だけで数える。
        // null なら全部の状態で数える。poseBounds は poseStates の状態だけの範囲。
        // どれも家具の根の座標。ビルドのときに SceneBuilder が呼ぶ。
        public static (Bounds bounds, Bounds poseBounds, Vector3 head, Vector3 knees) MeasureSeated(GameObject avatarObject, Transform furniture, Transform seatPoint, IEnumerable<(string state, AnimationClip clip, int param)> motions, string[] poseStates = null)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var (position, rotation, rootMotion) = (root.position, root.rotation, animator.applyRootMotion);
            var points = new List<Vector3>();
            var posePoints = new List<Vector3>();
            var headBone = animator.GetBoneTransform(HumanBodyBones.Head);
            var leftKnee = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
            var rightKnee = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
            var headSum = Vector3.zero;
            var kneesSum = Vector3.zero;
            var samples = 0;
            root.SetPositionAndRotation(seatPoint.position, seatPoint.rotation);
            animator.applyRootMotion = false;
            try
            {
                foreach (var (state, clip, param) in motions)
                {
                    var clipPoints = new List<Vector3>();
                    // 状態には「パラメーターが自分の値と違えば待機へ戻る」遷移がある（AnimatorBuilder.AddState）。設定しないと、
                    // 最初の Update から待機へ戻る遷移が始まり、座った姿勢と立った姿勢を混ぜて数えた（両手の高さが 0.73 m。
                    // 実行時の座った姿勢は 0.94 m）。実行時の ModelController と同じく、パラメーターを身振りの値にする。
                    animator.SetInteger(AnimatorBuilderNames.ParameterName, param);
                    animator.Play(state, 0, 0f);
                    var frames = Mathf.CeilToInt(clip.length * clip.frameRate);
                    for (var frame = 0; frame <= frames; frame++)
                    {
                        animator.Update(frame == 0 ? 0f : 1f / clip.frameRate);
                        var (min, max) = BakedRange(avatarObject, furniture);
                        clipPoints.Add(min);
                        clipPoints.Add(max);
                        if (poseStates != null && !poseStates.Contains(state)) continue;
                        posePoints.Add(min);
                        posePoints.Add(max);
                        headSum += furniture.InverseTransformPoint(headBone.position);
                        kneesSum += (furniture.InverseTransformPoint(leftKnee.position) + furniture.InverseTransformPoint(rightKnee.position)) / 2f;
                        samples++;
                    }
                    var (clipMin, clipMax) = MinMax(clipPoints);
                    Debug.Log($"[SRD] 座る身振りの範囲（家具の根の座標）: {state} {clipMax - clipMin:F3} m（最小 {clipMin:F3}、最大 {clipMax:F3}）");
                    points.AddRange(clipPoints);
                }
            }
            finally
            {
                animator.applyRootMotion = rootMotion;
                root.SetPositionAndRotation(position, rotation);
            }
            var (lower, upper) = MinMax(points);
            var bounds = new Bounds();
            bounds.SetMinMax(lower, upper);
            var (poseLower, poseUpper) = MinMax(posePoints);
            var poseBounds = new Bounds();
            poseBounds.SetMinMax(poseLower, poseUpper);
            return (bounds, poseBounds, headSum / samples, kneesSum / samples);
        }

        // Animator のステートを 1 周再生し、顔の中心と両手の骨が通る点を、origin の座標で取る。ルートは placed に置く。height は、立つ範囲の高さ
        // （FacePosition と同じ式で、顔の中心を求める）。ビルドのときに SceneBuilder が呼ぶ。
        public static FramingPoints MeasureFraming(GameObject avatarObject, Transform origin, Transform placed, IEnumerable<(string state, AnimationClip clip, int param)> motions, float height, float drop = 0f, SkinnedMeshRenderer[] shoes = null, bool body = false)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var (position, rotation, rootMotion) = (root.position, root.rotation, animator.applyRootMotion);
            var head = animator.GetBoneTransform(HumanBodyBones.Head);
            var hands = new[] { animator.GetBoneTransform(HumanBodyBones.LeftHand), animator.GetBoneTransform(HumanBodyBones.RightHand) };
            // 体の左右の端に、揺れ骨（VRMSpringBone）の付く頂点は数えない。ビルド時には揺れ骨が動かず、前かがみの姿勢でエプロンが真横に突き出したまま
            // 数えられ、実行時（下に垂れる）の体が画面の中央からずれる。
            var sway = new HashSet<Transform>(body ? avatarObject.GetComponentsInChildren<VRMSpringBone>(true).SelectMany(b => b.RootBones).Where(b => b != null).SelectMany(b => b.GetComponentsInChildren<Transform>()) : Enumerable.Empty<Transform>());
            var still = !body ? null : avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>().Where(r => r.sharedMesh != null).ToDictionary(r => r, r =>
            {
                var bones = r.bones;
                return r.sharedMesh.boneWeights.Select((w, i) => (w, i)).Where(p => !sway.Contains(bones[p.w.boneIndex0])).Select(p => p.i).ToArray();
            });
            var (facePoints, handPoints, shoePoints, bodyPoints) = (new List<Vector3>(), new List<Vector3>(), new List<Vector3>(), new List<Vector3>());
            root.SetPositionAndRotation(placed.position, placed.rotation);
            animator.applyRootMotion = false;
            try
            {
                foreach (var (state, clip, param) in motions)
                {
                    animator.SetInteger(AnimatorBuilderNames.ParameterName, param);
                    animator.Play(state, 0, 0f);
                    var frames = Mathf.CeilToInt(clip.length * clip.frameRate);
                    for (var i = 0; i <= frames; i++)
                    {
                        animator.Update(i == 0 ? 0f : 1f / clip.frameRate);
                        facePoints.Add(origin.InverseTransformPoint(head.position + head.up * (FaceCenterOffset * height)) + Vector3.down * drop);
                        handPoints.AddRange(hands.Select(h => origin.InverseTransformPoint(h.position) + Vector3.down * drop));
                        if (shoes != null && i <= Damping * clip.frameRate)
                            shoePoints.AddRange(Outermost(shoes.SelectMany(s => BakedVertices(s.gameObject, origin)).SelectMany(v => v).Select(v => v + Vector3.down * drop).ToArray()));
                        if (!body) continue;
                        var (left, right) = (Vector3.positiveInfinity, Vector3.negativeInfinity);
                        foreach (var vertices in BakedVertices(avatarObject, origin, still))
                            foreach (var v in vertices)
                            {
                                if (v.x < left.x) left = v;
                                if (v.x > right.x) right = v;
                            }
                        bodyPoints.Add(left + Vector3.down * drop);
                        bodyPoints.Add(right + Vector3.down * drop);
                    }
                }
            }
            finally
            {
                animator.applyRootMotion = rootMotion;
                root.SetPositionAndRotation(position, rotation);
                animator.SetInteger(AnimatorBuilderNames.ParameterName, 0);
            }
            return new FramingPoints { face = Outermost(facePoints.ToArray()), hands = Outermost(handPoints.ToArray()), shoes = shoes == null ? System.Array.Empty<Vector3>() : Outermost(shoePoints.ToArray()), body = body ? Outermost(bodyPoints.ToArray()) : System.Array.Empty<Vector3>() };
        }

        // 投影した範囲の端になるのは外側の点だけなので、球面に均等に置いた 200 方向（フィボナッチ格子）で最も遠い点だけを残す。
        static Vector3[] Outermost(Vector3[] points) => Enumerable.Range(0, 200).Select(i =>
        {
            var y = 1f - (2f * i + 1f) / 200f;
            var (r, turn) = (Mathf.Sqrt(1f - y * y), i * Mathf.PI * (3f - Mathf.Sqrt(5f)));
            var direction = new Vector3(r * Mathf.Cos(turn), y, r * Mathf.Sin(turn));
            var (farthest, distance) = (points[0], Vector3.Dot(points[0], direction));
            foreach (var p in points)
            {
                var d = p.x * direction.x + p.y * direction.y + p.z * direction.z;
                if (d > distance) (farthest, distance) = (p, d);
            }
            return farthest;
        }).Distinct().ToArray();

        // いまの姿勢の頂点の範囲。頂点は 1 フレームに約 14 万個あり、Vector3.Min と LINQ で比べると、ビルドの計測が 10 分前後かかった。
        static (Vector3 min, Vector3 max) BakedRange(GameObject avatarObject, Transform space)
        {
            var (min, max) = (Vector3.positiveInfinity, Vector3.negativeInfinity);
            foreach (var vertices in BakedVertices(avatarObject, space))
                foreach (var v in vertices)
                {
                    if (v.x < min.x) min.x = v.x;
                    if (v.y < min.y) min.y = v.y;
                    if (v.z < min.z) min.z = v.z;
                    if (v.x > max.x) max.x = v.x;
                    if (v.y > max.y) max.y = v.y;
                    if (v.z > max.z) max.z = v.z;
                }
            return (min, max);
        }

        // いまの姿勢の頂点（space の座標）を、メッシュごとに返す。AvatarProfile が隠したもの（ツノや羽）は数えない。
        static IEnumerable<Vector3[]> BakedVertices(GameObject avatarObject, Transform space, Dictionary<SkinnedMeshRenderer, int[]> only = null)
        {
            var mesh = new Mesh();
            try
            {
                foreach (var renderer in avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    renderer.BakeMesh(mesh, true);
                    var toWorld = renderer.transform.localToWorldMatrix;
                    var vertices = mesh.vertices;
                    if (only != null) vertices = System.Array.ConvertAll(only[renderer], i => vertices[i]);
                    for (var i = 0; i < vertices.Length; i++) vertices[i] = toWorld.MultiplyPoint3x4(vertices[i]);
                    space.InverseTransformPoints(vertices);
                    yield return vertices;
                }
            }
            finally
            {
                // ビルドのとき（エディタの再生モードの外）にも呼ばれ、そこでは Destroy が使えない。
                DestroyImmediate(mesh);
            }
        }
    }
}
