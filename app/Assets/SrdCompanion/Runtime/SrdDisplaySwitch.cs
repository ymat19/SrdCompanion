using System;
using System.Runtime.InteropServices;
using System.Threading;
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

        // ELF-MN1 につないだら true、端末の画面に戻したら false を通知する（端末の画面の UI が、アバターの領域を畳む）。
        public UnityEvent<bool> ConnectionChanged = new();

        int screenCullingMask;
        bool connecting;
        // Item 40: 接続に失敗した原因を確認するためのログ。SelectDevice の結果は、プラグインの外から読めない
        // （SRDMobileWindowController.SelectSRDisplay のローカル変数で、SRDCorePlugin は internal）ので、公開の API で読める値を出す。
        int attempts;
        float lastAttemptAt = -1;
        SRDApplicationContext.SRDErrorType? errorInAttempt;
        // ネイティブは、この起動で接続したことがある（g_active_display_mode が空でない）と、8 の判定をしない。
        // その状態はアプリから読めないので、代わりに OnReady の回数を出す。
        int connections;
        // Item 40: 失敗のあとのリトライ。ネイティブの SrdXrInit が 6 と 8 を返す経路は、ネイティブの状態を変えないので、
        // ConnectAsync を呼び直せば、そのときの UIScreen で判定し直す。SRD プラグインにリトライの API は無く、Sony の
        // モバイルのサンプルは利用者がボタンで呼び直す作り（README の「切り替えは自動で行う」に合わない）なので、時間で呼び直す。
        // 間隔は、ビルド 392 で失敗から別のプロセスでつながるまでの約 40 秒を、6 回（累計 63 秒）で覆う値にした。
        static readonly float[] RetryDelays = { 1, 2, 4, 8, 16, 32 };
        // いまの試行が何回目のリトライか（0 は、画面の増減か機器の台数の知らせからの試行）。
        int retry;
        CancellationTokenSource retryWait;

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
            Application.quitting += OnQuitting;
        }

        void OnDestroy()
        {
            Display.onDisplaysUpdated -= OnDisplaysUpdated;
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.RemoveSRDErrorOccurredEventListener(OnError);
            Application.quitting -= OnQuitting;
        }

        // Item 40: 接続に失敗した起動の直前の起動が、なぜ終わったかを見分けるため。Swift の通知（willTerminate）から出すと、
        // C# のキューを通り、次の Update で出力される。そのため、終了する直前には出ない可能性が高い。Unity の通知から C# で直接出す。
        void OnQuitting()
        {
            Debug.Log($"[SRD] アプリが終了する（Application.quitting）。起動から {Time.realtimeSinceStartup:F1} 秒、接続 {manager.IsConnectionActive}");
        }

        void OnDisplaysUpdated()
        {
            Debug.Log($"[SRD] Display.displays.Length が変わった: {Display.displays.Length}");
            StopRetrying();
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
            StopRetrying();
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
            BeginScreenAttempt();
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
                var failedAt = Time.realtimeSinceStartup;
                var attemptRetry = retry;
                // プラグインがエラーを知らせた失敗は、リトライしない。ERROR_DEVICE_NOT_FOUND は画面が消えた場合で、戻れば
                // onDisplaysUpdated で試す。ERROR_NOT_ALLOW_USB_CONNECTION を知らせる経路は 2 つある（SelectSRDisplay で 5 秒
                // 待っても機器の準備ができなかった経路と、SRDSession.CreateSession の失敗）。知らせは同じ値なので、アプリは経路を
                // 区別できない。Sony のモバイルのサンプル（AppController.cs）も、経路を区別せずに利用者の許可が要る失敗
                // （"USB permission denied"）として扱っている。また、1 つ目の経路は、1 回ごとにマネージャーを 5 秒有効にする
                // （端末の画面に SRD のカメラが描く）。
                var retryable = errorInAttempt == null && SRDApplicationContext.ConnectedDeviceCount > 0 && Display.displays.Length >= 2;
                if (errorInAttempt == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
                    Debug.LogWarning($"[SRD] 接続の途中で ELF-MN1 の画面が消えたので、つなげなかった（Display.displays.Length: {Display.displays.Length}）");
                else if (retryable && attemptRetry < RetryDelays.Length)
                    Debug.LogWarning($"[SRD] ELF-MN1 の画面が見えているのに、つなげなかった。{RetryDelays[attemptRetry]:F0} 秒後にリトライ {attemptRetry + 1}/{RetryDelays.Length}"
                        + $"（Display.displays.Length: {Display.displays.Length}）");
                else if (retryable)
                    Debug.LogError($"[SRD] リトライ {RetryDelays.Length} 回でも、つなげなかった（Display.displays.Length: {Display.displays.Length}）");
                else
                    Debug.LogError($"[SRD] ELF-MN1 の画面が見えているのに、つなげなかった（Display.displays.Length: {Display.displays.Length}）");
                // エラーの知らせが無いまま失敗する経路は 3 つある。SelectDevice の結果が SUCCESS 以外（プラグインが「Unknown
                // error has occurred.」などを LogWarning に出す）、Init の失敗のうち SRDSession.StartAsync の失敗など（「Failed to
                // allocate session」など）、StartConnection の失敗（「Session is not running!」）である。どれかは、プラグインが出す行で
                // 見分ける。知らせが ERROR_NOT_ALLOW_USB_CONNECTION になる経路は 2 つある。SelectSRDisplay で、SelectDevice は
                // 成功したが、5 秒待っても機器の状態が DEVICE_READY にならなかった経路と、Init の SRDSession.CreateSession で
                // CreateSessionWithSelectedDevice が失敗した経路（続けて「Failed to allocate session」が出る）である。
                // 6 と 8 の区別には、ネイティブが判定に使う UIScreen の値を出す（SrdScreenLog.mm）。Display の systemWidth は
                // 出さない。2 枚目の Display で読むと、Unity の DisplayManager.mm（UnityDisplayManager_DisplaySystemResolution）が
                // EnsureDisplayIsInited を呼び、その画面の view を作るため。
                var runtime = manager.GetRuntimeVersion(out var runtimeVersion);
                var active = string.Join("、", System.Array.ConvertAll(Display.displays, d => d.active.ToString()));
                Debug.Log($"[SRD] 接続の失敗の詳細: 試行 {attempts} 回目、ConnectAsync に {Time.realtimeSinceStartup - startedAt:F2} 秒、"
                    + $"台数: {SRDApplicationContext.ConnectedDeviceCount}、Display.displays.Length: {Display.displays.Length}、"
                    + $"この試行の間に知らされたエラー: {errorInAttempt?.ToString() ?? "なし"}、GetRuntimeVersion: {runtime}（{runtimeVersion}）、"
                    + $"Display.displays の active: [{active}]、この起動の接続 {connections} 回、{DescribeScreens()}");
                Release("接続できなかった");
                if (retryable && attemptRetry < RetryDelays.Length) RetryAfterDelay(attemptRetry + 1, failedAt);
                return;
            }
            Debug.Log($"[SRD] ConnectAsync の結果: True（IsConnectionActive: {manager.IsConnectionActive}）");
        }

        async void RetryAfterDelay(int next, float failedAt)
        {
            retryWait = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
            try
            {
                await Awaitable.WaitForSecondsAsync(RetryDelays[next - 1], retryWait.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            retry = next;
            TryConnect($"リトライ {next}/{RetryDelays.Length}（前の失敗から {Time.realtimeSinceStartup - failedAt:F1} 秒）");
        }

        void StopRetrying()
        {
            retryWait?.Cancel();
            retryWait?.Dispose();
            retryWait = null;
            retry = 0;
        }

        void OnReady()
        {
            connections++;
            // OnReady は ConnectAsync の中で、初期化を待ったあとに呼ばれる。その間に ELF-MN1 が抜けて Release したあとでも
            // 呼ばれるので、台数を見直す（プラグインの PortraitSRDManager.OnUpdate も、台数 0 で Disconnect する）。
            if (SRDApplicationContext.ConnectedDeviceCount == 0)
            {
                Release("接続の途中で機器がなくなった");
                return;
            }
            manager.GetRuntimeVersion(out var runtimeVersion);
            manager.GetDisplayVersion(out var displayVersion);
            Debug.Log($"[SRD] 接続した: runtime {runtimeVersion} display {displayVersion}、{DescribeScreens()}");
            screenCamera.cullingMask = 0;
            ConnectionChanged.Invoke(true);
            // ネイティブの同期の呼び出しが ELF-MN1 の応答を待つかは分からないので、表示の切り替えのあとに置く。
            SetAutoLaunch();
        }

        // ELF-MN1 の電源を入れたときに iOS が起動するアプリを、ELF-MN1 に設定する。Session がある間（OnReady から
        // Disconnect まで）しか呼べない。SRD プラグインの文書は「Application name」とだけ書き、形式を示していない。
        // 表示名ではなく Bundle ID を渡すのは、iOS でアプリを一意に決めるのが Bundle ID で、表示名は重なりうるうえに
        // 端末の言語で変わるため（C# の側は文字列を加工せずにネイティブへ渡す。ネイティブの中は読んでいない）。
        // 1 回の起動で 2 種類の名前を続けて渡すと、後の値で上書きされ、どちらが効いたか分からないので、1 つだけ渡す。
        void SetAutoLaunch()
        {
            var name = Application.identifier;
            try
            {
                var applied = manager.SetIOSAutoLaunchApplicationName(name);
                Debug.Log($"[SRD] 自動起動のアプリを設定した: 種類 Bundle ID、値 {name}、結果 {applied}");
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[SRD] 自動起動のアプリを設定できなかった: 種類 Bundle ID、値 {name}、{e.GetType().Name}: {e.Message}");
            }
        }

        void OnError(SRDApplicationContext.SRDErrorType error)
        {
            // ELF-MN1 が無くなったことだけを示す 2 種類は、表示先を自動で切り替える処理では通常の動作なので、Sentry のイベント（LogError）にしない。
            // プラグイン v3.0.0.11040 のモバイルの経路では、ERROR_DEVICE_NOT_FOUND を知らせるのは SRDMobileWindowController.SelectSRDisplay
            // の Display.displays.Length < 2 だけで、TryConnect は画面が 2 つ見えてから呼ぶので、接続の途中で画面が消えた場合に限られる。
            // ERROR_DEVICE_LOST を知らせるのは PortraitSRDManager.OnUpdate の ConnectedDeviceCount <= 0 だけである。
            // ほかの種類は切断以外の原因でも来るので、LogError のままにする。プラグインを更新したら、この前提を読み直す。
            if (error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND
                || error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_LOST)
                Debug.LogWarning($"[SRD] ELF-MN1 のプラグインがエラーを知らせた: {error}");
            else
                Debug.LogError($"[SRD] ELF-MN1 のプラグインがエラーを知らせた: {error}");
            if (connecting) errorInAttempt = error;
            if (error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_LOST
                || error == SRDApplicationContext.SRDErrorType.ERROR_CONNECTION_LOST
                || error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
            {
                Release(error.ToString());
            }
        }

        static void BeginScreenAttempt()
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdScreen_BeginAttempt();
#endif
        }

        static string DescribeScreens()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdScreen_Describe();
#else
            return "UIScreen: iOS の実機でだけ読む";
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdScreen_BeginAttempt();

        [DllImport("__Internal")]
        static extern string SrdScreen_Describe();
#endif

        void Release(string reason)
        {
            StopRetrying();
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
