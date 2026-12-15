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
        // 最後の失敗の、内部の詳しい文（ログにだけ出す）。利用者には ErrorMessage の短い文を画面に出す。
        public string LastError { get; private set; }
        // 利用者に読ませる最後の失敗の短い文。画面の字幕の中に、利用者の次の発言まで出す。
        public string ErrorMessage { get; private set; }
        bool errorShownThisTurn;
        // 確認用の値（マイクの許可、音量、エンジン、ELF-MN1 の接続など）。名前ごとに最新の値だけを持ち、CompanionScreen が
        // 一定の間隔でログに出す。
        public SortedDictionary<string, string> Diagnostics { get; } = new();

        public event Action Changed;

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

        // 後続の発話を連結して送り直したとき（返答の音声が鳴る前）に呼ぶ。最後の利用者の発言が previous なら text に書き換え、
        // そのあとに続くアバターの吹き出し（取り消した返答の 1 文目。OnSayStart で出る）を消す。条件に合わなければ false。
        public bool ReplaceLastUserMessage(string previous, string text)
        {
            var index = Conversation.FindLastIndex(m => m.Speaker == Speaker.User);
            if (index < 0 || Conversation[index].Text != previous) return false;
            var removed = Conversation.Count - index - 1;
            Conversation[index].Text = text;
            Conversation.RemoveRange(index + 1, removed);
            if (removed > 0) UnityEngine.Debug.Log($"[CompanionState] 取り消した返答の吹き出しを {removed} 件消した");
            errorShownThisTurn = false;
            ErrorMessage = null;
            Changed?.Invoke();
            return true;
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
            Changed?.Invoke();
        }

        // 確認用の値は画面に出さないので、Changed を出さない。音量は 0.25 秒ごとに変わり、そのたびに画面が会話の吹き出しを
        // 全部作り直していた。値を読むのは、CompanionScreen のログと、毎フレーム SetPhase に渡す PhaseOf だけである。
        public void SetDiagnostic(string name, string value)
        {
            Diagnostics[name] = value;
        }
    }
}
