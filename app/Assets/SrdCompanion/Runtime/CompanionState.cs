using System;
using System.Collections.Generic;

namespace SrdCompanion
{
    // 画面に出すものの、ただ 1 つの状態。入力は正規の口だけから受ける（ChatdollKit の DialogProcessor.Status と
    // OnErrorAsync、吹き出しの MessageWindowBase、SpeechAnalyzerListener の種類つきの出来事、アバターの読み込みの失敗）。
    // 画面（CompanionScreen）は、変わったことを Changed で受けて描き直す。
    public sealed class CompanionState
    {
        public enum Phase
        {
            Starting,
            Listening,
            Thinking,
            Speaking,
        }

        public enum Speaker
        {
            User,
            Avatar,
        }

        public sealed class Message
        {
            public Speaker Speaker;
            public string Text;
        }

        public Phase Current { get; private set; } = Phase.Starting;
        public List<Message> Conversation { get; } = new();
        // 最後の失敗の、内部の詳しい文（確認用の画面にだけ出す）。利用者には ErrorMessage の短い文を画面に出す。
        public string LastError { get; private set; }
        // 利用者に読ませる最後の失敗の短い文。画面の字幕の中に、利用者の次の発言まで出す。
        public string ErrorMessage { get; private set; }
        bool errorShownThisTurn;
        // 確認用の画面に出す値（マイクの許可、音量、エンジン、ELF-MN1 の接続など）。名前ごとに最新の値だけを持つ。
        public SortedDictionary<string, string> Diagnostics { get; } = new();

        public event Action Changed;
        public event Action<string> ErrorRaised;

        public void SetPhase(Phase phase)
        {
            if (phase == Current) return;
            Current = phase;
            Changed?.Invoke();
        }

        public void AddUserMessage(string text)
        {
            Conversation.Add(new Message { Speaker = Speaker.User, Text = text });
            errorShownThisTurn = false;
            ErrorMessage = null;
            Changed?.Invoke();
        }

        // 返答は文ごとに届くので、利用者の発言のあとの最初の文で新しい吹き出しを作り、続きはそこに足す。
        public void AddAvatarSentence(string text)
        {
            var last = Conversation.Count > 0 ? Conversation[^1] : null;
            if (last != null && last.Speaker == Speaker.Avatar)
            {
                last.Text += text;
            }
            else
            {
                Conversation.Add(new Message { Speaker = Speaker.Avatar, Text = text });
            }
            Changed?.Invoke();
        }

        // 声の合成の失敗は返答の文ごとに来るので、同じ失敗は、利用者の次の発言まで 1 回だけ知らせる。
        public void RaiseError(string message, string detail)
        {
            if (detail == LastError && errorShownThisTurn) return;
            LastError = detail;
            ErrorMessage = message;
            errorShownThisTurn = true;
            ErrorRaised?.Invoke(message);
            Changed?.Invoke();
        }

        public void SetDiagnostic(string name, string value)
        {
            if (Diagnostics.TryGetValue(name, out var old) && old == value) return;
            Diagnostics[name] = value;
            Changed?.Invoke();
        }
    }
}
