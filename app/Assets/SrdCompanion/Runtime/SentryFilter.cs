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

        const string DeserializeError = "Deserialize error: ";

        public override void Configure(SentryUnityOptions options)
        {
            options.SetBeforeSend((sentryEvent, _) =>
            {
                var message = sentryEvent.Message?.Formatted ?? sentryEvent.Message?.Message;
                return message != null && System.Array.Exists(Canceled, message.StartsWith) ? null : sentryEvent;
            });
            // ChatdollKit の AIAvatarKitService.ReceiveData は、SSE の 1 行が 2 回の受信に分かれると、JSON として
            // 解釈できなかった行（返答の文の一部）を、この警告に出す。警告は構造化ログとして Sentry に送られ、会話の本文を
            // 送らない決まり（docs/delivery.md の「ログ収集」）に反するので、この警告だけを送らない。
            options.SetBeforeSendLog(log => log.Message.StartsWith(DeserializeError, System.StringComparison.Ordinal) ? null : log);
        }
    }
}
