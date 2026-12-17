using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // Sentry の Unity SDK は、溜めたログをアプリが終わるときにしか送り出さず、構造化ログは最大 5 秒まとめてから
    // 送る。iOS のアプリは終わらずにバックグラウンドで止められるので、バックグラウンドに回るときに送り出し、閉じる直前のログも届ける。
    // SDK の設定に、バックグラウンドに回るときに送り出すものはない（docs.sentry.io/platforms/unity/configuration/options の
    // ShutdownTimeout は終わるときだけ、FlushTimeout は Flush を呼んだときだけ。platforms/unity/logs にも記述がない）。
    // OnApplicationPause を使わないのは、Behavior in Background が Custom のとき iOS では送られないため（SrdSentryFlush.mm）。
    //
    // SentrySdk.Flush(TimeSpan) を使わないのは、メインスレッドを最大 Timeout 止め、その間に前面に戻ると、聞き取りの再開と
    // ELF-MN1 を Normal に戻す処理が遅れるため。FlushAsync をスレッドプールで始め、メインスレッドでは完了を待たない。
    public sealed class SentryFlushOnBackground : MonoBehaviour
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

        delegate void StateCallback(int background, ulong task);

        // ネイティブに渡した関数ポインタが GC で回収されないよう、static に保持する。
        static readonly StateCallback Callback = OnStateChanged;

        static SentryFlushOnBackground instance;

        // 前の Flush が終わってから次の Flush を始めるよう、つなぐ。読み書きはメインスレッドだけで行う。
        static Task last = Task.CompletedTask;

        void Awake()
        {
            instance = this;
            // 前面のフレームでは LateUpdate を呼ばせない。
            enabled = false;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSentryFlush_SetCallback(Callback);
#endif
        }

        // SrdSentryFlush.mm が、didEnterBackground と willEnterForeground の observer からメインキューに積み、メインスレッドで呼ぶ。
        [AOT.MonoPInvokeCallback(typeof(StateCallback))]
        static void OnStateChanged(int background, ulong task)
        {
            if (instance == null)
            {
                EndTask(task);
                return;
            }
            if (background == 0)
            {
                instance.enabled = false;
                return;
            }
            // SrdSpeech.swift のログは、次のフレームの SpeechAnalyzerListener.Update で Debug.Log になる。
            // バックグラウンドでフレームが回ったら、その LateUpdate でもう 1 回だけ Flush し、その行も送る。
            instance.enabled = true;
            StartFlush("didEnterBackground", task);
        }

        // バックグラウンドに回ってから最初のフレームでだけ呼ばれる。回数を 1 回にするのは、バックグラウンドでフレームが
        // 回り続けたときに、Flush と、Flush が出すログの行が増え続けないようにするため。2 回目以降のフレームで出た行は、
        // main と同じく 5 秒ごとの定期の送信で送る。
        void LateUpdate()
        {
            enabled = false;
#if UNITY_IOS && !UNITY_EDITOR
            // willEnterForeground のブロックより先に、前面に戻ったフレームが回った場合は始めない。
            // SrdSentryFlush_InBackground は、observer の中で同期に書き換えられる。
            if (SrdSentryFlush_InBackground() == 0)
                return;
            StartFlush("バックグラウンドのフレーム", SrdSentryFlush_BeginTask());
#endif
        }

        static void StartFlush(string reason, ulong task)
        {
            // この行より前に出したログを、この Flush で送る。
            Debug.Log($"[SentryFlush] Flush を始める（{reason}）");
            var stopwatch = Stopwatch.StartNew();
            last = last
                .ContinueWith(_ => Sentry.Unity.SentrySdk.FlushAsync(Timeout), TaskScheduler.Default)
                .Unwrap()
                .ContinueWith(flush =>
                {
                    try
                    {
                        Debug.Log($"[SentryFlush] Flush が戻った（{reason}）: {stopwatch.ElapsedMilliseconds} ms"
                            + $"（タイムアウト {Timeout.TotalMilliseconds} ms、{flush.Status}）");
                    }
                    finally
                    {
                        EndTask(task);
                    }
                }, TaskScheduler.Default);
        }

        static void EndTask(ulong task)
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdSentryFlush_EndTask(task);
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdSentryFlush_SetCallback(StateCallback callback);

        [DllImport("__Internal")]
        static extern ulong SrdSentryFlush_BeginTask();

        [DllImport("__Internal")]
        static extern int SrdSentryFlush_InBackground();

        [DllImport("__Internal")]
        static extern void SrdSentryFlush_EndTask(ulong task);
#endif
    }
}
