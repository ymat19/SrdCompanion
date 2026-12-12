// ChatdollKit の MessageWindowBase（公式の差し込み口）を、SwiftUI の吹き出し（CompanionHud 経由）につなぐ。
// AIAvatar.UserMessageWindow に user、CharacterMessageWindow に character を入れる（BuildIOS がシーンで設定する）。
using System;
using System.Text.RegularExpressions;
using System.Threading;
using ChatdollKit.Dialog;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    public class SwiftUIMessageWindow : MessageWindowBase
    {
        public enum Role { User, Character }
        public Role role;
        public CompanionHud hud;

        // ChatdollKit は待ち受け中に Show("Listening...") を呼ぶ。SwiftUI はマイクの表示で示すので、文字は出さない
        public override void Show(string prompt = null) { }
        public override void Hide() { }

        public override UniTask ShowMessageAsync(string message, CancellationToken token)
        {
            Forward(message);
            return UniTask.CompletedTask;
        }

        public override UniTask SetMessageAsync(string message, CancellationToken token)
        {
            Forward(message);
            return UniTask.CompletedTask;
        }

        // 声のためのタグ（ChatdollKit が残す <happy>…</happy> などの山かっこのタグ、退避した音タグ {laughing}、[face:…] などの角かっこのタグ）。吹き出しには出さない
        static readonly Regex VoiceTags = new(@"<[^<>]*>|\{[a-z_]+\}|\[[^\[\]]*\]", RegexOptions.Compiled);

        void Forward(string message)
        {
            if (role == Role.Character && message != null) message = VoiceTags.Replace(message, "").Trim();
            if (hud == null) throw new InvalidOperationException($"{name}: hud が無い（BuildIOS が入れる）");
            if (role == Role.User) hud.ShowUser(message);
            else hud.ShowReply(message);
        }
    }
}
