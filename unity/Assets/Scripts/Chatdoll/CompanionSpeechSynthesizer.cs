// 声の合成: ChatdollKit の AIAvatarKitSpeechSynthesizer（家のバックエンドの /synthesize）そのもの。
// 合成の失敗を会話の失敗と同じように扱えるようにするため、ChatdollKit の差し込み口（SpeechSynthesizerBase の
// virtual な DownloadAudioClipAsync）で結果だけを見る。同梱の ChatdollKit は書き換えない。
// AIAvatarKitSpeechSynthesizer は通信の失敗（バックエンドの停止、トークン、Waffle の 400 など）を Debug.LogError に書いて
// null を返すだけなので（Sentry はその LogError を拾う）、ここで null を失敗として知らせる。
using System;
using System.Collections.Generic;
using System.Threading;
using ChatdollKit.SpeechSynthesizer;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class CompanionSpeechSynthesizer : AIAvatarKitSpeechSynthesizer
    {
        /// <summary>声を作れなかった（文字は出るが声が出ない）。引数は画面に出す理由</summary>
        public event Action<string> Failed;

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var clip = await base.DownloadAudioClipAsync(text, parameters, token);
            // 取り消し（割り込み）と、声にする言葉が無い文（ChatdollKit も null を返す）は失敗にしない
            if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) return clip;
            if (clip == null || clip.length <= 0) Failed?.Invoke("声を作れませんでした（音声合成の失敗）");
            return clip;
        }
    }
}
