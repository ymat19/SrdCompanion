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
        bool fitted;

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
            // つないだ時点でアバターがまだ読み込まれていなければ、読み込まれてから合わせる。
            if (manager.IsConnectionActive && !fitted && modelController.AvatarModel != null)
            {
                fitted = true;
                StartCoroutine(Fit(modelController.AvatarModel.GetComponent<Animator>()));
            }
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
            fitted = false;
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
            fitted = false;
        }

        // SRD の表示の体積に、端末の画面と同じ構図（CameraFraming: 頭の上から腰まで）が収まるように、マネージャーの
        // 向き、SRDViewSpaceScale、位置を決める。プレハブでは見る人（WatcherAnchor）が -Z の側から +Z を見ていて、
        // UniVRM 0.x のアバターは +Z を向くので、マネージャーを Y 軸で 180 度回す。
        IEnumerator Fit(Animator avatar)
        {
            var (center, height) = CameraFraming.FrameBounds(avatar);
            manager.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            yield return null;
            var edges = manager.DisplayEdges;
            var displayHeight = Vector3.Distance(edges.LeftUp.position, edges.LeftBottom.position) / manager.SRDViewSpaceScale;
            manager.SRDViewSpaceScale = height / displayHeight;
            yield return null;
            manager.transform.position += center - edges.CenterPosition;
            Debug.Log($"[SRD] 表示の体積を合わせた: SRDViewSpaceScale {manager.SRDViewSpaceScale:F2} 表示の高さ {displayHeight:F3} m");
        }
    }
}
