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
        // Item 68: ELF-MN1 の機種の情報を読めず、失敗したセッションを破棄しても接続できないときに、1 回だけ通知する。
        public UnityEvent DeviceModelUnreadable = new();

        // ELF-MN1 の画面が低い解像度でつながり、リトライでも直らないときに true、つながったか、抜かれたときに false を通知する。
        public UnityEvent<bool> LowResolutionChanged = new();

        // Item 68: SRD プラグイン v3.0.0.11040 の SRDSession.LoadDeviceModel が LogError に出す文字列。GetDeviceInfo の
        // 結果コードは internal で読めず、失敗を知る公開の API が無いので、ログの文字列で検出する。プラグインを
        // 更新したら、文字列を読み直す（変わると検出できず、リトライに戻る）。
        const string DeviceModelError = "Failed to load device model.";
        // 一度失敗すると、static の _activeSectionId と _srdSessions が残り、同じプロセスでは LoadDeviceModel が呼び直されない
        // （SRDMobileRuntimeAdapter.CreateSessionWithSelectedDevice、SRDSession.WaitForRunningState）。プラグインの static と
        // 寿命をそろえるため、static にする。失敗したセッションの破棄（DiscardFailedSession）に成功したら下ろす。
        static bool deviceModelUnreadable;
        static bool deviceModelUnreadableReported;
        // 破棄したのに続けて失敗した回数。Release が画面の増減を起こして、接続と破棄を際限なく繰り返すのを防ぐ。
        // 0 に戻すのは、接続の成功と、台数 0 の知らせだけである。
        int discardFailures;
        const int MaxDiscardFailures = 3;
        // OSLogStore で読む範囲の始まり（失敗した試行の開始）。UNIX 時間の秒。
        double attemptStartedUnix;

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
        // つながっていない状態が、この秒だけ続くたびに、もう一度つなぐ。最後の値を繰り返す。RetryDelays のあとも、リトライしない種類の失敗の
        // あとも続ける。失敗の種類ごとに試すのをやめると、立体の表示が戻らないまま終わるため。間隔を延ばすのは、1 回ごとに最長約 5 秒、
        // 端末の画面に SRD のカメラが描くため。最初の値は、RetryDelays の最長より長くする。
        static readonly float[] SlowRetryDelays = { 40, 60, 120, 300 };
        int slowRetry;
        // ELF-MN1 の画面が、プラグインの対応する解像度（1920x1080 と 3840x2160）でつながらずに失敗した回数。ビルド 591 と 797 では、
        // 画面が 1280x800 までのモードしか返さず、アプリを開き直すまでリトライが全部失敗した。0 に戻すのは、接続の成功と、台数 0 の知らせだけである。
        int lowResolutionFailures;
        // この回数続いたら、利用者に挿し直しを知らせる（最初の失敗から約 7 秒）。挿し直すと、画面の増減の知らせから自動でつなぐ。
        const int LowResolutionFailuresToNotify = 4;
        // モードを選び直す回数の上限。選び直しが画面の増減を起こして、接続と失敗を際限なく繰り返すのを防ぐ。
        // 選び直しで台数が 0 になることもありうるので、0 に戻すのは、接続の成功だけである。
        const int MaxModeRenewals = 6;
        int modeRenewals;
        bool lowResolutionNotified;
        bool screenModeChanged;
        float disconnectedSeconds;
        // Item 42: ELF-MN1 の表示モードを Normal に戻せなかった回数。retry とは別に数える。retry は Release と画面の増減で
        // 0 に戻るので、Disconnect が画面の増減を起こすと、接続と Normal の失敗を際限なく繰り返しうるため。
        // 0 に戻すのは、Normal の成功と、台数 0 の知らせ（ELF-MN1 の電源を切ったか、ケーブルを抜いた）だけである。
        int normalFailures;
        // Item 42: バックグラウンドに回ったときに接続していたか。前面に戻ったら、Session が無ければつなぎ直す。
        bool connectedAtBackground;
        // willEnterForeground を受け、つなぎ直すかを次の Update で判断する。
        bool foregroundCheckPending;
        // Item 68: didEnterBackground で Disconnect した。iOS はバックグラウンドのアプリを通知なしに終了させる（TestFlight の
        // 更新、スワイプでの終了、メモリの回収）。EASession を閉じないまま終了すると、次のプロセスで ELF-MN1 が問い合わせに
        // 応答しなくなる（調査 Item 68）。Disconnect を確実に呼べる最後の時点が didEnterBackground なので、そこで切る。
        // Release ではなく Disconnect だけを呼ぶのは、通知のコールバックが Unity のフレームの外で呼ばれ、GameObject の
        // 無効化や UI の更新は次の Update に回す決まりのため。UI の更新は、前面に戻ったあとの Update で行う。
        bool disconnectedForBackground;
        // didEnterBackground の Disconnect が失敗した。描画は止まっているのに、IsConnectionActive は true のままになる。
        bool backgroundDisconnectFailed;
        // Item 92: マイクが 0 のサンプルだけを返す原因を調べるために、Swift が接続を待たせ始めた時刻。待っていない間は負。
        // バックグラウンドで切ったあとのつなぎ直しと、起動した直後の接続だけを待たせ、使用中の接続は閉じない。
        float connectionHeldAt = -1;
        // Swift が待つのをやめる指示を出さなくても、この秒でつなぐ。Swift が待たせる最長の 15 秒より長くする。Swift が
        // アプリを終了させる操作（18 番）の間に、つなぎ始めないようにするため。
        const float ConnectionHoldLimitSeconds = 20;
        bool connectionHoldExpired;
        // Item 42: ロックの間だけ ELF-MN1 を黒一色にする。ロックは UIKit のデータ保護の通知で知る。ビルド 463 では、
        // ELF-MN1 に表示している間の電源ボタンのスリープで、willResignActive と didEnterBackground が来ず、
        // データ保護の通知だけが来た。ホーム画面への移動では、その逆だった。
        bool inBackground;
        bool locked;
        // ロックで送った BlackScreen が True を返し、まだ Normal に戻していない。
        bool blackForLock;

        // SrdScreenDisplay.mm の通知の種類。SrdScreenDisplay.mm の enum と同じ順序。
        enum Notice
        {
            didEnterBackground,
            willEnterForeground,
            didBecomeActive,
            protectedDataWillBecomeUnavailable,
            protectedDataDidBecomeAvailable,
            UIScreenDidConnect,
            UIScreenDidDisconnect,
            UIScreenModeDidChange,
        }

        // UIKit の UIApplicationState と同じ値。
        enum AppState
        {
            active,
            inactive,
            background,
        }

        delegate void NoticeCallback(int kind, int protectedDataAvailable, int applicationState);

        // ネイティブに渡した関数ポインタが GC で回収されないよう、static に保持する。
        static readonly NoticeCallback Callback = OnNotice;

        static SrdDisplaySwitch instance;

        delegate void NativeLogLineCallback(string line);
        static readonly NativeLogLineCallback NativeLogLine = OnNativeLogLine;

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
            Application.logMessageReceived += OnLogMessage;
            instance = this;
#if UNITY_IOS && !UNITY_EDITOR
            SrdScreenDisplay_SetCallback(Callback);
#endif
        }

        void OnDestroy()
        {
            Display.onDisplaysUpdated -= OnDisplaysUpdated;
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.RemoveSRDErrorOccurredEventListener(OnError);
            Application.quitting -= OnQuitting;
            Application.logMessageReceived -= OnLogMessage;
            if (instance == this) instance = null;
        }

        // Item 40: 接続に失敗した起動の直前の起動が、なぜ終わったかを見分けるため。Swift の通知（willTerminate）から出すと、
        // C# のキューを通り、次の Update で出力される。そのため、終了する直前には出ない可能性が高い。Unity の通知から C# で直接出す。
        void OnQuitting()
        {
            var line = $"[SRD] アプリが終了する（Application.quitting）。起動から {Time.realtimeSinceStartup:F1} 秒、接続 {manager.IsConnectionActive}";
            // BlackScreen は、アプリのプロセスが終わっても ELF-MN1 に残る（ビルド 463 の接続時の行）。
            if (blackForLock) line += $"、{RestoreFromLockBlack()}";
            Debug.Log(line);
        }

        // LoadDeviceModel は、ConnectAsync の await のあとの StartConnection から同期で呼ばれ、メインスレッドで LogError を出す
        // （プラグインの .cs に Task.Run や ConfigureAwait は無い）ので、メインスレッドのログだけを受ける logMessageReceived で足りる。
        // ここでは Debug.Log を呼ばない（このハンドラーが再び呼ばれるため）。知らせとログは、TryConnect の失敗の処理で行う。
        static void OnLogMessage(string condition, string stackTrace, LogType type)
        {
            if (type == LogType.Error && condition == DeviceModelError) deviceModelUnreadable = true;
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
                normalFailures = 0;
                discardFailures = 0;
                slowRetry = 0;
                ClearLowResolution();
                Release("機器がなくなった");
                return;
            }
            StopRetrying();
            TryConnect("機器の台数");
        }

        async void TryConnect(string trigger)
        {
            if (SRDApplicationContext.ConnectedDeviceCount == 0 || manager.IsConnectionActive || connecting) return;
            if (connectionHeldAt >= 0) return;
            if (!inBackground && !connectionHoldExpired && MicrophoneHoldsConnection())
            {
                connectionHeldAt = Time.realtimeSinceStartup;
                Debug.Log($"[SRD] マイクの確認が終わるまで、接続を待つ（{trigger}）");
                // 待つ間にアバターがどの画面にも出ない状態を作らない。
                Release("マイクの確認を待つ");
                return;
            }
            // バックグラウンドで切ったあとの画面の増減や機器の台数の知らせで、つなぎ直さない。前面に戻った Update で試す。
            if (inBackground)
            {
                Debug.Log($"[SRD] バックグラウンドなので接続しない（{trigger}）。前面に戻ったら試す");
                return;
            }
            if (deviceModelUnreadable)
            {
                Debug.Log($"[SRD] ELF-MN1 の機種の情報を読めなかったプロセスなので、しばらく待ってからつなぐ（{trigger}）");
                return;
            }
            if (normalFailures > RetryDelays.Length)
            {
                Debug.Log($"[SRD] 表示モードを Normal に {normalFailures} 回続けて戻せなかったので、しばらく待ってからつなぐ（{trigger}）");
                return;
            }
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
            attemptStartedUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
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
                // プラグインがエラーを知らせた失敗は、短い間隔ではリトライせず、WatchConnection に任せる。ERROR_DEVICE_NOT_FOUND は画面が消えた場合で、戻れば
                // onDisplaysUpdated で試す。ERROR_NOT_ALLOW_USB_CONNECTION を知らせる経路は 2 つある（SelectSRDisplay で 5 秒
                // 待っても機器の準備ができなかった経路と、SRDSession.CreateSession の失敗）。知らせは同じ値なので、アプリは経路を
                // 区別できない。Sony のモバイルのサンプル（AppController.cs）も、経路を区別せずに利用者の許可が要る失敗
                // （"USB permission denied"）として扱っている。また、1 つ目の経路は、1 回ごとにマネージャーを 5 秒有効にする
                // （端末の画面に SRD のカメラが描く）。
                var retryable = errorInAttempt == null && SRDApplicationContext.ConnectedDeviceCount > 0 && Display.displays.Length >= 2
                    && !deviceModelUnreadable;
                if (deviceModelUnreadable)
                    Debug.LogError("[SRD] ELF-MN1 の機種の情報を読めなかった。失敗したセッションを破棄する");
                else if (errorInAttempt == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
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
                if (retryable && IsLowResolution()) OnLowResolutionFailure();
                if (retryable && attemptRetry < RetryDelays.Length) RetryAfterDelay(attemptRetry + 1, failedAt);
                // 破棄のあとは、短い間隔ではリトライしない（ELF-MN1 が応答しない状態は、短い時間では消えなかった）。
                // ELF-MN1 の再接続（機器の台数 0 から 1）、画面の増減、WatchConnection が、再び接続を試す。
                if (deviceModelUnreadable && discardFailures < MaxDiscardFailures && DiscardFailedSession())
                {
                    discardFailures++;
                    deviceModelUnreadable = false;
                    Debug.Log($"[SRD] 失敗したセッションを破棄した。ELF-MN1 の再接続か画面の増減で、もう一度つなぐ（連続 {discardFailures}/{MaxDiscardFailures} 回目）");
                }
                else if (deviceModelUnreadable && !deviceModelUnreadableReported)
                {
                    deviceModelUnreadableReported = true;
                    TranscribeNativeLog(attemptStartedUnix, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
                    DeviceModelUnreadable.Invoke();
                }
                return;
            }
            Debug.Log($"[SRD] ConnectAsync の結果: True（IsConnectionActive: {manager.IsConnectionActive}）");
            // 接続の途中でバックグラウンドに回り、その間に接続が済んだ。didEnterBackground の時点では IsConnectionActive が false で
            // 切れなかったので、ここで切る。前面に戻った Update が、つなぎ直す。
            if (inBackground && manager.IsConnectionActive) Debug.Log($"[SRD] バックグラウンドで接続が済んだ: {DisconnectForBackground()}");
        }

        // Item 68: 失敗したセッションを、プラグインが Application.quitting で行う後処理（SRDSession.DisposeAll）で破棄する。
        // DisposeAll は internal で、失敗したセッションを破棄する公開の API は無い（PortraitSRDManager.Disconnect は
        // IsConnectionActive が false だと何もせず、Quickstart-PortraitSRDManager.md と APIReference.md にも記載が無い）ので、
        // リフレクションで呼ぶ。プラグイン v3.0.0.11040 の定義を読んだ。プラグインを更新したら、DisposeAll が残っているかと、
        // _srdSessions を空にして _activeSectionId を戻すかを読み直す。見つからないか例外のときは false を返し、
        // 接続できないまま、WatchConnection が次の間隔で、もう一度破棄を試す。
        static bool DiscardFailedSession()
        {
            try
            {
                var type = typeof(PortraitSRDManager).Assembly.GetType("SRD.Core.SRDSession");
                var method = type?.GetMethod("DisposeAll", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (method == null)
                {
                    Debug.LogWarning("[SRD] SRDSession.DisposeAll が見つからないので、失敗したセッションを破棄できない");
                    return false;
                }
                method.Invoke(null, null);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SRD] 失敗したセッションの破棄で例外: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        void OnLowResolutionFailure()
        {
            lowResolutionFailures++;
            if (modeRenewals++ < MaxModeRenewals)
                Debug.Log($"[SRD] ELF-MN1 の画面の解像度が低い（連続 {lowResolutionFailures} 回目）。モードを選び直す: {RenewScreenMode()}");
            if (lowResolutionFailures < LowResolutionFailuresToNotify || lowResolutionNotified) return;
            lowResolutionNotified = true;
            LowResolutionChanged.Invoke(true);
        }

        void ClearLowResolution()
        {
            lowResolutionFailures = 0;
            if (!lowResolutionNotified) return;
            lowResolutionNotified = false;
            LowResolutionChanged.Invoke(false);
        }

        // Unity は画面のモードの変更を受けない（Trampoline の DisplayManager.mm）ので、つながったまま解像度が直ったら、ここでつなぐ。
        void ReconnectAfterModeChange()
        {
            screenModeChanged = false;
            if (lowResolutionFailures == 0 || connecting || manager.IsConnectionActive || IsLowResolution()) return;
            StopRetrying();
            TryConnect("画面の解像度が直った");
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

        // 前面にいて、ELF-MN1 の画面が見えているのに、立体で表示していない状態を監視する。
        void WatchConnection()
        {
            // 接続の途中で Release すると、マネージャーが無効のまま接続が済み、描画が始まらない。
            var shown = manager.IsConnectionActive && manager.gameObject.activeSelf;
            if (inBackground || connecting || shown)
            {
                disconnectedSeconds = 0;
                return;
            }
            // プラグインは、セッションのエラーを見つけると、アプリに知らせずに切断する。どちらの画面にもアバターが出ない状態を残さない。
            if (screenCamera.cullingMask != screenCullingMask) Release("つながっていない");
            if (connectionHeldAt >= 0 || SRDApplicationContext.ConnectedDeviceCount == 0 || Display.displays.Length < 2)
            {
                disconnectedSeconds = 0;
                return;
            }
            // バックグラウンドで止まっていた時間を数えない。
            disconnectedSeconds += Mathf.Min(Time.unscaledDeltaTime, 1);
            if (disconnectedSeconds < SlowRetryDelays[Mathf.Min(slowRetry, SlowRetryDelays.Length - 1)]) return;
            disconnectedSeconds = 0;
            slowRetry++;
            // 読めなかったセッションか、切れなかったセッションが残っていると、つなぎ直せない。
            if ((deviceModelUnreadable || manager.IsConnectionActive) && DiscardFailedSession()) deviceModelUnreadable = false;
            if (manager.IsConnectionActive) DisconnectFully();
            normalFailures = Mathf.Min(normalFailures, RetryDelays.Length);
            StopRetrying();
            retry = RetryDelays.Length;
            TryConnect($"つながっていない状態が続いた（{slowRetry} 回目）");
        }

        // プラグインの Disconnect は、描画を止めたあとに失敗を返すことがあり、そのままでは表示が止まったまま、つながっている扱いになる。
        // 2 回目は、ネイティブのセッションがもう無いので、残りの処理だけを行って成功する（SRDSession.DestroySession）。
        bool DisconnectFully() => manager.Disconnect() && !manager.IsConnectionActive || manager.Disconnect() && !manager.IsConnectionActive;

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
            discardFailures = 0;
            modeRenewals = 0;
            // 解像度が直ってつながったときだけ、Unity が古い解像度で描いていないかを見る。
            if (lowResolutionFailures > 0 && Display.displays.Length >= 2)
                Debug.Log($"[SRD] 低い解像度から直ってつながった。Unity の描画 {Display.displays[1].renderingWidth}x{Display.displays[1].renderingHeight}");
            ClearLowResolution();
            blackForLock = false;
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
            LogScreenDisplayMode();
            if (!SetNormal("接続した")) return;
            SetAutoLaunch();
        }

        // Item 42: ビルド 459、460 がバックグラウンドで送った BlackScreen が、ELF-MN1 に残っているかを見るためのログ。
        void LogScreenDisplayMode()
        {
            try
            {
                var ok = manager.GetScreenDisplayMode(out var mode);
                Debug.Log($"[SRD] 接続した時点で ELF-MN1 が返した表示モード: {mode}（結果 {ok}）");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SRD] ELF-MN1 の表示モードを読めなかった: {e.GetType().Name}: {e.Message}");
            }
        }

        // Item 42: ELF-MN1 の表示モードを、アプリの出力（Normal）に戻す。BlackScreen が ELF-MN1 に残っていると、接続しても
        // アバターが表示されないので、接続のたびに呼ぶ。戻せなかったら、接続の失敗と同じく
        // 端末の画面に戻してつなぎ直す（接続したまま黒が続く状態を作らない）。
        bool SetNormal(string trigger)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            bool ok;
            string error = null;
            try
            {
                ok = manager.SetScreenDisplayMode(PortraitSRDManager.SRDScreenDisplayMode.Normal);
            }
            catch (Exception e)
            {
                ok = false;
                error = $"{e.GetType().Name}: {e.Message}";
            }
            watch.Stop();
            if (ok)
            {
                normalFailures = 0;
                slowRetry = 0;
                Debug.Log($"[SRD] ELF-MN1 の表示モードを設定した: Normal、きっかけ {trigger}、結果 True、{watch.Elapsed.TotalMilliseconds:F1} ms、Normal の連続失敗 0 回");
                return true;
            }
            normalFailures++;
            Debug.LogError($"[SRD] ELF-MN1 の表示モードを設定した: Normal、きっかけ {trigger}、結果 False{(error == null ? "" : $"（{error}）")}、"
                + $"{watch.Elapsed.TotalMilliseconds:F1} ms、Normal の連続失敗 {normalFailures} 回");
            Release("ELF-MN1 の表示モードを Normal にできなかった");
            var retryable = errorInAttempt == null && SRDApplicationContext.ConnectedDeviceCount > 0 && Display.displays.Length >= 2;
            if (normalFailures > RetryDelays.Length)
                Debug.LogError($"[SRD] ELF-MN1 の表示モードを Normal に {normalFailures} 回続けて戻せなかった");
            else if (retryable)
                ReconnectAfterNormalFailure(normalFailures);
            return false;
        }

        async void ReconnectAfterNormalFailure(int failures)
        {
            retryWait = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
            try
            {
                await Awaitable.WaitForSecondsAsync(RetryDelays[failures - 1], retryWait.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            TryConnect($"Normal に戻せなかったあとのリトライ {failures}/{RetryDelays.Length}");
        }

        // SpeechAnalyzerListener が、Swift の event の display を受けて呼ぶ。
        public static void ConnectAfterMicrophoneCheck()
        {
            if (instance != null) instance.EndConnectionHold("マイクの確認が終わった");
        }

        void EndConnectionHold(string trigger)
        {
            if (connectionHeldAt < 0) return;
            connectionHeldAt = -1;
            TryConnect(trigger);
        }

        static bool MicrophoneHoldsConnection()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdSpeech_HoldsDisplay() != 0;
#else
            return false;
#endif
        }

        // Item 42: SrdScreenDisplay.mm が、通知を受けてメインキューから呼ぶ。
        // Unity のフレームの外で呼ばれるので、GameObject を有効にする処理（TryConnect）は呼ばず、次の Update に回す。
        [AOT.MonoPInvokeCallback(typeof(NoticeCallback))]
        static void OnNotice(int kind, int protectedDataAvailable, int applicationState)
        {
            if (instance == null) return;
            instance.LogNotice((Notice)kind, protectedDataAvailable != 0, (AppState)applicationState);
        }

        // Item 42: ロックの間は Unity のフレームが止まる（ビルド 463 で 4.1 秒）ので、BlackScreen と Normal は Update を待たずに
        // このコールバックで送る。送るのは SetScreenDisplayMode だけで、失敗の扱い（Release とつなぎ直し）は Update に回す。
        void LogNotice(Notice notice, bool protectedDataAvailable, AppState applicationState)
        {
            var active = manager.IsConnectionActive;
            var line = $"[SRD] アプリの通知: {notice}、isProtectedDataAvailable {protectedDataAvailable}、applicationState {applicationState}、接続 {active}";
            switch (notice)
            {
                case Notice.didEnterBackground:
                    inBackground = true;
                    connectedAtBackground = active;
                    // 前面に戻った Update が、待つかを決め直してつなぐ。
                    connectionHeldAt = -1;
                    connectionHoldExpired = false;
                    if (active) line += $"、{ReadScreenDisplayMode()}";
                    break;
                case Notice.willEnterForeground:
                    inBackground = false;
                    connectedAtBackground = false;
                    // バックグラウンドの間の TryConnect は見送るので、切っていなくても、前面に戻ったら確かめる。
                    foregroundCheckPending = true;
                    break;
                case Notice.protectedDataWillBecomeUnavailable:
                    locked = true;
                    if (active && !inBackground)
                    {
                        blackForLock = SendScreenDisplayMode(PortraitSRDManager.SRDScreenDisplayMode.BlackScreen, out var sent);
                        line += $"、{sent}";
                    }
                    break;
                case Notice.protectedDataDidBecomeAvailable:
                    locked = false;
                    break;
                case Notice.UIScreenModeDidChange:
                    screenModeChanged = true;
                    break;
            }
            // ロック中に didEnterBackground が来た場合も、iOS が既定で行う表示に戻すため、Normal を送る。
            if (blackForLock && notice is Notice.protectedDataDidBecomeAvailable or Notice.didEnterBackground
                    or Notice.willEnterForeground or Notice.didBecomeActive)
                line += $"、{RestoreFromLockBlack()}";
            // ロックの黒の Normal を送ったあとに切る（切ったあとは SetScreenDisplayMode を送れない）。
            if (notice == Notice.didEnterBackground && active) line += $"、{DisconnectForBackground()}";
            // 接続の途中（ConnectAsync の await 中）は IsConnectionActive が false で、Disconnect は何もしない。一方、プラグインの
            // InitAsync はセッションを作ったあとで await を挟むので、バックグラウンドで Unity のフレームが止まっている間、セッションだけが
            // 開いたまま残り、iOS が終了させると EASession が閉じられない。セッションが作られた途中なら、ここで破棄する。
            else if (notice == Notice.didEnterBackground && connecting) line += $"、接続の途中: {DiscardForBackground()}";
            line += $"、バックグラウンド {inBackground}、ロック {locked}、ロックの黒 {blackForLock}";
            Debug.Log(line);
        }

        // 接続の途中のセッションは、失敗したセッションと同じ DisposeAll で破棄する。ConnectAsync はそのあとで失敗として終わり、
        // 前面に戻ったあとの TryConnect の失敗の処理（Release とリトライ）がつなぎ直す。
        string DiscardForBackground()
        {
            return DiscardFailedSession() ? "セッションを破棄した" : "セッションを破棄できなかった";
        }

        string DisconnectForBackground()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            backgroundDisconnectFailed = true;
            try
            {
                // Disconnect は DestroySession の失敗で false を返し、セッションを残す。呼べたことと、切れたことは別なので、戻り値と
                // IsConnectionActive を見る。
                if (!DisconnectFully())
                    return $"Disconnect が切れなかった（接続 {manager.IsConnectionActive}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
            }
            catch (Exception e)
            {
                return $"Disconnect を呼べなかった（{e.GetType().Name}: {e.Message}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
            }
            backgroundDisconnectFailed = false;
            disconnectedForBackground = true;
            // 切ると ELF-MN1 は iOS の既定の表示に戻る。Normal が送れず blackForLock が残っていても、Update で Normal を送り直さない。
            blackForLock = false;
            return $"Disconnect を呼んだ（接続 {manager.IsConnectionActive}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
        }

        string RestoreFromLockBlack()
        {
            if (SendScreenDisplayMode(PortraitSRDManager.SRDScreenDisplayMode.Normal, out var sent)) blackForLock = false;
            return sent;
        }

        bool SendScreenDisplayMode(PortraitSRDManager.SRDScreenDisplayMode mode, out string description)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var ok = manager.SetScreenDisplayMode(mode);
                description = $"{mode} を送った（結果 {ok}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
                return ok;
            }
            catch (Exception e)
            {
                description = $"{mode} を送れなかった（{e.GetType().Name}: {e.Message}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
                return false;
            }
        }

        string ReadScreenDisplayMode()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var ok = manager.GetScreenDisplayMode(out var mode);
                return $"表示モード {mode}（結果 {ok}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
            }
            catch (Exception e)
            {
                return $"表示モードを読めなかった（{e.GetType().Name}: {e.Message}、{watch.Elapsed.TotalMilliseconds:F1} ms）";
            }
        }

        void Update()
        {
            // コールバックで Normal に戻せなかった場合は、接続したときと同じ失敗の扱い（端末の画面に戻してつなぎ直す）にする。
            if (blackForLock && !locked)
            {
                blackForLock = false;
                SetNormal("ロックが解除されたあと");
            }
            if (connectionHeldAt >= 0 && Time.realtimeSinceStartup - connectionHeldAt >= ConnectionHoldLimitSeconds)
            {
                connectionHoldExpired = true;
                EndConnectionHold("マイクの確認が終わらない");
            }
            // 前面に戻ったときに Session が無ければ、つなぎ直す。つなげない状態（ELF-MN1 が無いなど）なら、
            // バックグラウンドで Disconnect したまま残っている「つないでいる」状態の UI を、端末の画面に戻す。
            if (foregroundCheckPending) ReconnectInForeground();
            if (screenModeChanged) ReconnectAfterModeChange();
            WatchConnection();
        }

        void ReconnectInForeground()
        {
            foregroundCheckPending = false;
            // 前の失敗で使ったリトライの回数を持ち越さない。
            StopRetrying();
            slowRetry = 0;
            if (backgroundDisconnectFailed) Release("バックグラウンドで切れなかった");
            backgroundDisconnectFailed = false;
            var wasDisconnectedForBackground = disconnectedForBackground;
            disconnectedForBackground = false;
            if (manager.IsConnectionActive || connecting) return;
            if (SRDApplicationContext.ConnectedDeviceCount > 0 && Display.displays.Length >= 2)
                TryConnect("前面に戻った");
            else if (wasDisconnectedForBackground)
                Release("前面に戻ったが ELF-MN1 に接続できない");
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

        // Item 68: libsmall_srd_runtime.a は、iAP2 のコマンドの送信と失敗を NSLog に出し、Unity のログには入らない。
        // GetDeviceInfo の失敗の理由を、次に起きたときに Sentry で読めるよう、試行の開始から検出までの統合ログを
        // SrdNativeLog.mm が OSLogStore で読み、Debug.Log に転記する。
        static void TranscribeNativeLog(double fromUnix, double toUnix)
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdNativeLog_Transcribe(fromUnix, toUnix, NativeLogLine);
#else
            Debug.Log("[SRD] ネイティブのログの転記: iOS の実機でだけ読む");
#endif
        }

        // SrdNativeLog.mm が、メインキューから 1 行ずつ呼ぶ。
        [AOT.MonoPInvokeCallback(typeof(NativeLogLineCallback))]
        static void OnNativeLogLine(string line) => Debug.Log(line);

        static string DescribeScreens()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdScreen_Describe();
#else
            return "UIScreen: iOS の実機でだけ読む";
#endif
        }

        static bool IsLowResolution()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdScreen_IsLowResolution() != 0;
#else
            return false;
#endif
        }

        static string RenewScreenMode()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdScreen_RenewMode();
#else
            return "iOS の実機でだけ選び直す";
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern int SrdSpeech_HoldsDisplay();

        [DllImport("__Internal")]
        static extern int SrdScreen_IsLowResolution();

        [DllImport("__Internal")]
        static extern string SrdScreen_RenewMode();

        [DllImport("__Internal")]
        static extern void SrdScreen_BeginAttempt();

        [DllImport("__Internal")]
        static extern string SrdScreen_Describe();

        [DllImport("__Internal")]
        static extern void SrdScreenDisplay_SetCallback(NoticeCallback callback);

        [DllImport("__Internal")]
        static extern void SrdNativeLog_Transcribe(double fromUnix, double toUnix, NativeLogLineCallback callback);
#endif

        void Release(string reason)
        {
            blackForLock = false;
            StopRetrying();
            if (manager.IsConnectionActive) DisconnectFully();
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
