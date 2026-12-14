using System.Diagnostics;
using SRD.Core;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // ELF-MN1 に出すアバターの全体を、Sony の文書（Spatial Clipping）の "Basically you should arrange the objects so that
    // they do not come out of the Spatial Reality Display View Space." のとおり、プラグインの Gizmo が描く View Space の
    // 箱に収める。手段は Sony の「Spatial Reality Display View Space Scaling」の、SRDViewSpaceScale による View Space の
    // 大きさの調整である。箱の手前の面より手前に出た所は Spatial Clipping で切られ、断面が見える（ビルド 338）。
    // 余白の取り方は Sony の文書に無いので、動く範囲を先に全部数えて、収まることだけを条件にする。
    // アバターを読み込んだときに 1 回だけ範囲を数え、つながるたびに同じ大きさと位置を当てる。表示の途中では変えない。
    public sealed class SrdViewSpaceFit : MonoBehaviour
    {
        [SerializeField] PortraitSRDManager manager;

        Transform avatar;
        // アバターのルートの座標での、待機アニメーションの 1 周を通した範囲。
        Bounds extent;

        void Start()
        {
            manager.OnSRDManagerReadyEvent.AddListener(Apply);
        }

        public void Fit(GameObject avatarObject)
        {
            avatar = avatarObject.transform;
            var watch = Stopwatch.StartNew();
            extent = MeasureExtent(avatarObject);
            Debug.Log($"[SRD] アバターの範囲を数えた: {extent.size:F3} m（{watch.ElapsedMilliseconds} ms）");
            if (manager.IsConnectionActive) Apply();
        }

        // Animator を止めて、Animator の全部のクリップを、クリップ自身のフレームごとに AnimationClip.SampleAnimation で
        // 姿勢にし、SkinnedMeshRenderer.BakeMesh の頂点で範囲を取る。Renderer.bounds は、SkinnedMeshRenderer では
        // 読み込んだときの値のままなので使わない（Unity の Renderer.localBounds の文書）。揺れもの（SpringBone）は
        // アニメーションではないので含まない。
        static Bounds MeasureExtent(GameObject avatarObject)
        {
            var animator = avatarObject.GetComponent<Animator>();
            var root = avatarObject.transform;
            var renderers = avatarObject.GetComponentsInChildren<SkinnedMeshRenderer>();
            var mesh = new Mesh();
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            animator.enabled = false;
            try
            {
                foreach (var clip in animator.runtimeAnimatorController.animationClips)
                {
                    var frames = Mathf.CeilToInt(clip.length * clip.frameRate);
                    for (var frame = 0; frame <= frames; frame++)
                    {
                        clip.SampleAnimation(avatarObject, Mathf.Min(frame / clip.frameRate, clip.length));
                        foreach (var renderer in renderers)
                        {
                            // AvatarProfile が隠したもの（ツノや羽）は数えない。
                            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                            renderer.BakeMesh(mesh, true);
                            var toRoot = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                            foreach (var vertex in mesh.vertices)
                            {
                                var p = toRoot.MultiplyPoint3x4(vertex);
                                min = Vector3.Min(min, p);
                                max = Vector3.Max(max, p);
                            }
                        }
                    }
                }
            }
            finally
            {
                animator.enabled = true;
                Destroy(mesh);
            }
            var bounds = new Bounds();
            bounds.SetMinMax(min, max);
            return bounds;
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
            var toPresence = Quaternion.Inverse(rotation);
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    (i & 1) == 0 ? extent.min.x : extent.max.x,
                    (i & 2) == 0 ? extent.min.y : extent.max.y,
                    (i & 4) == 0 ? extent.min.z : extent.max.z);
                var p = toPresence * avatar.TransformPoint(corner);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            var size = max - min;
            var box = (boxMax - boxMin) * unit;
            var scale = Mathf.Max(size.x / box.x, size.y / box.y, size.z / box.z);
            manager.SRDViewSpaceScale = scale;
            manager.transform.position = rotation * ((min + max) / 2f) - rotation * ((boxMin + boxMax) / 2f * unit * scale);
            var fitted = box * scale;
            var inside = Inside(size.x, fitted.x) && Inside(size.y, fitted.y) && Inside(size.z, fitted.z);
            Debug.Log($"[SRD] 表示の空間: {fitted:F3} m（SRDViewSpaceScale {scale:F2}、箱 {boxMax - boxMin:F4}）、"
                + $"アバターの範囲: {size:F3} m、収まっている: {inside}");
        }

        // View Space の箱（Presence の中の座標）。DisplayEdges の 4 隅は Presence の子で、手前の下の辺と奥の上の辺なので、
        // それを囲む箱が Gizmo の箱になる。4 隅は OnSRDManagerReadyEvent の前に、機器の寸法で置かれる。
        (Vector3 min, Vector3 max) ViewSpaceBox()
        {
            var edges = manager.DisplayEdges;
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            foreach (var corner in new[] { edges.LeftUp, edges.LeftBottom, edges.RightUp, edges.RightBottom })
            {
                min = Vector3.Min(min, corner.localPosition);
                max = Vector3.Max(max, corner.localPosition);
            }
            return (min, max);
        }

        static bool Inside(float size, float box) => size <= box || Mathf.Approximately(size, box);
    }
}
