// 会話の失敗（VoiceError、ServerError、切断）を Sentry のイベントにする。e2e が数えているのと同じ3つ。
// 文字列はエラーの理由とコードだけで、発話や返答の本文は含まない。
using Sentry;
// Unity では Sentry.Unity.SentrySdk を使う（Sentry.SentrySdk は SDK の内部用で見えない）
using SentrySdk = Sentry.Unity.SentrySdk;

namespace SrdCompanion
{
    public static class ErrorReporter
    {
        public static void Attach(VoiceSession v)
        {
            v.VoiceError += msg => Capture(SentryLevel.Error, "voice_error", msg);
            v.ServerError += (code, msg) => Capture(SentryLevel.Error, "server_error", $"{code}: {msg}", code);
            // 切断は再接続で戻ることが多いので warning。続けば Bugsink で件数が見える
            v.Disconnected += reason => Capture(SentryLevel.Warning, "disconnected", reason);
            v.StateChanged += s => SentrySdk.AddBreadcrumb($"state {s}", "voice");
        }

        static void Capture(SentryLevel level, string kind, string message, string code = null)
        {
            if (!SentrySdk.IsEnabled) return;
            SentrySdk.CaptureMessage($"{kind}: {message}", scope =>
            {
                scope.SetTag("kind", kind);
                if (!string.IsNullOrEmpty(code)) scope.SetTag("server_code", code);
                scope.SetTag("backend_host", SafeHost());
                // 同じ種類・同じコードを1つの issue にまとめる（理由の文字列は毎回違うことがある）
                scope.SetFingerprint(new[] { kind, code ?? "" });
            }, level);
        }

        static string SafeHost()
        {
            try { return new System.Uri(AppSettings.BackendUrl).Host; }
            catch (System.Exception) { return ""; }
        }
    }
}
