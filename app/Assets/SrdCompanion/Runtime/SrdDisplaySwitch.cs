using SRD.Core;
using SRD.Utils;
using UnityEngine;
using UnityEngine.Events;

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

        // ELF-MN1 につないだら true、端末の画面に戻したら false を配る（端末の画面の UI が、アバターの領域を畳む）。
        public UnityEvent<bool> ConnectionChanged = new();

        int screenCullingMask;
        bool connecting;
        // Item 40: 接続に失敗した原因を確認するためのログ。SelectDevice の結果は、プラグインの外から読めない
        // （SRDMobileWindowController.SelectSRDisplay のローカル変数で、SRDCorePlugin は internal）ので、公開の API で読める値を出す。
        int attempts;
        float lastAttemptAt = -1;
        SRDApplicationContext.SRDErrorType? errorInAttempt;

        void Start()
        {
            screenCullingMask = screenCamera.cullingMask;
            manager.OnSRDManagerReadyEvent.AddListener(OnReady);
            Debug.Log($"[SRD] 起動時の Display.displays.Length: {Display.displays.Length}");
            // iOS の外部の画面が Unity に見えるのは、機器の台数の知らせより後になる（ビルド 339 では約 1 秒後）ので、
            // 画面が増えたときにも接続を試す。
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
            // プラグインは、Display.displays が 2 つ未満だと、ConnectAsync の中の SRDMobileWindowController.SelectSRDisplay で
            // ERROR_DEVICE_NOT_FOUND を出し、"Failed to activate SR Display window" と "Init failed" を LogError に出して
            // 必ず失敗する（ビルド 338 と 339 で、起動のたびに 1 回）。ELF-MN1 の画面が見えるまで呼ばない。
            if (Display.displays.Length < 2)
            {
                Debug.Log($"[SRD] ELF-MN1 の画面が見えるのを待っている（{trigger}、Display.displays.Length: {Display.displays.Length}）");
                return;
            }
            connecting = true;
            manager.gameObject.SetActive(true);
            attempts++;
            var startedAt = Time.realtimeSinceStartup;
            var sinceLast = lastAttemptAt < 0 ? "初回" : $"前回の試行から {startedAt - lastAttemptAt:F1} 秒";
            lastAttemptAt = startedAt;
            errorInAttempt = null;
            Debug.Log($"[SRD] 接続を始める（{trigger}、Display.displays.Length: {Display.displays.Length}、台数: {SRDApplicationContext.ConnectedDeviceCount}、"
                + $"試行 {attempts} 回目、{sinceLast}、起動から {startedAt:F1} 秒）");
            bool connected;
            try
            {
                connected = await manager.ConnectAsync();
            }
            catch (System.Exception e)
            {
                Debug.LogException(e);
                connected = false;
            }
            finally
            {
                connecting = false;
            }
            if (!connected)
            {
                Debug.LogError($"[SRD] ELF-MN1 の画面が見えているのに、つなげなかった（Display.displays.Length: {Display.displays.Length}）");
                // エラーの知らせが無いまま失敗したら、プラグインが「Unknown error has occurred.」などを LogWarning に出す
                // 経路（SelectDevice の結果が SUCCESS 以外）で、知らせが ERROR_NOT_ALLOW_USB_CONNECTION なら、SelectDevice は
                // 成功したが、5 秒待っても機器の状態が DEVICE_READY にならなかった経路である（SelectSRDisplay）。
                var runtime = manager.GetRuntimeVersion(out var runtimeVersion);
                Debug.Log($"[SRD] 接続の失敗の詳細: 試行 {attempts} 回目、ConnectAsync に {Time.realtimeSinceStartup - startedAt:F2} 秒、"
                    + $"台数: {SRDApplicationContext.ConnectedDeviceCount}、Display.displays.Length: {Display.displays.Length}、"
                    + $"この試行の間に知らされたエラー: {errorInAttempt?.ToString() ?? "なし"}、GetRuntimeVersion: {runtime}（{runtimeVersion}）");
                Release("接続できなかった");
                return;
            }
            Debug.Log($"[SRD] ConnectAsync の結果: True（IsConnectionActive: {manager.IsConnectionActive}）");
        }

        void OnReady()
        {
            // OnReady は ConnectAsync の中で、初期化を待ったあとに呼ばれる。その間に ELF-MN1 が抜けて Release したあとでも
            // 呼ばれるので、台数を見直す（プラグインの PortraitSRDManager.OnUpdate も、台数 0 で Disconnect する）。
            if (SRDApplicationContext.ConnectedDeviceCount == 0)
            {
                Release("接続の途中で機器がなくなった");
                return;
            }
            manager.GetRuntimeVersion(out var runtimeVersion);
            manager.GetDisplayVersion(out var displayVersion);
            Debug.Log($"[SRD] 接続した: runtime {runtimeVersion} display {displayVersion}");
            screenCamera.cullingMask = 0;
            ConnectionChanged.Invoke(true);
        }

        void OnError(SRDApplicationContext.SRDErrorType error)
        {
            Debug.LogError($"[SRD] ELF-MN1 のプラグインがエラーを知らせた: {error}");
            if (connecting) errorInAttempt = error;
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
            ConnectionChanged.Invoke(false);
        }
    }
}
