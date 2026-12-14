using System.Collections.Generic;
using System.Threading;
using ChatdollKit.SpeechSynthesizer;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    // ChatdollKit の AIAvatarKitSpeechSynthesizer は、POST /synthesize に失敗すると LogError に出して null を返すだけで、
    // DialogProcessor.OnErrorAsync には届かない。継承して、取り消しと空の文の場合を除いた null を、声を作れなかった
    // 失敗として画面に出す。
    public sealed class ReportingSpeechSynthesizer : AIAvatarKitSpeechSynthesizer
    {
        [SerializeField] CompanionScreen screen;

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var clip = await base.DownloadAudioClipAsync(text, parameters, token);
            if (clip == null && !token.IsCancellationRequested && !string.IsNullOrWhiteSpace(text))
            {
                screen.State.RaiseError("声を作れませんでした。返事は文字で表示しています。", "POST /synthesize が失敗した（理由はログの Error occured while processing AIAvatarKit text-to-speech）");
            }
            return clip;
        }
    }
}
