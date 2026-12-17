using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // Sentry の Unity SDK は、溜めたログをアプリが終わるときにしか送り出さず、構造化ログは最大 5 秒まとめてから
    // 送る。iOS のアプリは終わらずにバックグラウンドで止められるので、バックグラウンドに回るときに送り出し、閉じる直前のログも届ける。
    // SDK の設定に、バックグラウンドに回るときに送り出すものはない（docs.sentry.io/platforms/unity/configuration/options の
    // ShutdownTimeout は終わるときだけ、FlushTimeout は Flush を呼んだときだけ。platforms/unity/logs にも記述がない）。
    // OnApplicationPause を使わないのは、Behavior in Background が Custom のとき iOS では送られないため（SrdSentryFlush.mm）。
    public sealed class SentryFlushOnBackground : MonoBehaviour
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

        delegate void FlushCallback();

        // ネイティブに渡した関数ポインタが GC で回収されないよう、static に保持する。
        static readonly FlushCallback Callback = OnEnteredBackground;

        void Awake()
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdSentryFlush_SetCallback(Callback);
#endif
        }

        // SrdSentryFlush.mm が、didEnterBackground の observer がすべて戻ったあとに、メインスレッドから呼ぶ。
        [AOT.MonoPInvokeCallback(typeof(FlushCallback))]
        static void OnEnteredBackground()
        {
            // この行より前に出したログを、この Flush で送る。結果の行は、次の Flush か定期の送信で届く。
            Debug.Log("[SentryFlush] バックグラウンドに回ったので Flush を始める");
            var stopwatch = Stopwatch.StartNew();
            Sentry.Unity.SentrySdk.Flush(Timeout);
            Debug.Log($"[SentryFlush] Flush が戻った: {stopwatch.ElapsedMilliseconds} ms（タイムアウト {Timeout.TotalMilliseconds} ms）");
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdSentryFlush_SetCallback(FlushCallback callback);
#endif
    }
}
