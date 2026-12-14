using System.Threading;
using ChatdollKit.Dialog;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    // ChatdollKit の AIAvatar が吹き出しに渡す文（利用者の発言と、返答の文ごと）を、CompanionScreen の会話に載せる。
    // AIAvatar の UserMessageWindow と CharacterMessageWindow は MessageWindowBase の派生を受け取る決まりなので、
    // その口で受ける。会話は履歴として残すので、Hide では消さない。
    public sealed class ScreenMessageWindow : MessageWindowBase
    {
        [SerializeField] CompanionScreen screen;
        [SerializeField] bool isUser;

        public override void Show(string prompt = null)
        {
        }

        public override void Hide()
        {
        }

        public override UniTask ShowMessageAsync(string message, CancellationToken token)
        {
            if (isUser) screen.ShowUserMessage(message);
            else screen.ShowAvatarSentence(message);
            return UniTask.CompletedTask;
        }

        public override UniTask SetMessageAsync(string message, CancellationToken token)
        {
            return ShowMessageAsync(message, token);
        }
    }
}
