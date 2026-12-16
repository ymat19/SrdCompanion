using System;
using System.Net.WebSockets;
using System.Reflection;
using ChatdollKit.Dialog;
using ChatdollKit.SpeechListener;
using UnityEngine;

namespace SrdCompanion
{
    // AIAvatarKitStreamSpeechListener の StartListening、StopListening、ResetSession を呼ぶのは、このコンポーネントだけにする
    // （Listener の AutoStart は false、AIAvatar の MicrophoneMuteBy は None。SceneBuilder が設定する）。
    //
    // Listener（ChatdollKit v0.8.16）は、WebSocket の切断を検出せず、接続し直さない。接続に失敗したあとも、そのままになる。
    // 公開されたメンバーでは接続の状態を読めないので、private の webSocketAdapter と、その中の ClientWebSocket を
    // リフレクションで読む。呼び出し元を 1 つにしているのは、Listener が StartListening と StopListening の完了を返さず、
    // 接続の途中にもう一度呼ぶと、WebSocket を 2 本開くため。
    //
    // 返答、ミュート、試し聞きの間は、SrdMicrophone が音声を渡さない。その開始の時点で ResetSession を呼んで接続を閉じ、
    // 続けて新しい session_id で接続し直しておく。閉じるのは、サーバー（AIAvatarKit の SileroStreamSpeechDetector）が、
    // 受け取った音声の長さで無音を数えており、話している途中で音声が止まると、録音の途中のセッションが残って、再開した
    // あとに止める前の発話を確定するため。MicrophoneMuteBy を StopListener にしないのは、AIAvatar が対話の終了時に
    // 接続し直すので、聞き取りに戻るたびに、接続が完了するまでの音声を失うため。
    public sealed class ListenerSession : MonoBehaviour
    {
        // 接続に失敗したあと、次に接続するまでの秒。Python の websockets 17.4 の再接続の値（BACKOFF_MIN_DELAY、
        // BACKOFF_FACTOR、BACKOFF_MAX_DELAY。https://github.com/python-websockets/websockets/blob/17.4/src/websockets/client.py
        // の 409〜412 行）。RFC 6455 の 7.2.3 は、最初に接続し直す前に、ランダムな時間だけ待つことを求める（同じファイルの
        // BACKOFF_INITIAL_DELAY）。多数のクライアントが同時に接続し直すことを避ける規定で、クライアントが 1 台なので入れない。
        const double RetryMinSeconds = 3.1;
        const double RetryFactor = 1.618;
        const double RetryMaxSeconds = 90.0;

        [SerializeField] AIAvatarKitStreamSpeechListener listener;
        [SerializeField] SrdMicrophone microphone;
        [SerializeField] DialogProcessor dialogProcessor;

        static readonly FieldInfo adapterField =
            typeof(AIAvatarKitStreamSpeechListener).GetField("webSocketAdapter", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo socketField =
            typeof(AIAvatarKitStreamSpeechListener).Assembly.GetType("ChatdollKit.Network.WebSocketClient")
                ?.GetField("webSocket", BindingFlags.NonPublic | BindingFlags.Instance);

        bool wasListening;
        // StartListening を呼んでから、Listener が IsRecording になるか、接続に失敗するまで true。
        bool starting;
        int failures;
        float retryAt;

        void Start()
        {
            if (adapterField != null && socketField?.FieldType == typeof(ClientWebSocket)) return;
            // ChatdollKit を更新して、フィールドの名前か型が変わった場合。切断からは復帰できないが、聞き取りは始める。
            Debug.LogError("[ListenerSession] AIAvatarKitStreamSpeechListener の接続の状態を読めない。接続は 1 回だけ行い、切れても接続し直さない");
            listener.StartListening();
            enabled = false;
        }

        void Update()
        {
            microphone.SetResponding(dialogProcessor.Status != DialogProcessor.DialogStatus.Idling);
            var listening = microphone.Listening;
            if (wasListening && !listening && listener.IsRecording)
            {
                starting = false;
                listener.ResetSession();
            }
            wasListening = listening;
            Connect();
        }

        void Connect()
        {
            var adapter = adapterField.GetValue(listener);
            var state = adapter == null ? WebSocketState.None : ((ClientWebSocket)socketField.GetValue(adapter))?.State ?? WebSocketState.None;
            if (listener.IsRecording)
            {
                starting = false;
                if (state == WebSocketState.Open)
                {
                    failures = 0;
                    return;
                }
                Debug.LogWarning($"[ListenerSession] 接続が切れた（{state}）。セッションを破棄して、接続し直す");
                // 同じ session_id で接続し直すと、サーバーに残った古い接続の終了処理が、新しい接続の登録を削除する
                // （aiavatar 0.9.2 の adapter/stt/server.py）。ResetSession は、止めたあとに sessionId を作り直させる。
                listener.ResetSession();
                return;
            }
            if (adapter == null)
            {
                if (Time.realtimeSinceStartup < retryAt) return;
                starting = true;
                listener.StartListening();
                return;
            }
            // 止める処理の途中（StopListening は、stop の送信と CloseAsync を待ってから webSocketAdapter を null にする）。
            if (!starting) return;
            if (state == WebSocketState.Connecting || state == WebSocketState.Open) return;
            starting = false;
            failures++;
            var wait = Math.Min(RetryMaxSeconds, RetryMinSeconds * Math.Pow(RetryFactor, failures - 1));
            retryAt = Time.realtimeSinceStartup + (float)wait;
            Debug.LogWarning($"[ListenerSession] 接続に失敗した（{failures} 回目、{state}）。{wait:F1} 秒後に接続し直す");
            // Listener は、失敗した webSocketAdapter を保持したままにする。StopListening で破棄させる。
            listener.StopListening();
        }
    }
}
