using UnityEngine;

namespace SrdCompanion
{
    // 寝るアクティビティ（Item 69、Item 74）の間の、端末の画面の部屋。いつ寝るかは AvatarRoutine が、横になっている間かは
    // AvatarActivity が決める。ELF-MN1 では、SrdViewSpaceFit が、寝ている範囲を箱（部屋）に収める倍率にする。端末の画面でも、
    // Skybox の空中に横たわらないよう、同じ部屋（Room.prefab）を同じ計算で置き、ELF-MN1 の見る人の既定の位置から箱を収める
    // （ELF-MN1 と同じ構図。見た目のレビューで、ELF-MN1 の構図は成り立つとされ、端末の画面の空中の構図は不合格だった）。
    // 箱の寸法と見る人の位置は、接続していない間はプラグインから得られないので、SceneBuilder がビルドのときに、Sony の
    // プラグインの Portrait の既定の寸法（SRDSettings の DefaultBodyBoundsList）と、PortraitSRDisplayManager のプレハブの
    // WatcherAnchor から読んで渡す。
    // ルートは回さない。回すと、AvatarLookAt の Final IK の LookAtController（maxRootAngle の既定値 45 度）が、見る人との角度が
    // 45 度に収まるまでルートを戻した（Item 69 のログ）。
    public sealed class AvatarSleep : MonoBehaviour
    {
        [SerializeField] AvatarActivity activity;
        // IMERIS.json に groundAtFeet のアクティビティがあるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSleep;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] CameraFraming framing;
        [SerializeField] Camera screenCamera;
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
        bool ready;
        bool lying;
        bool connected;
        bool onScreen;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (!hasSleep) return;
            avatarRoot = avatar.transform;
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
            // 寝るアクティビティの Intro、Loop、Outro の間を、横になっている間とする。Outro から立つ状態への遷移の間も含む
            // （AvatarActivity）。その間はまだ床の上にいるので、遷移の始まりで立っている構図に戻すと、端末の画面にアバターが
            // 映らなかった（Item 69 のレビュー）。
            var nowLying = activity.Current.groundAtFeet;
            if (nowLying != lying)
            {
                lying = nowLying;
                Debug.Log($"[AvatarSleep] 横になっている: {lying}");
                // 抱き枕は家具の Furniture の子ではないので、SrdViewSpaceFit と AvatarSeat が家具に当てる環境光が届かない。
                // その時に使っている部屋から、床と同じ環境光を当てる。
                if (lying && sleepProp != null) (connected ? fit.Room : screenRoom).LightFurniture(sleepProp);
            }
            var wantOnScreen = lying && !connected;
            if (wantOnScreen && !onScreen)
            {
                EnterScreen();
                onScreen = true;
            }
            else if (!wantOnScreen && onScreen)
            {
                screenPresence.gameObject.SetActive(false);
                framing.Restore();
                onScreen = false;
            }
        }

        // SrdViewSpaceFit.Arrange と同じく、PortraitSRDManager の向き（Y 軸で 180 度）で、寝ている範囲の足元を箱の床の中ほどに重ね、
        // 箱に収まる倍率にする。カメラは見る人の位置に置き、縦は、奥の壁の上端から手前の床の端までが画面に収まる画角にする
        // （箱には天井が無いので、手前の上の角まで収めると、奥の壁の上に Skybox が出た）。
        // 端末の画面は ELF-MN1 の箱の面より縦長で、箱の左右が画面の外になる。寝ている範囲は箱の幅いっぱいに収まるので、そのままでは
        // 足が画面の端で切れた。画面に入る箱の幅の割合だけ箱を狭めたものとして、倍率を求め直す。部屋も見る人も screenPresence の
        // 子で一緒に拡大縮小するので、角度（割合）は倍率に依存しない。
        void EnterScreen()
        {
            var visible = Place(boxMax - boxMin);
            var box = boxMax - boxMin;
            Place(new Vector3(box.x * visible, box.y, box.z));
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
            screenRoom.Fit(screenWatcher, boxMin, boxMax, scale, scale);
            return scale;
        }

        // box の大きさの箱に寝ている範囲を収める倍率で部屋を置き、カメラを合わせる。画面に入る箱の幅の割合を返す。
        float Place(Vector3 box)
        {
            var scale = PlaceScreenRoom(screenPresence, screenRoom, screenWatcher, boxMin, boxMax, box, sleepExtent, avatarRoot.localToWorldMatrix, sleepGround);

            var position = screenWatcher.position;
            var backTop = screenPresence.TransformPoint(new Vector3((boxMin.x + boxMax.x) / 2f, boxMax.y, boxMax.z));
            var frontFloor = screenPresence.TransformPoint(new Vector3((boxMin.x + boxMax.x) / 2f, boxMin.y, boxMin.z));
            // 2 点の方向の、ちょうど中ほどを向けると、両方が画面の上端と下端に来る。
            var forward = ((backTop - position).normalized + (frontFloor - position).normalized).normalized;
            var rotation = Quaternion.LookRotation(forward);
            var half = Vector3.Angle(forward, backTop - position);
            screenCamera.transform.SetPositionAndRotation(position, rotation);
            screenCamera.fieldOfView = half * 2f;

            // 箱の中ほどの奥行きで、箱の右の端までの横の角度と、画面の横の半分の角度を比べる。
            var center = screenPresence.TransformPoint((boxMin + boxMax) / 2f);
            var edge = screenPresence.TransformPoint(new Vector3(boxMax.x, (boxMin.y + boxMax.y) / 2f, (boxMin.z + boxMax.z) / 2f));
            var toCenter = Quaternion.Inverse(rotation) * (center - position);
            var toEdge = Quaternion.Inverse(rotation) * (edge - position);
            var boxHalf = Mathf.Abs(toEdge.x / toEdge.z - toCenter.x / toCenter.z);
            var screenHalf = Mathf.Tan(half * Mathf.Deg2Rad) * screenCamera.aspect;
            var visible = Mathf.Min(1f, screenHalf / boxHalf);
            Debug.Log($"[AvatarSleep] 端末の画面の部屋: 倍率 {scale:F2}、カメラ {position:F3}、縦の画角 {half * 2f:F1} 度、画面に入る箱の幅 {visible:F3}");
            return visible;
        }
    }
}
