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
    // 余白の取り方は Sony の文書に無いので、待機アニメーションの 1 周の範囲が収まることだけを条件にする。
    // 揺れもの（SpringBone）と LookAtIK が回す分は、設定値から上限を導くと物理的に起きない向きまで含んで数倍に
    // なり、使えなかった（手元の IMERIS で、待機アニメーションの範囲 (0.39, 1.45, 0.37) m に対して (2.36, 2.79, 2.06) m）。
    // その分は、接続中に実際の頂点と箱を比べるログ（Check）で、実機で測ってから決める。
    // 範囲はビルドのときに SceneBuilder が数えて extent に入れ、つながるたびに同じ大きさと位置を当てる。表示の途中では
    // 変えない。実行時に数えると、iPad で 6.7 秒、画面が止まった（ビルド 341）。
    public sealed class SrdViewSpaceFit : MonoBehaviour
    {
        // 読み込み時の見積もりが実機で足りているかを確認する間だけ、接続中にこの間隔で実際の範囲と箱を比べる。
        const float CheckInterval = 5f;

        [SerializeField] PortraitSRDManager manager;

        // アバターのルートの座標での、待機アニメーションの 1 周の範囲。
        [SerializeField] Bounds extent;

        Transform avatar;

        void Start()
        {
            manager.OnSRDManagerReadyEvent.AddListener(Apply);
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
            if (manager.IsConnectionActive) Apply();
        }

        void Apply()
        {
            if (avatar == null) return;
            // プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、UniVRM 0.x のアバターは +Z を向くので、
            // マネージャーを Y 軸で 180 度回す。
            manager.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            var presence = manager.Presence;
            var (boxMin, boxMax) = ViewSpaceBox();
            // Presence はマネージャーの子で、位置は 0、向きと大きさは機器ごとの補正（PortraitSRDManager.OnSessionReady）。
            var rotation = manager.transform.rotation * presence.localRotation;
            var unit = presence.localScale.x;
            var (min, max) = InFrame(rotation, Corners(extent).Select(avatar.TransformPoint));
            var size = max - min;
            var box = (boxMax - boxMin) * unit;
            var scale = Mathf.Max(size.x / box.x, size.y / box.y, size.z / box.z);
            manager.SRDViewSpaceScale = scale;
            manager.transform.position = rotation * ((min + max) / 2f) - rotation * ((boxMin + boxMax) / 2f * unit * scale);
            Debug.Log($"[SRD] 表示の空間に合わせた: 箱 {box * scale:F3} m（SRDViewSpaceScale {scale:F2}、Presence の中の箱 {boxMax - boxMin:F4}）、"
                + $"アバターの範囲 {size:F3} m（ビルド時に数えた範囲 {extent.size:F3} m）");
            CancelInvoke(nameof(Check));
            InvokeRepeating(nameof(Check), CheckInterval, CheckInterval);
        }

        // いまの姿勢（揺れものと LookAtIK を当てた後）の頂点を、いまの View Space の箱と比べる。Update の中で呼ばれ、
        // そのときの骨は前のフレームの LateUpdate までを当てた姿勢である。
        void Check()
        {
            if (!manager.IsConnectionActive || avatar == null)
            {
                CancelInvoke(nameof(Check));
                return;
            }
            var presence = manager.Presence;
            var rotation = presence.rotation;
            var (boxMin, boxMax) = ViewSpaceBox();
            var (lower, upper) = InFrame(rotation, new[] { presence.TransformPoint(boxMin), presence.TransformPoint(boxMax) });
            var (min, max) = InFrame(rotation, BakedVertices(avatar.gameObject));
            var outside = Vector3.Max(Vector3.Max(lower - min, max - upper), Vector3.zero);
            // はみ出しはミリより小さいことがある（ビルド 341 で、収まっていないのに 3 桁では 0.000 と出た）。
            Debug.Log($"[SRD] 確認: 収まっている: {outside == Vector3.zero}、はみ出し {outside * 1000f:F2} mm、"
                + $"アバター {max - min:F3} m、箱 {upper - lower:F3} m");
        }

        // View Space の箱（Presence の中の座標）。DisplayEdges の 4 隅は Presence の子で、手前の下の辺と奥の上の辺なので、
        // それを囲む箱が Gizmo の箱になる。4 隅は OnSRDManagerReadyEvent の前に、機器の寸法で置かれる。
        (Vector3 min, Vector3 max) ViewSpaceBox()
        {
            var edges = manager.DisplayEdges;
            return MinMax(new[] { edges.LeftUp, edges.LeftBottom, edges.RightUp, edges.RightBottom }.Select(t => t.localPosition));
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
        // Renderer.localBounds の文書）。手元の試験で、SampleAnimation は Humanoid の待機のクリップでも姿勢を動かし、
        // 手の動く幅が、Animator で 1 周動かしたときと同じだった。
        // ビルドのときに SceneBuilder が呼ぶ。
        public static Bounds MeasureAnimation(GameObject avatarObject)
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
                    Debug.Log($"[SRD] クリップの範囲: {clip.name} {clipMax - clipMin:F3} m（最小 {clipMin:F3}、最大 {clipMax:F3}）");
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
