using System;
using UnityEngine;

namespace SrdCompanion
{
    // Sentry の Unity SDK は、溜めたログをアプリが終わるときにしか送り出さず、構造化ログは最大 5 秒まとめてから
    // 送る。iOS のアプリは終わらずに背景で止められるので、背景に回るときに送り出し、閉じる直前のログも届ける。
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
