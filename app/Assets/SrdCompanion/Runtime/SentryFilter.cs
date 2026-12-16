using Sentry.Unity;

namespace SrdCompanion
{
    // Sentry の Unity SDK の、送る前のフィルタ（公式の「Tools > Sentry > Options Config」で作る SentryOptionsConfiguration
    // と同じもの。SentryConfig が設定の資産から参照させる）。
    public sealed class SentryFilter : SentryOptionsConfiguration
    {
        // ChatdollKit の SpeechController.Say は、読み上げの途中で会話を止めたとき（「止める」の AIAvatar.StopChat）の
        // キャンセルを、捕まえずに Debug.LogError で出す。機能の失敗ではないのに、Sentry では未解決のエラーとして
        // 数えられた（ビルド 345 の SRDCOMPANION-APP-5）。ChatdollKit の .cs は変えないので、このメッセージのイベントだけを
        // 送らない。構造化ログには残るので、調べるときは読める。
        // 声の先読みのダウンロード中に止めたときは、同じキャンセルを AIAvatarKitSpeechSynthesizer が先に捕まえて
        // LogError に出す（ビルド 346 の SRDCOMPANION-APP-6）。どちらに出るかは、どちらが先にキャンセルに気づくかで決まる。
        // 503 などの本物の失敗は UnityWebRequestException になるので、OperationCanceledException に限って落とす。
        static readonly string[] Canceled =
        {
            "Error at Say: The operation was canceled.",
            "Error occured while processing AIAvatarKit text-to-speech: System.OperationCanceledException",
        };

        // 通信が途絶したあとに切断を検出すると、AIAvatarKitStreamSpeechListener が、送信を待っていたチャンクの数だけ、
        // この warning を出す（60 秒の途絶で 362 行。docs/architecture.md）。SDK は構造化ログを抑制しないので、
        // この warning だけ、1 秒に 1 行にする。1 秒は、SDK が同じ error のイベントを抑制する時間の既定値
        // （ThrottleDedupeWindow）と同じ。方法は、SDK のサンプル（samples/unity-of-bugs の SentryOptionConfiguration.cs）の
        // SetBeforeSendLog と同じ。
        const string SendFailed = "Error sending audio data";
        System.DateTimeOffset lastSendFailedAt;

        public override void Configure(SentryUnityOptions options)
        {
            options.SetBeforeSendLog(log =>
            {
                if (!log.Message.StartsWith(SendFailed)) return log;
                if (log.Timestamp - lastSendFailedAt < System.TimeSpan.FromSeconds(1)) return null;
                lastSendFailedAt = log.Timestamp;
                return log;
            });
            options.SetBeforeSend((sentryEvent, _) =>
            {
                var message = sentryEvent.Message?.Formatted ?? sentryEvent.Message?.Message;
                return message != null && System.Array.Exists(Canceled, message.StartsWith) ? null : sentryEvent;
            });
        }
    }
}
