// エラーを自宅 LXC の Bugsink（Sentry 互換）へ送る設定。Sentry Unity SDK の「Programmatic Configuration」
// （https://docs.sentry.io/platforms/unity/configuration/options/programmatic-configuration/）。
// SDK が Unity のエラー・例外（Application.logMessageReceived）と iOS ネイティブのクラッシュ（同梱の sentry-cocoa）を拾い、
// 送れないときは端末に溜めて次の起動で送る（設定 asset の EnableOfflineCaching。既定で有効）。
// 設定の asset（Assets/Resources/Sentry/）はビルド時に BuildIOS.EnsureSentry が作る。
//
// 発話や返答の本文は送らない。Debug.Log* に書かないこと（Sentry はログをブレッドクラムとして送る）。
using System;
using Sentry.Unity;
using SrdCompanion.Chatdoll;
using UnityEngine;

namespace SrdCompanion
{
    public class SrdcSentryConfig : SentryOptionsConfiguration
    {
        // Bugsink の「srdcompanion-app」プロジェクト（deploy/README.md の初回設定で作ったもの）。DSN の鍵は送信先を示すだけの公開値（LAN 内専用、Sentry の DSN と同じ扱い）
        const string PublicKey = "85b712ec9df04567b19e7c74f5af3cb1";
        const int ProjectId = 1;
        const int Port = 8000;
        public const string DefaultHost = "srdcompanion.local";

        public static string DsnFor(string host) => $"http://{PublicKey}@{host}:{Port}/{ProjectId}";

        public override void Configure(SentryUnityOptions options)
        {
            if (!Application.isPlaying) return; // ビルド時にも呼ばれる。ビルド時の DSN は設定 asset の既定ホストのもの（BuildIOS.EnsureSentry）
            // 接続先と同じホスト（srdcompanion.local か、つながった方の IP）。mDNS が引けない環境でも届くように
            string host;
            try { host = new Uri(AppSettings.BackendUrl).Host; }
            catch (Exception) { host = DefaultHost; }
            options.Dsn = DsnFor(host);
            options.SendDefaultPii = false;
            options.AttachScreenshot = false;
            options.AttachViewHierarchy = false;
            // ChatdollKit は認識した発話と返事を Debug.Log に書き（SpeechListenerBase、LLMContentProcessor）、合成する文と SSE の生データを
            // Debug.LogWarning に書く（SpeechSynthesizerBase の cacheKey、AIAvatarKitService の Deserialize error）。Sentry は既定でこれらを
            // ブレッドクラムにしてエラーと一緒に送るので、Log と Warning はブレッドクラムにしない（Error は残す）
            options.AddBreadcrumbsForLogType[LogType.Log] = false;
            options.AddBreadcrumbsForLogType[LogType.Warning] = false;
            options.Release = $"srdcompanion@{Application.version}";
#if SRDC_E2E
            // e2e（シミュレータ）: 自宅には送らず、CI の WireMock に送る。ci/e2e/app-errors.py が、届いたこと（起動ごとのセッション）と、
            // エラーと例外が 0 件であることを判定し、アプリのログを時刻順に出す
            var e2eDsn = Environment.GetEnvironmentVariable("SRDC_E2E_SENTRY_DSN");
            if (string.IsNullOrEmpty(e2eDsn))
            {
                options.Enabled = false;
                Debug.LogError("SRDC_E2E_SENTRY_DSN が無い（e2e のエラーの判定ができない）");
                return;
            }
            options.Dsn = e2eDsn;
            // アプリのログ（Debug.Log を含む）も Sentry の Logs（https://docs.sentry.io/platforms/unity/logs ）で WireMock に送る。
            // シミュレータの統合ログでは Debug.Log が <private> で伏せられるので、e2e が落ちたときにアプリの経路を追うのに使う（判定には使わない）
            options.EnableLogs = true;
            options.CaptureStructuredLogsForLogType[LogType.Log] = true;
#endif
        }
    }
}
