using System.Collections.Generic;
using System.Linq;
using SRD.Core;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // ELF-MN1 に出すアバターの全体を、Sony の文書（Spatial Clipping）の "Basically you should arrange the objects so that
    // they do not come out of the Spatial Reality Display View Space." のとおり、プラグインの Gizmo が描く View Space の
    // 箱に収める。手段は Sony の「Spatial Reality Display View Space Scaling」の、SRDViewSpaceScale による View Space の
    // 大きさの調整である。箱の手前の面より手前に出た所は Spatial Clipping で切られ、断面が見える（ビルド 338）。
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
    // 表示している物の最も手前の点に合わせ、手前の面で切れないようにする（Sony の文書の Spatial Clipping）。対象は箱の横の
    // 中ほどに置き、箱の底はいつも部屋の床に置く（オーナーの「床だけは常にelfの底面と一致させろ」）。倍率と中ほどは
    // Mathf.SmoothDamp で変え、smoothTime は Cinemachine の CinemachineGroupFraming の Damping の既定値を使う。アバターが椅子と
    // 立っていた位置の間を移ったフレームだけは、中ほどを同じだけ移す（Cinemachine の OnTargetObjectWarped の "make the camera also
    // warp seamlessly" と同じ扱い）。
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
        // true のアクティビティ（AvatarProfile.Activity.follow）は、activityLoopExtents の x と z が Hips の骨からの相対である。
        [SerializeField] bool[] activityFollow = System.Array.Empty<bool>();
        // AvatarProfile.Activity.framing。0 のアクティビティは、Solve の既定の枠。
        [SerializeField] float[] activityFramingWidth = System.Array.Empty<float>();
        [SerializeField] float[] activityFramingTop = System.Array.Empty<float>();
        // 家具と小道具の Loop の間の範囲（activityExtents と同じ座標）。無いアクティビティは大きさ 0。
        [SerializeField] Bounds[] activityPropLoopExtents = System.Array.Empty<Bounds>();

        [SerializeField] AvatarActivity activity;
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
        // follow のアクティビティで、Hips のいまの位置を読む。followOrigin は、立っていたときのルートの位置（frame の座標）。
        Transform hipsBone;
        Vector3 followOrigin;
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
        const float MaxZoom = 3f;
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
            if (avatar != null) ArrangeScreen();
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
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
            hipsBone = avatar.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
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
            followOrigin = Quaternion.Inverse(frame) * standPosition;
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
                var wasSeated = arrangedIndex >= 0 && activitySeated[arrangedIndex];
                arrangedIndex = index;
                var nowSeated = index >= 0 && activitySeated[index];
                if (furniture != null && nowSeated) furniture.gameObject.SetActive(true);
                // アバターが椅子と立っていた位置の間を移ったフレームは、箱の中ほども同じだけ移す（クラスのコメント）。
                if (wasSeated != nowSeated) (feet, feetVelocity) = (TargetFeet(), Vector3.zero);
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
            var feetXBefore = feet.x;
            if (feet != targetFeet)
            {
                feet = Vector3.SmoothDamp(feet, targetFeet, ref feetVelocity, Damping);
                if ((feet - targetFeet).sqrMagnitude < 1e-10f) (feet, feetVelocity) = (targetFeet, Vector3.zero);
            }
            if (scale != targetScale)
            {
                scale = Mathf.SmoothDamp(scale, targetScale, ref scaleVelocity, Damping);
                if (Mathf.Approximately(scale, targetScale))
                {
                    (scale, scaleVelocity) = (targetScale, 0f);
                    QualitySettings.shadowDistance = shadowDistancePerScale * targetScale;
                }
            }
            // ズーム、移動、回転の操作中は、操作の処理（ApplyView と Place）に任せ、横の追従を止める。
            if (followIndex >= 0 && zoom == 1f && panX == 0f && panY == 0f && orbitYaw == 0f && orbitPitch == 0f) FollowLimits(feetXBefore, targetFeet.x, targetScale);
            Place();
            // 座るアクティビティを終え、倍率が戻り終わったら家具を隠す。
            if (furniture != null && furniture.gameObject.activeSelf && !(arrangedIndex >= 0 && activitySeated[arrangedIndex]) && scale == targetScale)
                furniture.gameObject.SetActive(false);
        }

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
            var index = arrangedIndex >= 0 && (activity.Leaving || activity.CurrentPhase == AvatarActivity.Phase.Outro)
                ? System.Array.IndexOf(activityIds, activity.Next.id) : arrangedIndex;
            (float scale, Vector3 feet) auto;
            float centerZ, nearestZ;
            if (index < 0)
            {
                auto = (standingScale, standingFeet);
                (centerZ, nearestZ) = ((standMin.z + standMax.z) / 2f, standMin.z);
            }
            else if (index < activityFollow.Length && activityFollow[index] && hipsBone != null)
            {
                // Loop の範囲（Hips からの相対）を、Hips のいまの位置へ動かして、毎フレーム求め直す。CinemachineGroupFraming が
                // CinemachineTargetGroup のいまの範囲を毎フレーム枠取りするのと同じ扱いで、変化は LateUpdate の SmoothDamp がならす。
                var delta = Quaternion.Inverse(frame) * hipsBone.position - followOrigin;
                delta.y = 0f;
                var (min, max) = (loopMin[index] + delta, loopMax[index] + delta);
                auto = Solve(min, max, min.z, FramingWidth(index), FramingTop(index));
                (centerZ, nearestZ) = ((min.z + max.z) / 2f, min.z);
            }
            else
            {
                auto = (loopScales[index], loopFeet[index]);
                (centerZ, nearestZ) = ((loopMin[index].z + loopMax[index].z) / 2f, Mathf.Min(loopMin[index].z, propLoopMinZ[index]));
            }
            // 自動の構図（設計書 item91 の 4.2）。上の auto は、全身の構図（4.5。main の自動の構図と同じ値）で、回したときに引く先になる。
            // 点は毎フレームのいまの位置から取る（試作と同じ。手の動きによる揺れは、LateUpdate の SmoothDamp がならす）。
            var whole = auto;
            auto = SolveEssential(nearestZ, centerZ);
            // follow のアクティビティ（いまは drink）は、歩く動きとかがむ姿勢で、毎フレームの目標の倍率が 3.5 秒周期で 17% 動き、頭が左右の辺で切れた。
            // そこで、倍率は、このアクティビティで毎フレーム求めた倍率の最大（最も引いた値）に固定し、引く向きにだけ更新する（縦は動かない）。
            // 横の位置は、対象の点の範囲が領域の 10〜90% の中にある間は目標を動かさず、出たときだけ出た分ずらす（FollowLimits が 0.5 秒の Damping と
            // 左右 5% の Hard Limits を掛ける）。Cinemachine の Position Composer の Dead Zone、Damping、Hard Limits に倣った。倍率（距離）は、
            // Position Composer も対象の動きで変えない。Lookahead は、文書に "sensitive to noisy animation" とあり、行ったり来たりする drink で
            // 揺れを増やすので使わない。CinemachineGroupFraming のように倍率を毎フレーム合わせる案は、周期的に寄ったり引いたりした（設計書 item91 の 6.3）。
            if (index >= 0 && index < activityFollow.Length && activityFollow[index])
            {
                if (followIndex != index) { followIndex = index; followScale = auto.scale; followBaseX = feet.x - panX; }
                followScale = Mathf.Max(followScale, auto.scale);
                // 2 本指の移動、ズーム、回転の操作中は、feet.x に操作の量が入っている（ApplyView が panX を足す）ので、feet.x を基準にすると、毎フレーム panX が足されて
                // 箱が操作した量より大きくずれる。操作中は、操作の直前の位置を基準にして追従を止め、操作の量だけがずれるようにする（LateUpdate も同じ条件で追従を止める）。
                var operated = zoom != 1f || panX != 0f || panY != 0f || orbitYaw != 0f || orbitPitch != 0f;
                if (!operated) followBaseX = feet.x;
                float err = 0f;
                if (!operated)
                {
                    var range = EssentialRange(scale, feet);
                    if (range.uMin < FollowZone && range.uMax > 1f - FollowZone) err = (range.uMin + range.uMax) / 2f - 0.5f;
                    else if (range.uMin < FollowZone) err = range.uMin - FollowZone;
                    else if (range.uMax > 1f - FollowZone) err = range.uMax - (1f - FollowZone);
                }
                auto = (followScale, new Vector3(followBaseX + err * boxSize.x * scale * Mathf.Max(Widen, 1f) * 0.8f, standGround, auto.feet.z));
            }
            else followIndex = -1;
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

        // 自動の構図の値（設計書 item91）。どれも、設計者の試作の結果で決めた経験値で、出典の数値は無い。
        // 上端は、ELF-MN1 がパネルの上の辺から 5%、端末の画面が見出しの下端から描く領域の高さの 3%（Replika と Chill with You の、UI のすぐ下に頭を置く構図に合わせた。
        // ELF-MN1 は Gatebox の筒の中の頭上の余白 5〜10% の小さい方）。左右の余白は 5%。手の半径は 0.06 m。
        // 倍率は、全身の構図の立つ構図（standingScale）の 1.6 倍より大きくは映さない（上限が無いと、read_seiza は 1.71 倍、read_knees は 1.81 倍、game は 1.91 倍になり、
        // 見る人に近い膝と足が画面の下半分を占めた）。構図の対象と枠取りは、Cinemachine の CinemachineTargetGroup（メンバーの位置と半径）と
        // CinemachineGroupFraming の Framing Mode の Vertical（横の広がりで倍率を決めない）に倣った。
        // 3% では、work の頭が見出しの下端より 6 px 上に出て、時計の下に入った（毛先と、手の動きにカメラが遅れる分が、計算上の上端に入らない）。
        // 3.5% にした値は、試作ではなく work の実測で決めた経験値で、出典の数値は無い。
        const float TopMarginScreen = 0.035f;
        const float TopMarginElf = 0.05f;
        const float SideMargin = 0.05f;
        const float HandRadius = 0.06f;
        const float EssentialCap = 1.6f;
        // 手に持つ物として数える Renderer の一辺の上限（m）。
        const float HoldMaxSize = 0.4f;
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
                screenTopInset = value;
            }
        }
        readonly List<Vector3> essentials = new();
        Renderer[] propRenderers;

        // 歩く drink の横の追従（設計書 item91 の 6.3）。値は試作で決めた経験値で、出典の数値は無い（Position Composer の既定値でもない）。
        // 対象の点の範囲の左右の端が、領域の FollowZone〜1 − FollowZone の中にある間は、箱を動かさない（Dead Zone）。
        const float FollowZone = 0.1f;
        // 箱の横の動きの Damping（秒）。
        const float FollowDamping = 0.5f;
        // 追従しているアクティビティの番号（activityIds の中）。していないときは -1。followScale は、そのアクティビティで毎フレーム求めた倍率の最大。
        int followIndex = -1;
        float followScale;
        float followXVelocity;
        float followBaseX;
        // 端末の画面で、PlaceScreenCamera が視野を、描く領域の縦横比へ広げる比。
        float Widen => !connected && ScreenViewAspect > 0f ? ScreenViewAspect / ScreenPanelAspect : 1f;

        // 箱（倍率 s、位置 f）で、対象の点（EssentialPoints）を投影した範囲（描く領域の座標）。SolveEssential と同じ投影である。
        (float uMin, float uMax, float vTop) EssentialRange(float s, Vector3 f)
        {
            EssentialPoints(out var topY);
            var w = watcher.localPosition * unit;
            var o = f - boxFloor * s;
            var eye = o + w * s;
            var pa = o + new Vector3(boxMin.x, boxMin.y, boxMin.z) * unit * s;
            var pb = o + new Vector3(boxMax.x, boxMin.y, boxMin.z) * unit * s;
            var pc = o + new Vector3(boxMin.x, boxMax.y, boxMax.z) * unit * s;
            var (vr, vu) = (pb - pa, pc - pa);
            var normal = Vector3.Cross(vr, vu);
            var widen = Widen;
            (float u, float v) Project(Vector3 p)
            {
                var d = p - eye;
                var q = eye + d * (Vector3.Dot(pa - eye, normal) / Vector3.Dot(d, normal));
                var u = Vector3.Dot(q - pa, vr) / vr.sqrMagnitude;
                var v = Vector3.Dot(q - pa, vu) / vu.sqrMagnitude;
                if (widen >= 1f) u = 0.5f + (u - 0.5f) / widen;
                else v = 0.5f + (v - 0.5f) * widen;
                return (u, v);
            }
            var (uMin, uMax, vTop) = (float.PositiveInfinity, float.NegativeInfinity, float.NegativeInfinity);
            foreach (var p in essentials)
            {
                var (u, v) = Project(p);
                (uMin, uMax, vTop) = (Mathf.Min(uMin, u), Mathf.Max(uMax, u), Mathf.Max(vTop, v));
            }
            var face = FacePosition();
            vTop = Mathf.Max(vTop, Project(new Vector3(face.x, topY, face.z)).v);
            return (uMin, uMax, vTop);
        }

        // 箱の横は、目標へ FollowDamping 秒の SmoothDamp で動かし、そのあと、対象の点が左右の余白（SideMargin）を越えるなら、その分だけすぐ動かす
        // （Position Composer の Hard Limits）。頭の上端が見出しの下端を越えるなら、倍率を目標へすぐ合わせる。
        void FollowLimits(float feetXBefore, float targetX, float targetScale)
        {
            feet.x = Mathf.SmoothDamp(feetXBefore, targetX, ref followXVelocity, FollowDamping);
            feetVelocity.x = 0f;
            var topHard = connected ? 1f : 1f - ScreenTopInset;
            var r = EssentialRange(scale, feet);
            if (r.vTop > topHard && scale < targetScale) { (scale, scaleVelocity) = (targetScale, 0f); r = EssentialRange(scale, feet); }
            var k = boxSize.x * scale * Mathf.Max(Widen, 1f) * 0.8f;
            for (var n = 0; n < 4; n++)
            {
                // 対象の幅が左右の余白の内側（1 − 2 × SideMargin）より広いときは、左右の端を交互に直すと片側だけが出るので、範囲の中ほどを中央に置く。
                var shift = r.uMax - r.uMin > 1f - 2f * SideMargin ? (r.uMin + r.uMax) / 2f - 0.5f
                    : r.uMin < SideMargin ? r.uMin - SideMargin : r.uMax > 1f - SideMargin ? r.uMax - (1f - SideMargin) : 0f;
                if (Mathf.Abs(shift) < 1e-4f) break;
                feet.x += shift * k;
                r = EssentialRange(scale, feet);
            }
        }

        // 構図の対象の点（設計書 item91 の 4.1）。顔の中心（半径は縦と横に同じ。横になると頭の向きが変わる）、両手の骨、手に持つ物
        // （アバターのルートの下の、SkinnedMeshRenderer でなく、有効で、一辺 HoldMaxSize 以下の Renderer の bounds の 8 隅）を、
        // いまの位置から取る。脚、足、家具は含めない。IMERIS では、缶、本、ドーナツは SkinnedMeshRenderer なので入らない（試作と同じ）。
        void EssentialPoints(out float topY)
        {
            essentials.Clear();
            var face = FacePosition();
            // 横になると頭の向きが変わるので、顔は中心から全方向に同じ半径で数える。
            var r = Mathf.Max(FaceHalfWidth, FaceHalfHeight);
            essentials.Add(face + new Vector3(-r, 0f, 0f)); essentials.Add(face + new Vector3(r, 0f, 0f));
            essentials.Add(face + new Vector3(0f, -r, 0f)); essentials.Add(face + new Vector3(0f, r, 0f));
            topY = face.y + r;
            var animator = avatar.GetComponent<Animator>();
            foreach (var bone in new[] { HumanBodyBones.LeftHand, HumanBodyBones.RightHand })
            {
                var t = animator.GetBoneTransform(bone);
                if (t == null) continue;
                var p = Quaternion.Inverse(frame) * t.position;
                essentials.Add(p + new Vector3(-HandRadius, 0f, 0f)); essentials.Add(p + new Vector3(HandRadius, 0f, 0f));
                essentials.Add(p + new Vector3(0f, HandRadius, 0f));
                topY = Mathf.Max(topY, p.y + HandRadius);
            }
            propRenderers ??= avatar.GetComponentsInChildren<Renderer>(true).Where(r => r is not SkinnedMeshRenderer).ToArray();
            foreach (var pr in propRenderers)
            {
                if (pr == null || !pr.enabled || !pr.gameObject.activeInHierarchy) continue;
                var b = pr.bounds;
                if (Mathf.Max(b.size.x, b.size.y, b.size.z) > HoldMaxSize) continue;
                foreach (var c in Corners(b))
                {
                    var p = Quaternion.Inverse(frame) * c;
                    essentials.Add(p);
                    topY = Mathf.Max(topY, p.y);
                }
            }
        }

        // 自動の構図（設計書 item91 の 4.2 と 4.3）。見る人の既定の位置からパネルへ点を投影し、上端（topLimit）と左右（widthLimit）に収まる最小の倍率と、
        // 箱の位置を、60 回の繰り返しで求める。端末の画面は、PlaceScreenCamera が視野を、描く領域の縦横比へ広げるので、広げた後の座標に直してから制約を掛ける。
        // 床（箱の底）は、これまでどおり部屋の床（standGround）に置く。
        (float scale, Vector3 feet) SolveEssential(float nearestZ, float centerZ)
        {
            EssentialPoints(out var topY);
            var s = boxStandingScale;
            var f = new Vector3(essentials.Average(p => p.x), standGround, centerZ);
            var w = watcher.localPosition * unit;
            var a = new Vector3(boxMin.x, boxMin.y, boxMin.z) * unit;
            var b = new Vector3(boxMax.x, boxMin.y, boxMin.z) * unit;
            var c = new Vector3(boxMin.x, boxMax.y, boxMax.z) * unit;
            var widen = !connected && ScreenViewAspect > 0f ? ScreenViewAspect / ScreenPanelAspect : 1f;
            var topLimit = connected ? 1f - TopMarginElf : 1f - ScreenTopInset - TopMarginScreen;
            var widthLimit = 1f - 2f * SideMargin;
            for (var n = 0; n < 60; n++)
            {
                f.z = centerZ;
                var front = f.z - boxSize.z * s / 2f;
                if (nearestZ < front) f.z -= front - nearestZ;
                var o = f - boxFloor * s;
                var eye = o + w * s;
                var (pa, pb, pc) = (o + a * s, o + b * s, o + c * s);
                var (vr, vu) = (pb - pa, pc - pa);
                var normal = Vector3.Cross(vr, vu);
                (float u, float v) Project(Vector3 p)
                {
                    var d = p - eye;
                    var q = eye + d * (Vector3.Dot(pa - eye, normal) / Vector3.Dot(d, normal));
                    var u = Vector3.Dot(q - pa, vr) / vr.sqrMagnitude;
                    var v = Vector3.Dot(q - pa, vu) / vu.sqrMagnitude;
                    // 描く領域（パネルを広げた視野）の座標にする。
                    if (widen >= 1f) u = 0.5f + (u - 0.5f) / widen;
                    else v = 0.5f + (v - 0.5f) * widen;
                    return (u, v);
                }
                var (uMin, uMax, vMax) = (float.PositiveInfinity, float.NegativeInfinity, float.NegativeInfinity);
                foreach (var p in essentials)
                {
                    var (u, v) = Project(p);
                    (uMin, uMax, vMax) = (Mathf.Min(uMin, u), Mathf.Max(uMax, u), Mathf.Max(vMax, v));
                }
                // 頭の上端は、顔の中心の真上の点で数える。
                var face = FacePosition();
                vMax = Mathf.Max(vMax, Project(new Vector3(face.x, topY, face.z)).v);
                var fill = uMax - uMin;
                s *= Mathf.Pow(Mathf.Max(fill / widthLimit, vMax / topLimit), 0.6f);
                s = Mathf.Max(s, standingScale / EssentialCap);
                f.x += ((uMin + uMax) / 2f - 0.5f) * boxSize.x * s * 0.8f * Mathf.Max(widen, 1f);
            }
            if (float.IsFinite(s) && s > 0f && float.IsFinite(f.x) && float.IsFinite(f.z)) return (s, f);
            return (boxStandingScale, new Vector3(0f, standGround, centerZ));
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
            else
            {
                f.y = standGround;
                f.z = centerZ;
                var front = f.z - boxSize.z * s / 2f;
                if (nearestZ < front) f.z -= front - nearestZ;
            }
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
            Room.Fit(watcher, roomMin, roomMax, litMin, litMax, tilesPerMeter);
            if (log) Debug.Log($"[SRD] 部屋を置いた（frame の座標、m）: {roomMin:F3}〜{roomMax:F3}（広げる前 {litMin:F3}〜{litMax:F3}）、余白 {margin:F3}、壁紙 1 枚 {1f / tilesPerMeter:F3} m");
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
            // 寝室の手前の壁より手前は描かない（RoomFaces.FrontClipPoint）。near の面を、カメラの向きに垂直なまま、その壁の点まで進める。
            // 回している間は使わない（回すと、手前の壁の位置がカメラの横や後ろになり、アバターを切る）。
            if (Room != null && Room.HasFrontClip && orbitYaw == 0f && orbitPitch == 0f)
                near = Mathf.Max(near, Vector3.Dot(Room.transform.TransformPoint(Room.FrontClipPoint) - eye, -vn));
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
                        var (min, max) = MinMax(BakedVertices(avatarObject).Select(root.InverseTransformPoint));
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
        // center は bounds の幅と奥行の中ほど（y は床の 0）。hands は両手の骨（LeftHand、RightHand）の位置の中ほど、head は
        // Head の骨の位置の中ほど、headRadius は Head の骨から頭の上端の頂点までの距離の最大（Item 64 の端末の画面のカメラ）で、
        // poseStates の状態（座って作業している Loop）だけで数える。null なら全部の状態で数える。poseBounds は poseStates の
        // 状態だけの範囲。
        // どれも家具の根の座標。ビルドのときに SceneBuilder が呼ぶ。
        public static (Bounds bounds, Bounds poseBounds, Vector3 center, Vector3 hands, Vector3 head, Vector3 knees, float headRadius, Bounds poseAroundHips) MeasureSeated(GameObject avatarObject, Transform furniture, Transform seatPoint, IEnumerable<(string state, AnimationClip clip, int param)> motions, string[] poseStates = null)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var (position, rotation, rootMotion) = (root.position, root.rotation, animator.applyRootMotion);
            var points = new List<Vector3>();
            var posePoints = new List<Vector3>();
            var leftHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
            var rightHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
            var headBone = animator.GetBoneTransform(HumanBodyBones.Head);
            var leftKnee = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
            var rightKnee = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            var aroundHips = new List<Vector3>();
            var handsSum = Vector3.zero;
            var headSum = Vector3.zero;
            var kneesSum = Vector3.zero;
            var samples = 0;
            var headRadius = 0f;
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
                        var local = BakedVertices(avatarObject).Select(furniture.InverseTransformPoint).ToList();
                        var (min, max) = MinMax(local);
                        clipPoints.Add(min);
                        clipPoints.Add(max);
                        if (poseStates != null && !poseStates.Contains(state)) continue;
                        posePoints.Add(min);
                        posePoints.Add(max);
                        var hip = furniture.InverseTransformPoint(hips.position);
                        aroundHips.Add(new Vector3(min.x - hip.x, min.y, min.z - hip.z));
                        aroundHips.Add(new Vector3(max.x - hip.x, max.y, max.z - hip.z));
                        var head = furniture.InverseTransformPoint(headBone.position);
                        var top = local.Aggregate((a, b) => b.y > a.y ? b : a);
                        headRadius = Mathf.Max(headRadius, Vector3.Distance(head, top));
                        headSum += head;
                        handsSum += (furniture.InverseTransformPoint(leftHand.position) + furniture.InverseTransformPoint(rightHand.position)) / 2f;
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
            var center = new Vector3((lower.x + upper.x) / 2f, 0f, (lower.z + upper.z) / 2f);
            var bounds = new Bounds();
            bounds.SetMinMax(lower, upper);
            var (poseLower, poseUpper) = MinMax(posePoints);
            var poseBounds = new Bounds();
            poseBounds.SetMinMax(poseLower, poseUpper);
            var (hipsLower, hipsUpper) = MinMax(aroundHips);
            var poseAroundHips = new Bounds();
            poseAroundHips.SetMinMax(hipsLower, hipsUpper);
            return (bounds, poseBounds, center, handsSum / samples, headSum / samples, kneesSum / samples, headRadius, poseAroundHips);
        }

        // いまの姿勢の頂点（世界の座標）。AvatarProfile が隠したもの（ツノや羽）は数えない。
        static List<Vector3> BakedVertices(GameObject avatarObject)
        {
            var mesh = new Mesh();
            try
            {
                var points = new List<Vector3>();
                foreach (var renderer in avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    renderer.BakeMesh(mesh, true);
                    var toWorld = renderer.transform.localToWorldMatrix;
                    points.AddRange(mesh.vertices.Select(v => toWorld.MultiplyPoint3x4(v)));
                }
                return points;
            }
            finally
            {
                // ビルドのとき（エディタの再生モードの外）にも呼ばれ、そこでは Destroy が使えない。
                DestroyImmediate(mesh);
            }
        }
    }
}
