using System;
using UnityEngine;

namespace SrdCompanion
{
    // Sentry の Unity SDK は、溜めたログをアプリが終わるときにしか送り出さず、構造化ログは最大 5 秒まとめてから
    // 送る。iOS のアプリは終わらずにバックグラウンドで止められるので、バックグラウンドに回るときに送り出し、閉じる直前のログも届ける。
    // SDK の設定に、バックグラウンドに回るときに送り出すものはない（docs.sentry.io/platforms/unity/configuration/options の
    // ShutdownTimeout は終わるときだけ、FlushTimeout は Flush を呼んだときだけ。platforms/unity/logs にも記述がない）。
    public sealed class SentryFlushOnPause : MonoBehaviour
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

        void OnApplicationPause(bool paused)
        {
            if (paused)
            {
                Sentry.Unity.SentrySdk.Flush(Timeout);
            }
        }
    }
}
