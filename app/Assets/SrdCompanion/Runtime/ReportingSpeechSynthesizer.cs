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
    //
    // バックエンドは選んだ声を覚えないので、文ごとの要求の全部に、いま選んでいる声の ID を style_info の voice で付ける。
    public sealed class ReportingSpeechSynthesizer : AIAvatarKitSpeechSynthesizer
    {
        [SerializeField] CompanionScreen screen;

        // 声の ID（Aniwaffle の builtin_voice_NNN）。空なら voice を付けず、バックエンドの既定の声で合成される。
        public string VoiceId { get; set; }

        // 基底は合成した音声を「文と parameters」で覚えて使い回す。声の ID はそこに入らず、声を替えても同じ文は前の声のまま
        // 鳴るので、覚えるときの名前に声の ID を足す。
        protected override string GetCacheKey(string text, Dictionary<string, object> parameters)
        {
            return $"{base.GetCacheKey(text, parameters)}_{VoiceId}";
        }

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var clip = await RequestAsync(text, parameters, VoiceId, token);
            if (clip == null && !token.IsCancellationRequested && !string.IsNullOrWhiteSpace(text))
            {
                screen.State.RaiseError("声を作れませんでした。返事は文字で表示しています。", "POST /synthesize が失敗した（理由はログの Error occured while processing AIAvatarKit text-to-speech）");
            }
            return clip;
        }

        // 試し聞き: 指定した声で 1 文を合成する。失敗の出し方は返答の声と同じ。
        public async UniTask<AudioClip> SynthesizeSampleAsync(string text, string voiceId, CancellationToken token)
        {
            var clip = await RequestAsync(text, new Dictionary<string, object>(), voiceId, token);
            if (clip == null && !token.IsCancellationRequested)
            {
                screen.State.RaiseError("試し聞きの声を作れませんでした。もう一度選んでください。", "POST /synthesize が失敗した（試し聞き。理由はログの Error occured while processing AIAvatarKit text-to-speech）");
            }
            return clip;
        }

        async UniTask<AudioClip> RequestAsync(string text, Dictionary<string, object> parameters, string voiceId, CancellationToken token)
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
            var styleInfo = new Dictionary<string, object>();
            if (parameters.TryGetValue("style", out var style) && !string.IsNullOrEmpty(style as string))
            {
                styleInfo["styled_text"] = $"[face:{style}]";
            }
            if (!string.IsNullOrEmpty(voiceId)) styleInfo["voice"] = voiceId;
            if (styleInfo.Count > 0) data["style_info"] = styleInfo;

            return await DownloadAudioClipAsync(EndpointUrl, System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data)), headers, token);
        }
    }
}
