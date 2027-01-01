using Sentry;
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

        // ChatdollKit の AIAvatarKitStreamDownloadHandler は、aiavatar が返した error の JSON を、そのまま
        // このメッセージに付けて LogError に出す。JSON は context_id（会話の鍵）と session_id を含む（SRDCOMPANION-APP-B）。
        // イベントは、失敗が起きたことを残すために送り、メッセージだけを固定の文字列に置き換える。
        // 構造化ログは、SentryLog の Message が init 専用で書き換えられないので、送らない。
        const string AIAvatarKitError = "Error in AIAvatarKit: ";
        const string AIAvatarKitErrorTitle = "Error in AIAvatarKit";

        // ChatdollKit の ModelController.ResetLayers は、待機の動きや身振りが替わるたびに、1 番以降のすべてのレイヤーに
        // CrossFadeInFixedTime を呼ぶ。AnimatorBuilder が作る 2 つの同期レイヤー（家具と表情）は、ベースのレイヤーの状態に従い、
        // 自分の状態へは遷移できないので、Unity がそのたびにこの警告を 2 件出す（ビルド 825 では、約 2 時間で 972 件）。
        // ResetLayers は private で、レイヤーを除く手段が無い。ほかの警告が埋もれないように、この警告だけを送らない。
        const string SyncedLayer = "Calling Animator.GotoState on Synchronize layer";

        public override void Configure(SentryUnityOptions options)
        {
            options.SetBeforeSend((sentryEvent, _) =>
            {
                var message = sentryEvent.Message?.Formatted ?? sentryEvent.Message?.Message;
                if (message == null)
                {
                    return sentryEvent;
                }
                if (System.Array.Exists(Canceled, message.StartsWith))
                {
                    return null;
                }
                if (message.StartsWith(AIAvatarKitError, System.StringComparison.Ordinal))
                {
                    sentryEvent.Message = new SentryMessage { Message = AIAvatarKitErrorTitle };
                }
                return sentryEvent;
            });
            // ChatdollKit の AIAvatarKitService.ReceiveData は、SSE の 1 行が 2 回の受信に分かれると、JSON として
            // 解釈できなかった行（返答の文の一部）を、この警告に出す。警告は構造化ログとして Sentry に送られ、会話の本文を
            // 送らない決まり（docs/delivery.md の「ログ収集」）に反するので、この警告だけを送らない。
            options.SetBeforeSendLog(log =>
                log.Message.StartsWith(DeserializeError, System.StringComparison.Ordinal)
                || log.Message.StartsWith(AIAvatarKitError, System.StringComparison.Ordinal)
                || log.Message.StartsWith(SyncedLayer, System.StringComparison.Ordinal)
                    ? null
                    : log);
        }
    }
}
