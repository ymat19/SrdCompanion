using System.Collections.Generic;
using System.Threading;
using ChatdollKit.SpeechSynthesizer;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace SrdCompanion
{
    // ChatdollKit の AIAvatarKitSpeechSynthesizer は、POST /synthesize に失敗すると LogError に出して null を返すだけで、
    // DialogProcessor.OnErrorAsync には届かない。継承して、取り消しと空の文の場合を除いた null を、声を作れなかった
    // 失敗として画面に出す。
    //
    // また、ModelController は [face:名前] を parameters["style"] に入れて渡すが（VoicevoxSpeechSynthesizer などは
    // それで話者を替える）、AIAvatarKitSpeechSynthesizer は text と language しか送らない。要求の本文を組む処理は
    // 基底のメソッドの中にあって差し替えられないので、同じ本文に AIAvatarKit の SynthesizeRequest の style_info を
    // 足して組み直し、送信は基底の protected な DownloadAudioClipAsync(url, data, headers, token) に任せる。
    // styled_text は、AIAvatarKit の STSPipeline が LLM の返答の文をそのまま渡すのと同じ [face:名前] の形にする。
    public sealed class ReportingSpeechSynthesizer : AIAvatarKitSpeechSynthesizer
    {
        [SerializeField] CompanionScreen screen;

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var clip = await RequestAsync(text, parameters, token);
            if (clip == null && !token.IsCancellationRequested && !string.IsNullOrWhiteSpace(text))
            {
                screen.State.RaiseError("声を作れませんでした。返事は文字で表示しています。", "POST /synthesize が失敗した（理由はログの Error occured while processing AIAvatarKit text-to-speech）");
            }
            return clip;
        }

        async UniTask<AudioClip> RequestAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            if (token.IsCancellationRequested) return null;
            if (string.IsNullOrEmpty(text.Replace(" ", "").Replace("\n", "").Trim()))
            {
                Debug.LogWarning("Query for AIAvatarKit TTS is empty");
                return null;
            }

            var headers = new Dictionary<string, string> { { "Content-Type", "application/json" } };
            if (!string.IsNullOrEmpty(ApiKey)) headers.Add("Authorization", $"Bearer {ApiKey}");

            var data = new Dictionary<string, object>
            {
                { "text", text },
                { "language", parameters.ContainsKey("language") ? parameters["language"] as string : Language },
            };
            if (parameters.TryGetValue("style", out var style) && !string.IsNullOrEmpty(style as string))
            {
                data["style_info"] = new Dictionary<string, object> { { "styled_text", $"[face:{style}]" } };
            }

            return await DownloadAudioClipAsync(EndpointUrl, System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data)), headers, token);
        }
    }
}
