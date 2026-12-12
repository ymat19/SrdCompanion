// ChatdollKit の MessageWindowBase（公式の差し込み口）を、SwiftUI の吹き出し（CompanionHud 経由）につなぐ。
// AIAvatar.UserMessageWindow に user、CharacterMessageWindow に character を入れる（BuildIOS がシーンで設定する）。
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

        void Forward(string message)
        {
            if (hud == null) hud = FindFirstObjectByType<CompanionHud>();
            if (hud == null) return;
            if (role == Role.User) hud.ShowUser(message);
            else hud.ShowReply(message);
        }
    }
}
