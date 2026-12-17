using System.Collections.Generic;
using System.Linq;
using SRD.Core;
using UnityEngine;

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
    // 範囲はビルドのときに SceneBuilder が数えて extent に入れ、つながるたびに同じ大きさと位置を当てる。表示の途中では
    // 変えない。実行時に数えると、iPad で 6.7 秒、画面が止まった（ビルド 341）。
    public sealed class SrdViewSpaceFit : MonoBehaviour
    {
        const float Headroom = 0.1f;

        [SerializeField] PortraitSRDManager manager;

        // アバターのルートの座標での、待機アニメーションの 1 周の範囲。
        [SerializeField] Bounds extent;

        // extent のうち、部屋の家具の高さより下の頂点だけの範囲。家具をアバターと重ならない場所に置くために使う。
        [SerializeField] Bounds lowExtent;

        // ELF-MN1 の中の部屋（奥と左右の壁と床）。SceneBuilder が Presence の子に置く。マネージャーの子なので、
        // SRDViewSpaceScale とマネージャーの位置にはそのまま付いてくる。マネージャーごと、つないでいる間だけ有効になる。
        [SerializeField] RoomFaces room;

        Transform avatar;
        // 部屋のために書き換える前の影の設定。品質の設定は全体に効くので、切断で戻し、端末の画面のアバターの影を、
        // 一度つないだかどうかで変えない。
        (ShadowQuality shadows, ShadowResolution resolution, int cascades, float distance)? screenShadows;

        void Start()
        {
            manager.OnSRDManagerReadyEvent.AddListener(Apply);
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。
        public void OnDisplayConnectionChanged(bool connected)
        {
            if (connected || screenShadows is not { } saved) return;
            QualitySettings.shadows = saved.shadows;
            QualitySettings.shadowResolution = saved.resolution;
            QualitySettings.shadowCascades = saved.cascades;
            QualitySettings.shadowDistance = saved.distance;
            screenShadows = null;
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
            if (manager.IsConnectionActive) Apply();
        }

        void Apply()
        {
            // 同じ OnSRDManagerReadyEvent で先に SrdDisplaySwitch.OnReady が切断していたら、部屋の影の設定を当てない。
            if (avatar == null || !manager.IsConnectionActive) return;
            var (boxMin, boxMax) = ViewSpaceBox();
            Arrange(manager.Presence, boxMin, boxMax, new SRDCameras(manager).WatcherCameraObject.transform);
        }

        // presence と箱は、接続中は PortraitSRDManager が作ったもの。エディタでは接続できないので、部屋のスクリーンショットを
        // 取得する一時的なスクリプトが、プレハブの Presence と機器の寸法（SRDSettings の PanelSize と PanelTilt）で呼ぶ。
        public void Arrange(Transform presence, Vector3 boxMin, Vector3 boxMax, Transform watcher)
        {
            // プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、UniVRM 0.x のアバターは +Z を向くので、
            // マネージャーを Y 軸で 180 度回す。
            manager.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            // Presence はマネージャーの子で、位置は 0、向きと大きさは機器ごとの補正（PortraitSRDManager.OnSessionReady）。
            var rotation = manager.transform.rotation * presence.localRotation;
            var unit = presence.localScale.x;
            var (min, max) = InFrame(rotation, Corners(extent).Select(avatar.TransformPoint));
            var size = max - min;
            var box = (boxMax - boxMin) * unit;
            var scale = Mathf.Max(size.x / box.x, size.y * (1f + Headroom) / box.y, size.z / box.z);
            manager.SRDViewSpaceScale = scale;
            // マネージャーは SRDViewSpaceScale を次の Update で自分の大きさに当てる。部屋の光と影は世界の座標で決めるので、
            // ここで先に同じ値を当てる。
            manager.transform.localScale = Vector3.one * scale;
            // アバターの足元の中ほどを、箱の床の面の中ほどに重ねる。
            var feet = new Vector3((min.x + max.x) / 2f, min.y, (min.z + max.z) / 2f);
            var floor = new Vector3((boxMin.x + boxMax.x) / 2f, boxMin.y, (boxMin.z + boxMax.z) / 2f);
            manager.transform.position = rotation * feet - rotation * (floor * unit * scale);
            room.Fit(watcher, boxMin, boxMax, unit * scale);
            var furnitureScale = PlaceFurniture(presence, boxMin, boxMax);
            screenShadows ??= (QualitySettings.shadows, QualitySettings.shadowResolution, QualitySettings.shadowCascades, QualitySettings.shadowDistance);
            FitShadows(presence, watcher, boxMin, boxMax, ShadowResolution.High);
            Debug.Log($"[SRD] 表示の空間に合わせた: 箱 {box * scale:F3} m（SRDViewSpaceScale {scale:F2}、Presence の中の箱 {boxMax - boxMin:F4}）、"
                + $"アバターの範囲 {size:F3} m（ビルド時に数えた範囲 {extent.size:F3} m）、家具の縮尺 {furnitureScale:F2}");
        }

        // 家具は、アバターの大きさと位置を変えずに、箱の中でアバターが使わない場所に収める。ELF-MN1 の箱は、アバターの
        // 大きさで幅 0.9 m、奥行 0.8 m 前後しかなく、実寸の机（奥行 0.5 m）と身振りの範囲（幅 0.7 m）は並ばない。
        // 家具を含めて箱を合わせると、アバターが小さくなった（SRDViewSpaceScale 13.6 から 24.7、Item 62）。
        // 家具の根は、アバターの +X（右手、見る人から見て左）の壁に家具の +X の端を付け、奥行の中ほどに置く。
        // 家具の高さより下でアバターが占める範囲（lowExtent）に重ならない幅に収まるよう、家具を一様に縮める。
        // Presence の回転は、機器と SRD プラグインの既定の傾きの差だけで、ELF-MN1 では 0 なので、箱の範囲を
        // アバターのルートの座標の軸に合わせて扱う。
        float PlaceFurniture(Transform presence, Vector3 boxMin, Vector3 boxMax)
        {
            var furniture = room.Furniture;
            if (furniture == null) return 0f;
            var (inMin, inMax) = MinMax(Corners(new Bounds((boxMin + boxMax) / 2f, boxMax - boxMin))
                .Select(corner => avatar.InverseTransformPoint(presence.TransformPoint(corner))));
            var own = FurnitureBounds(furniture);
            var free = inMax.x - lowExtent.max.x;
            var scale = Mathf.Min(1f, free / own.size.x, (inMax.z - inMin.z) / own.size.z, (inMax.y - inMin.y) / own.size.y);
            // 身振りの範囲が壁まで届くアバターでは、置ける場所が無いので出さない。
            furniture.gameObject.SetActive(scale > 0f);
            if (scale <= 0f) return 0f;
            var root = new Vector3(inMax.x - own.max.x * scale, inMin.y - own.min.y * scale, (inMin.z + inMax.z) / 2f - own.center.z * scale);
            furniture.SetPositionAndRotation(avatar.TransformPoint(root), avatar.rotation);
            furniture.localScale = Vector3.one * (scale / furniture.parent.lossyScale.x);
            return scale;
        }

        // 家具の根を基準にした座標で、家具のメッシュが占める範囲。根の大きさ（接続のたびに変わる）に左右されないよう、メッシュの範囲を
        // 根からの相対の行列で変換する。
        public static Bounds FurnitureBounds(Transform furniture)
        {
            var toRoot = furniture.worldToLocalMatrix;
            var points = furniture.GetComponentsInChildren<MeshFilter>()
                .SelectMany(filter => Corners(filter.sharedMesh.bounds).Select(corner => (toRoot * filter.transform.localToWorldMatrix).MultiplyPoint3x4(corner)));
            var (min, max) = MinMax(points);
            var bounds = new Bounds();
            bounds.SetMinMax(min, max);
            return bounds;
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
        // ビルドのときに SceneBuilder が呼ぶ。
        // belowHeight より下（アバターのルートの座標）の頂点だけの範囲も、同じ 1 周で数えて below に返す。
        public static Bounds MeasureAnimation(GameObject avatarObject, string label, float belowHeight, out Bounds below)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var points = new List<Vector3>();
            var lowPoints = new List<Vector3>();
            animator.enabled = false;
            try
            {
                // 同じクリップが待機と身振りの両方に使われていても、1 回だけ数える。
                foreach (var clip in animator.runtimeAnimatorController.animationClips.Distinct())
                {
                    var clipPoints = new List<Vector3>();
                    var frames = Mathf.CeilToInt(clip.length * clip.frameRate);
                    for (var frame = 0; frame <= frames; frame++)
                    {
                        clip.SampleAnimation(avatarObject, Mathf.Min(frame / clip.frameRate, clip.length));
                        var vertices = BakedVertices(avatarObject).Select(root.InverseTransformPoint).ToList();
                        var (min, max) = MinMax(vertices);
                        clipPoints.Add(min);
                        clipPoints.Add(max);
                        var low = vertices.Where(v => v.y < belowHeight).ToList();
                        if (low.Count > 0)
                        {
                            var (lowMin, lowMax) = MinMax(low);
                            lowPoints.Add(lowMin);
                            lowPoints.Add(lowMax);
                        }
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
            below = new Bounds();
            if (lowPoints.Count > 0)
            {
                var (lowLower, lowUpper) = MinMax(lowPoints);
                below.SetMinMax(lowLower, lowUpper);
            }
            return bounds;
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
