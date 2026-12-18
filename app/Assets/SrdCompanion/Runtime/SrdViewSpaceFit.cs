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
    // なり、使えなかった（ローカルの IMERIS で、待機アニメーションの範囲 (0.39, 1.45, 0.37) m に対して (2.36, 2.79, 2.06) m）。
    // その分は含めない。接続中に実際の頂点と箱を比べたログ（ビルド 348 以降の 14,818 件）では、はみ出しは 72 件で、
    // すべて縦、最大 0.37 mm だった。
    // 範囲はビルドのときに SceneBuilder が数えて extent に入れ、つながるたびに同じ大きさと位置を当てる。実行時に数えると、
    // iPad で 6.7 秒、画面が止まった（ビルド 341）。
    // 椅子に座る身振り（IMERIS.json の seated）の間だけ、座ったアバターを収める倍率に変える（Item 62、Item 64）。机と椅子は数えない。
    // 箱の中ほどは、アバターが椅子へ移ったフレームで同じだけ移す。Cinemachine の OnTargetObjectWarped の "make the camera also
    // warp seamlessly" と同じ扱いで、位置には Damping を掛けない。倍率は Mathf.SmoothDamp で変え、smoothTime は Cinemachine の
    // CinemachineGroupFraming の Damping の既定値を使う。Cinemachine は ELF-MN1 の側には使わない（SRDViewSpaceScale を出力しない）。
    // 端末の画面の座っている間のカメラにだけ使う（Item 64、AvatarSeat）。
    // 横になっている間（ChatdollKit の Sleep のモードの待機で、寝るクリップを再生している間。Item 69、AvatarSleep）も、座る身振りと同じ方式で、床に横になった
    // アバターを収める倍率に変える。立っている倍率のままだと、横になった体が箱の左右の壁から出た（Item 69 のスクリーンショット）。
    // マネージャーの LateUpdate（既定の順序 0）が、同じフレームで Presence の位置と大きさから SRD のカメラを決めるので、
    // それより先に動く。
    [DefaultExecutionOrder(-1)]
    public sealed class SrdViewSpaceFit : MonoBehaviour
    {
        const float Headroom = 0.1f;
        // CinemachineGroupFraming の `public float Damping = 2f;`（Tooltip "How aggressively the camera tries to frame the group."）。
        const float Damping = 2f;

        [SerializeField] PortraitSRDManager manager;

        // アバターのルートの座標での、待機アニメーションの 1 周の範囲。
        [SerializeField] Bounds extent;

        // ELF-MN1 の中の部屋（奥と左右の壁と床）。SceneBuilder が Presence の子に置く。マネージャーの子なので、
        // SRDViewSpaceScale とマネージャーの位置にはそのまま付いてくる。マネージャーごと、つないでいる間だけ有効になる。
        [SerializeField] RoomFaces room;

        // 机と椅子（シーンのルート。世界に固定）。座る身振りの間と、立ったあとに倍率が戻り終わるまでだけ有効にする。
        [SerializeField] Transform furniture;

        // 家具の根の座標での、座る身振りの 1 周の範囲（座ったアバターだけ）。seated の身振りが無いビルドでは大きさ 0 で、
        // そのときは座る身振りの処理を行わない。
        [SerializeField] Bounds seatedExtent;
        // 家具の根の座標での、座ったアバターの頂点だけの範囲の、幅と奥行の中ほど（y は床の 0）。
        [SerializeField] Vector3 seatedCenter;
        // 家具の根の座標での、座ってタイピングしている Loop の状態（loopStates）だけの範囲。Loop の間は、この範囲が収まる倍率まで
        // 寄せる（オーナーの「調べ物するときにカメラが引きすぎ」「カメラを寄せたり引いたりしろ」）。Intro と Outro の間は、
        // 立ち上がる姿勢を含む seatedExtent の倍率まで引く。
        [SerializeField] Bounds seatedLoopExtent;
        [SerializeField] string[] loopStates;

        // アバターのルートの座標での、寝るクリップの 1 周の範囲。寝るクリップが無いビルドでは大きさ 0。
        [SerializeField] Bounds sleepExtent;
        // アバターのルートの座標での、寝るクリップを通した足の最低点の高さ。寝ている間は、床をこの高さに置く。
        [SerializeField] float sleepGround;

        // ELF-MN1 の部屋。AvatarSleep が、寝ている間の抱き枕に、床と同じ環境光を当てるときに使う。
        public RoomFaces Room => room;

        Transform avatar;
        // Item 64 の AvatarSeat がアバターのルートに付ける。weight が 1 の間を、座る身振りの間とする。
        ParentConstraint seat;
        // 部屋のために書き換える前の影の設定。品質の設定は全体に効くので、切断で戻し、端末の画面のアバターの影を、
        // 一度つないだかどうかで変えない。
        (ShadowQuality shadows, ShadowResolution resolution, int cascades, float distance)? screenShadows;

        // 接続のときに Arrange が決め、LateUpdate が毎フレーム使う値。LateUpdate では割り当てをしないよう、範囲の計算は
        // Arrange でだけ行う。
        bool arranged;
        Quaternion frame;
        float unit;
        Vector3 boxFloor;
        Vector3 standingFeet;
        Vector3 seatedFeet;
        Vector3 seatedLoopFeet;
        // いま箱の床の中ほどに重ねている点と、その変化の速さ（Mathf.SmoothDamp と同じく Vector3.SmoothDamp で変える）。
        Vector3 feet;
        Vector3 feetVelocity;
        float standingScale;
        float seatedScale;
        float seatedLoopScale;
        int[] loopHashes;
        Animator avatarAnimator;
        float shadowTarget;
        float shadowDistancePerScale;
        bool seated;
        Vector3 sleepingFeet;
        float sleepingScale;
        // AvatarSleep が SetSleeping で書く。
        bool sleeping;
        bool arrangedSleeping;
        float scale;
        float scaleVelocity;

        bool HasSeated => seatedExtent.size != Vector3.zero;
        bool HasSleep => sleepExtent.size != Vector3.zero;

        // AvatarSleep から受ける。
        public void SetSleeping(bool value)
        {
            sleeping = value;
        }

        void Start()
        {
            manager.OnSRDManagerReadyEvent.AddListener(Apply);
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。
        public void OnDisplayConnectionChanged(bool connected)
        {
            if (connected) return;
            // 家具はマネージャーの外にあり、マネージャーと一緒には無効にならない。倍率が戻り終わるのを待たずに、ここで無効にする。
            arranged = false;
            if (furniture != null) furniture.gameObject.SetActive(false);
            if (screenShadows is not { } saved) return;
            QualitySettings.shadows = saved.shadows;
            QualitySettings.shadowResolution = saved.resolution;
            QualitySettings.shadowCascades = saved.cascades;
            QualitySettings.shadowDistance = saved.distance;
            screenShadows = null;
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
            avatarAnimator = avatarObject.GetComponent<Animator>();
            loopHashes = (loopStates ?? System.Array.Empty<string>()).Select(Animator.StringToHash).ToArray();
            seat = null;
            if (manager.IsConnectionActive) Apply();
        }

        void Apply()
        {
            // 同じ OnSRDManagerReadyEvent で先に SrdDisplaySwitch.OnReady が切断していたら、部屋の影の設定を当てない。
            if (avatar == null || !manager.IsConnectionActive) return;
            var (boxMin, boxMax) = ViewSpaceBox();
            Arrange(manager.Presence, boxMin, boxMax, new SRDCameras(manager).WatcherCameraObject.transform);
        }

        // presence と箱を、Apply の中で求めずに引数で受ける。エディタでは接続できず Apply が戻るので、ローカルで部屋を描いて
        // 確認するときは、プレハブの Presence と機器の寸法で、リフレクションで呼ぶ。
        void Arrange(Transform presence, Vector3 boxMin, Vector3 boxMax, Transform watcher)
        {
            // プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、UniVRM 0.x のアバターは +Z を向くので、
            // マネージャーを Y 軸で 180 度回す。
            manager.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            // Presence はマネージャーの子で、位置は 0、向きと大きさは機器ごとの補正（PortraitSRDManager.OnSessionReady）。
            frame = manager.transform.rotation * presence.localRotation;
            unit = presence.localScale.x;
            var box = (boxMax - boxMin) * unit;
            boxFloor = new Vector3((boxMin.x + boxMax.x) / 2f, boxMin.y, (boxMin.z + boxMax.z) / 2f) * unit;
            seated = IsSeated();
            // 立った範囲と家具の位置は、座っているかに関係なく、つながるたびに立っていた位置から求める。座っている間は、
            // アバターのルートが椅子にあるので、AvatarSeat が座る前に書いた ParentConstraint の At Rest の値を使う。
            var (standPosition, standRotation) = StandingPose();
            var standing = Matrix4x4.TRS(standPosition, standRotation, avatar.lossyScale);
            var (standMin, standMax) = InFrame(frame, Corners(extent).Select(standing.MultiplyPoint3x4));
            var size = standMax - standMin;
            standingScale = Mathf.Max(size.x / box.x, size.y * (1f + Headroom) / box.y, size.z / box.z);
            // アバターの足元の中ほどを、箱の床の面の中ほどに重ねる。
            standingFeet = new Vector3((standMin.x + standMax.x) / 2f, standMin.y, (standMin.z + standMax.z) / 2f);
            Debug.Log($"[SRD] 表示の空間に合わせた: 箱 {box * standingScale:F3} m（SRDViewSpaceScale {standingScale:F2}、Presence の中の箱 {boxMax - boxMin:F4}）、"
                + $"アバターの範囲 {size:F3} m（ビルド時に数えた範囲 {extent.size:F3} m）");
            if (HasSeated)
            {
                // 家具の根は、既定の箱でのアバターの範囲の中ほどから、アバターの +X へ箱の幅の半分だけ離した床に置く。
                // 立っている間は箱の側壁の外にある。
                furniture.SetPositionAndRotation(
                    standing.MultiplyPoint3x4(new Vector3(extent.center.x, extent.min.y, extent.center.z)) + standRotation * Vector3.right * (box.x * standingScale / 2f),
                    standRotation);
            }
            if (HasSeated)
            {
                // 座ったアバターの中ほどを箱の床の中ほどに重ね、そこから座る身振りの範囲の最も遠い端までが箱の半分に収まる倍率と、
                // 既定の倍率のうち、大きい方にする。
                var center = Quaternion.Inverse(frame) * furniture.TransformPoint(new Vector3(seatedCenter.x, 0f, seatedCenter.z));
                var (min, max) = InFrame(frame, Corners(seatedExtent).Select(furniture.TransformPoint));
                var half = Vector3.Max(max - center, center - min);
                seatedScale = Mathf.Max(standingScale, 2f * half.x / box.x, (max.y - center.y) * (1f + Headroom) / box.y, 2f * half.z / box.z);
                // Loop の倍率は、既定の倍率との大きい方を取らない。座ってタイピングしている間は、立っているときより寄ってよい。
                // 中ほどは Loop の範囲の幅と奥行の中ほどにする（Item 74 の設計の 5 節）。全部の範囲の中ほどのまま Loop の範囲を収めると、
                // 幅と奥行の片側が倍率を決め、Loop の倍率が既定の 1.190 倍になった（Item 64 の画面のレビュー）。
                var loopCenter = Quaternion.Inverse(frame) * furniture.TransformPoint(new Vector3(seatedLoopExtent.center.x, 0f, seatedLoopExtent.center.z));
                var (loopMin, loopMax) = InFrame(frame, Corners(seatedLoopExtent).Select(furniture.TransformPoint));
                var loopHalf = Vector3.Max(loopMax - loopCenter, loopCenter - loopMin);
                seatedLoopScale = Mathf.Max(2f * loopHalf.x / box.x, (loopMax.y - loopCenter.y) * (1f + Headroom) / box.y, 2f * loopHalf.z / box.z);
                seatedFeet = center;
                seatedLoopFeet = loopCenter;
                Debug.Log($"[SRD] 座る身振りの間の倍率: SRDViewSpaceScale {seatedScale:F2}（既定の {seatedScale / standingScale:F3} 倍）、Loop の間 {seatedLoopScale:F2}（既定の {seatedLoopScale / standingScale:F3} 倍）、"
                    + $"座る身振りの範囲 {max - min:F3} m（ビルド時に数えた範囲 {seatedExtent.size:F3} m）");
            }
            if (HasSleep)
            {
                // 寝ている範囲は、立っている位置と向きのルートの座標で数えた。立っている範囲と同じく、足元（床に接する面）の
                // 中ほどを箱の床の中ほどに重ね、箱に収まる倍率にする。
                Vector3 sleepSize;
                (sleepingScale, sleepingFeet, sleepSize) = FitInBox(frame, sleepExtent, standing, box, sleepGround);
                Debug.Log($"[SRD] 寝ている間の倍率: SRDViewSpaceScale {sleepingScale:F2}（既定の {sleepingScale / standingScale:F3} 倍）、"
                    + $"寝ている範囲 {sleepSize:F3} m（ビルド時に数えた範囲 {sleepExtent.size:F3} m）");
            }
            arrangedSleeping = sleeping && !seated;
            // 接続した直後は、前の状態が無いので Damping を掛けない（CinemachineGroupFraming の
            // `var damping = vcam.PreviousStateIsValid && deltaTime >= 0 ? Damping : 0;`）。
            scale = TargetScale();
            shadowTarget = scale;
            scaleVelocity = 0f;
            feet = TargetFeet();
            feetVelocity = Vector3.zero;
            if (HasSeated)
            {
                room.LightFurniture(furniture);
                furniture.gameObject.SetActive(seated);
            }
            Place();
            room.Fit(watcher, boxMin, boxMax, unit * scale, unit * standingScale);
            screenShadows ??= (QualitySettings.shadows, QualitySettings.shadowResolution, QualitySettings.shadowCascades, QualitySettings.shadowDistance);
            FitShadows(presence, watcher, boxMin, boxMax, ShadowResolution.High);
            // Shadow Distance は見る人から箱の角までの世界の距離で決まり、倍率に比例する。
            shadowDistancePerScale = QualitySettings.shadowDistance / scale;
            arranged = true;
        }

        void LateUpdate()
        {
            if (!arranged || (!HasSeated && !HasSleep)) return;
            var nowSeated = HasSeated && IsSeated();
            var nowSleeping = HasSleep && sleeping && !nowSeated;
            if (nowSeated != seated || nowSleeping != arrangedSleeping)
            {
                seated = nowSeated;
                arrangedSleeping = nowSleeping;
                if (seated) furniture.gameObject.SetActive(true);
                // 倍率を変える途中で影が切れないよう、いまと行き先の倍率のうち大きい方で当てる。
                QualitySettings.shadowDistance = shadowDistancePerScale * Mathf.Max(scale, TargetScale());
                // アバターが椅子と立っていた位置の間を移ったフレームは、箱の中ほども同じだけ移す（クラスのコメント）。
                feet = TargetFeet();
                feetVelocity = Vector3.zero;
                Place();
            }
            var target = TargetScale();
            if (target != shadowTarget)
            {
                // 座っている間に、Loop と Intro、Outro で行き先が替わる。倍率を変える途中で影が切れないよう、いまと行き先の倍率の
                // うち大きい方で当てる。
                shadowTarget = target;
                QualitySettings.shadowDistance = shadowDistancePerScale * Mathf.Max(scale, target);
            }
            var targetFeet = TargetFeet();
            if (feet != targetFeet)
            {
                // 座っている間に、Loop と Intro、Outro で行き先が替わる。倍率と同じ Damping で移す。
                feet = Vector3.SmoothDamp(feet, targetFeet, ref feetVelocity, Damping);
                if ((feet - targetFeet).sqrMagnitude < 1e-10f)
                {
                    feet = targetFeet;
                    feetVelocity = Vector3.zero;
                }
                if (scale == target) Place();
            }
            if (scale != target)
            {
                scale = Mathf.SmoothDamp(scale, target, ref scaleVelocity, Damping);
                if (Mathf.Approximately(scale, target))
                {
                    scale = target;
                    scaleVelocity = 0f;
                    QualitySettings.shadowDistance = shadowDistancePerScale * target;
                }
                Place();
                room.Rescale(unit * scale);
            }
            // 座る間の倍率が既定と同じときは、立った同じフレームで戻り終わっている。
            if (HasSeated && scale == target && !seated && furniture.gameObject.activeSelf)
            {
                furniture.gameObject.SetActive(false);
                QualitySettings.shadowDistance = shadowDistancePerScale * standingScale;
            }
        }

        // 立っていた位置（世界の座標）。座っている間は ParentConstraint の At Rest の値で、Unity の文書のとおり local space
        // の値なので、ルートの親があれば親の座標から換算する（Item 64 の設計のレビューの失うもの 15）。
        (Vector3 position, Quaternion rotation) StandingPose()
        {
            IsSeated();
            if (seat == null || !seat.constraintActive) return (avatar.position, avatar.rotation);
            var position = seat.translationAtRest;
            var rotation = Quaternion.Euler(seat.rotationAtRest);
            var parent = avatar.parent;
            return parent == null ? (position, rotation) : (parent.TransformPoint(position), parent.rotation * rotation);
        }

        bool IsSeated()
        {
            if (seat == null && (avatar == null || !avatar.TryGetComponent(out seat))) return false;
            return seat.constraintActive && seat.weight >= 1f;
        }

        // いまの倍率で、モードの中ほどを箱の床の面の中ほどに重ねる。
        void Place()
        {
            manager.SRDViewSpaceScale = scale;
            // マネージャーは SRDViewSpaceScale を次の Update で自分の大きさに当てる。部屋の光と影は世界の座標で決めるので、
            // ここで先に同じ値を当てる。
            manager.transform.localScale = Vector3.one * scale;
            manager.transform.position = frame * feet - frame * (boxFloor * scale);
        }

        Vector3 TargetFeet() => seated ? (InLoop() ? seatedLoopFeet : seatedFeet) : arrangedSleeping ? sleepingFeet : standingFeet;

        float TargetScale() => seated ? (InLoop() ? seatedLoopScale : seatedScale) : arrangedSleeping ? sleepingScale : standingScale;

        // アバターが座る身振りの Loop にいて、Outro などへの遷移中でないか。AvatarSeat と同じく shortNameHash で読む。
        bool InLoop()
        {
            if (avatarAnimator == null || loopHashes.Length == 0) return false;
            var current = System.Array.IndexOf(loopHashes, avatarAnimator.GetCurrentAnimatorStateInfo(0).shortNameHash) >= 0;
            if (!avatarAnimator.IsInTransition(0)) return current;
            return current && System.Array.IndexOf(loopHashes, avatarAnimator.GetNextAnimatorStateInfo(0).shortNameHash) >= 0;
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
            var scale = Mathf.Max(size.x / box.x, size.y * (1f + Headroom) / box.y, size.z / box.z);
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
        public static (Bounds bounds, Bounds poseBounds, Vector3 center, Vector3 hands, Vector3 head, float headRadius, float footMin) MeasureSeated(GameObject avatarObject, Transform furniture, Transform seatPoint, IEnumerable<(string state, AnimationClip clip, int param)> motions, string[] poseStates = null)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var (position, rotation, rootMotion) = (root.position, root.rotation, animator.applyRootMotion);
            var points = new List<Vector3>();
            var posePoints = new List<Vector3>();
            var leftHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
            var rightHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
            var headBone = animator.GetBoneTransform(HumanBodyBones.Head);
            var handsSum = Vector3.zero;
            var headSum = Vector3.zero;
            var samples = 0;
            var headRadius = 0f;
            var feet = FootVertices(avatarObject, animator);
            var footMin = float.MaxValue;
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
                        footMin = Mathf.Min(footMin, FootMin(feet, furniture));
                        if (poseStates != null && !poseStates.Contains(state)) continue;
                        posePoints.Add(min);
                        posePoints.Add(max);
                        var head = furniture.InverseTransformPoint(headBone.position);
                        var top = local.Aggregate((a, b) => b.y > a.y ? b : a);
                        headRadius = Mathf.Max(headRadius, Vector3.Distance(head, top));
                        headSum += head;
                        handsSum += (furniture.InverseTransformPoint(leftHand.position) + furniture.InverseTransformPoint(rightHand.position)) / 2f;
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
            return (bounds, poseBounds, center, handsSum / samples, headSum / samples, headRadius, footMin);
        }

        // 足の頂点（Item 69、寝ている間の床）。ボーンの重みが最も大きい骨が、Humanoid の LeftFoot、RightFoot、LeftToes、
        // RightToes のどれかである頂点の番号を、SkinnedMeshRenderer ごとに返す。靴と、足の素肌が当たる。
        static List<(SkinnedMeshRenderer renderer, int[] indices)> FootVertices(GameObject avatarObject, Animator animator)
        {
            var footBones = new[] { HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.LeftToes, HumanBodyBones.RightToes }
                .Select(animator.GetBoneTransform).Where(b => b != null).ToHashSet();
            var result = new List<(SkinnedMeshRenderer, int[])>();
            foreach (var renderer in avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                if (renderer.sharedMesh == null) continue;
                var bones = renderer.bones;
                var weights = renderer.sharedMesh.boneWeights;
                var indices = Enumerable.Range(0, weights.Length).Where(i =>
                {
                    var w = weights[i];
                    var top = w.weight0 >= w.weight1 && w.weight0 >= w.weight2 && w.weight0 >= w.weight3 ? w.boneIndex0
                        : w.weight1 >= w.weight2 && w.weight1 >= w.weight3 ? w.boneIndex1
                        : w.weight2 >= w.weight3 ? w.boneIndex2 : w.boneIndex3;
                    return top < bones.Length && footBones.Contains(bones[top]);
                }).ToArray();
                if (indices.Length > 0) result.Add((renderer, indices));
            }
            return result;
        }

        // 足の頂点の、to の座標での最低の高さ。表示していない Renderer は数えない。
        static float FootMin(List<(SkinnedMeshRenderer renderer, int[] indices)> feet, Transform to)
        {
            var min = float.MaxValue;
            var mesh = new Mesh();
            try
            {
                foreach (var (renderer, indices) in feet)
                {
                    if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    renderer.BakeMesh(mesh, true);
                    var vertices = mesh.vertices;
                    var toWorld = renderer.transform.localToWorldMatrix;
                    foreach (var i in indices) min = Mathf.Min(min, to.InverseTransformPoint(toWorld.MultiplyPoint3x4(vertices[i])).y);
                }
                return min;
            }
            finally
            {
                DestroyImmediate(mesh);
            }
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
