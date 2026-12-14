using System.Collections;
using ChatdollKit.Model;
using SRD.Core;
using SRD.Utils;
using UnityEngine;

namespace SrdCompanion
{
    // ELF-MN1 と端末の画面の表示を切り替える。つないでいる間は、ELF-MN1 に立体のアバターを出し、端末の画面の
    // カメラはアバターを描かない（会話の文字の表示だけが残る）。つながっていないときと、抜いたときは、端末の画面に
    // アバターを戻す。接続と切断は、Sony のモバイルのサンプル（Samples/Mobile/Shared/Scripts/AppController.cs）と
    // 同じく、SRDApplicationContext の機器の台数とエラーの知らせを受けて、ConnectAsync と Disconnect で行う。
    public sealed class SrdDisplaySwitch : MonoBehaviour
    {
        // シーンには無効にして置く。PortraitSRDisplayManager の 3 つのカメラは端末の画面（Display 0）に描く設定で、
        // マネージャーが有効だとつながっていなくても Main Camera の上に描くため。
        [SerializeField] PortraitSRDManager manager;
        [SerializeField] Camera screenCamera;
        [SerializeField] ModelController modelController;

        int screenCullingMask;
        bool connecting;
        // アバターがこれまでに占めた範囲（Presence の向きの座標で、世界の大きさ）。待機アニメーションや髪の揺れで
        // 広がるたびに合わせ直すので、縮めない。
        bool watching;
        Vector3 seenMin;
        Vector3 seenMax;
        bool fitting;
        int fitCount;
        bool logPending;
        float lastLog;

        void Start()
        {
            screenCullingMask = screenCamera.cullingMask;
            manager.OnSRDManagerReadyEvent.AddListener(OnReady);
            Debug.Log($"[SRD] 起動時の Display.displays.Length: {Display.displays.Length}");
            // プラグインは、Display.displays が 2 つ以上でないと接続に失敗する（SRDMobileWindowController.SelectSRDisplay）。
            // iOS の外部の画面が Unity に見えるのが機器の台数の知らせより後になることがあるので、画面が増減したときにも
            // 接続し直す（ビルド 336 では、起動の 1 秒後に 1 回だけ試して失敗していた）。
            Display.onDisplaysUpdated += OnDisplaysUpdated;
            // 登録したときに、いまの台数で一度呼ばれる。
            SRDApplicationContext.AddDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.AddSRDErrorOccurredEventListener(OnError);
        }

        void OnDestroy()
        {
            Display.onDisplaysUpdated -= OnDisplaysUpdated;
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.RemoveSRDErrorOccurredEventListener(OnError);
        }

        void OnDisplaysUpdated()
        {
            Debug.Log($"[SRD] Display.displays.Length が変わった: {Display.displays.Length}");
            TryConnect("画面の増減");
        }

        void Update()
        {
            if (!manager.IsConnectionActive || modelController.AvatarModel == null || manager.DisplayEdges == null) return;
            if (!watching)
            {
                Watch(modelController.AvatarModel);
                return;
            }
            if (!fitting && Accumulate(modelController.AvatarModel)) StartCoroutine(Fit());
            if (logPending && Time.unscaledTime - lastLog >= 1f) LogFit();
        }

        void OnDeviceCount(uint count)
        {
            Debug.Log($"[SRD] 機器の台数: {count}（Display.displays.Length: {Display.displays.Length}）");
            if (count == 0)
            {
                Release("機器がなくなった");
                return;
            }
            TryConnect("機器の台数");
        }

        async void TryConnect(string trigger)
        {
            if (SRDApplicationContext.ConnectedDeviceCount == 0 || manager.IsConnectionActive || connecting) return;
            connecting = true;
            manager.gameObject.SetActive(true);
            Debug.Log($"[SRD] 接続を始める（{trigger}、Display.displays.Length: {Display.displays.Length}、台数: {SRDApplicationContext.ConnectedDeviceCount}）");
            var connected = await manager.ConnectAsync();
            connecting = false;
            Debug.Log($"[SRD] ConnectAsync の結果: {connected}");
            if (!connected)
            {
                Release("接続できなかった");
            }
        }

        void OnReady()
        {
            manager.GetRuntimeVersion(out var runtimeVersion);
            manager.GetDisplayVersion(out var displayVersion);
            Debug.Log($"[SRD] 接続した: runtime {runtimeVersion} display {displayVersion}");
            screenCamera.cullingMask = 0;
            watching = false;
        }

        void OnError(SRDApplicationContext.SRDErrorType error)
        {
            Debug.LogError($"[SRD] {error}");
            if (error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_LOST
                || error == SRDApplicationContext.SRDErrorType.ERROR_CONNECTION_LOST
                || error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
            {
                Release(error.ToString());
            }
        }

        void Release(string reason)
        {
            if (manager.IsConnectionActive) manager.Disconnect();
            if (manager.gameObject.activeSelf)
            {
                manager.gameObject.SetActive(false);
                Debug.Log($"[SRD] 端末の画面に戻した: {reason}");
            }
            screenCamera.cullingMask = screenCullingMask;
            watching = false;
        }

        // Sony の文書（Spatial Clipping）の "Basically you should arrange the objects so that they do not come out of
        // the Spatial Reality Display View Space." に従い、アバター全体を、プラグインの Gizmo が青い箱で描く
        // View Space に収める。箱の手前の面より手前に出た所は Spatial Clipping で切られ、断面が見える（ビルド 338）。
        // 余裕の取り方は Sony の文書に無いので、収まることだけを条件にする。
        void Watch(GameObject avatar)
        {
            // プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、UniVRM 0.x のアバターは +Z を向くので、
            // マネージャーを Y 軸で 180 度回す。
            manager.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            // 既定の SkinnedMeshRenderer の範囲は読み込んだときに決まった値のままなので、動いた姿勢の範囲を
            // 毎フレーム計算させる（Unity の Renderer.localBounds の文書）。
            foreach (var skinned in avatar.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                skinned.updateWhenOffscreen = true;
            }
            seenMin = Vector3.positiveInfinity;
            seenMax = Vector3.negativeInfinity;
            fitCount = 0;
            watching = true;
        }

        // いまのフレームのアバターの範囲を、これまでの範囲に足す。広がったら true。
        bool Accumulate(GameObject avatar)
        {
            var toPresence = Quaternion.Inverse(manager.Presence.rotation);
            var grew = false;
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>())
            {
                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var b = renderer.bounds;
                for (var i = 0; i < 8; i++)
                {
                    var corner = toPresence * new Vector3(
                        (i & 1) == 0 ? b.min.x : b.max.x,
                        (i & 2) == 0 ? b.min.y : b.max.y,
                        (i & 4) == 0 ? b.min.z : b.max.z);
                    var min = Vector3.Min(seenMin, corner);
                    var max = Vector3.Max(seenMax, corner);
                    grew |= min != seenMin || max != seenMax;
                    seenMin = min;
                    seenMax = max;
                }
            }
            return grew;
        }

        // View Space の箱（Presence の中の座標）。DisplayEdges の 4 隅は Presence の子で、手前の下の辺と奥の上の辺なので、
        // それを囲む箱が Gizmo の箱になる。
        (Vector3 min, Vector3 max) ViewSpaceBox()
        {
            var edges = manager.DisplayEdges;
            var corners = new[] { edges.LeftUp, edges.LeftBottom, edges.RightUp, edges.RightBottom };
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            foreach (var corner in corners)
            {
                min = Vector3.Min(min, corner.localPosition);
                max = Vector3.Max(max, corner.localPosition);
            }
            return (min, max);
        }

        IEnumerator Fit()
        {
            fitting = true;
            var (boxMin, boxMax) = ViewSpaceBox();
            // SRDViewSpaceScale が 1 のときの、箱の世界での大きさ（Presence はマネージャーの大きさと機器ごとの倍率を持つ）。
            var unit = manager.Presence.lossyScale.x / manager.SRDViewSpaceScale;
            var box = (boxMax - boxMin) * unit;
            var size = seenMax - seenMin;
            manager.SRDViewSpaceScale = Mathf.Max(size.x / box.x, size.y / box.y, size.z / box.z);
            // マネージャーは自分の Update で SRDViewSpaceScale を transform の大きさに当てる。
            yield return null;
            var boxCenter = manager.Presence.TransformPoint((boxMin + boxMax) / 2f);
            var avatarCenter = manager.Presence.rotation * ((seenMin + seenMax) / 2f);
            manager.transform.position += avatarCenter - boxCenter;
            fitCount++;
            logPending = true;
            fitting = false;
        }

        // 広がるたびに合わせ直すので、ログは 1 秒に 1 回までにまとめる。
        void LogFit()
        {
            logPending = false;
            lastLog = Time.unscaledTime;
            var (boxMin, boxMax) = ViewSpaceBox();
            var toPresence = Quaternion.Inverse(manager.Presence.rotation);
            var worldMin = toPresence * manager.Presence.TransformPoint(boxMin);
            var worldMax = toPresence * manager.Presence.TransformPoint(boxMax);
            var lower = Vector3.Min(worldMin, worldMax);
            var upper = Vector3.Max(worldMin, worldMax);
            var inside = Inside(lower.x, seenMin.x) && Inside(lower.y, seenMin.y) && Inside(lower.z, seenMin.z)
                && Inside(seenMax.x, upper.x) && Inside(seenMax.y, upper.y) && Inside(seenMax.z, upper.z);
            Debug.Log($"[SRD] 表示の空間: {upper - lower:F3}（SRDViewSpaceScale {manager.SRDViewSpaceScale:F2}、"
                + $"箱 {(boxMax - boxMin):F4}）、アバターの範囲: {seenMax - seenMin:F3}、収まっている: {inside}（合わせた回数 {fitCount}）");
        }

        static bool Inside(float low, float high) => low <= high || Mathf.Approximately(low, high);
    }
}
