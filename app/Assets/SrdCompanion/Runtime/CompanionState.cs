using System;
using System.Collections.Generic;

namespace SrdCompanion
{
    // 画面に出すものの、ただ 1 つの状態。入力は、次のイベントとコールバックだけから受ける（ChatdollKit の DialogProcessor.Status と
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
            // 発言か、返答の最初の文が来た時刻。
            public readonly DateTime At = DateTime.Now;
        }

        public Phase Current { get; private set; } = Phase.Starting;
        public List<Message> Conversation { get; } = new();
        // 最後の失敗の、内部の詳しい文。RaiseError が、同じ失敗を 2 回知らせないよう比べるためにだけ使い、ログには出さない。
        // 利用者には ErrorMessage の短い文を画面に出す。
        public string LastError { get; private set; }
        // 利用者に読ませる最後の失敗の短い文。画面の字幕の中に、利用者の次の発言か、アバターの次の返答まで出す。
        public string ErrorMessage { get; private set; }
        bool errorShownThisTurn;
        // 確認用の値（マイクの許可、音量、エンジン、ELF-MN1 の接続など）。名前ごとに最新の値だけを持ち、CompanionScreen が
        // 一定の間隔でログに出す。
        public SortedDictionary<string, string> Diagnostics { get; } = new();

        public event Action Changed;

        // Item 84: 返答を止めたとき、バックエンドの会話の文脈を、利用者が聞いた範囲に合わせるための値。次の要求の metadata で送る。
        // 利用者が聞いた返答は、再生を始めた文までを画面の吹き出しに足すので、吹き出しの文が聞いた範囲と同じになる。
        // 利用者の発話の要求（GetPayloads）にだけ付け、その要求のストリームが成功して終わるまで（CommitRequestMetadata）持ち越す。
        // 返答の最初の文で消すと、自分から話す合図の返答や、エラーと空の返答で、バックエンドに渡る前に消える。
        // 渡した要求が失敗したときは、次の要求でもう一度送る。割り込んだ発言への応答を聞く前に、さらに話すことがあるため。
        string unansweredRequest;
        bool unansweredSent;
        string heardReply;
        string sentUnanswered;
        string sentHeard;

        // 返答を止める割り込み（AIAvatar.OnBargeIn が StopChatAsync を呼ぶとき）で呼ぶ。
        // 最後が返答の吹き出しなら、利用者が途中まで聞いた返答として覚える。最後が利用者の発言なら、返答を 1 文も再生する前に
        // 取り消した発言として覚える。取り消した発言が続けて取り消されたときは、前の発言に続けて 1 つにする。
        public void NoteReplyStopped()
        {
            var last = Conversation.Count > 0 ? Conversation[^1] : null;
            if (last == null || string.IsNullOrEmpty(last.Text)) return;
            if (last.Speaker == Speaker.Avatar)
            {
                heardReply = last.Text;
            }
            else
            {
                unansweredRequest = unansweredSent && !string.IsNullOrEmpty(unansweredRequest) ? unansweredRequest + "\n" + last.Text : last.Text;
                unansweredSent = false;
            }
        }

        // 次の要求の metadata。何も無ければ null。
        public Dictionary<string, string> TakeRequestMetadata()
        {
            if (string.IsNullOrEmpty(unansweredRequest) && string.IsNullOrEmpty(heardReply)) return null;
            var metadata = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(unansweredRequest))
            {
                metadata["unanswered_request"] = unansweredRequest;
                unansweredSent = true;
            }
            if (!string.IsNullOrEmpty(heardReply)) metadata["heard_reply"] = heardReply;
            sentUnanswered = unansweredRequest;
            sentHeard = heardReply;
            return metadata;
        }

        // TakeRequestMetadata で付けた要求のストリームが、成功して終わったときに呼ぶ。バックエンドに渡った値を消す。
        // 渡したあとに NoteReplyStopped が更新した値（別の文字列）は残す。
        public void CommitRequestMetadata()
        {
            if (sentUnanswered != null && ReferenceEquals(unansweredRequest, sentUnanswered))
            {
                unansweredRequest = null;
                unansweredSent = false;
            }
            if (sentHeard != null && ReferenceEquals(heardReply, sentHeard)) heardReply = null;
            sentUnanswered = null;
            sentHeard = null;
        }

        public void SetPhase(Phase phase)
        {
            if (phase == Current) return;
            Current = phase;
            Changed?.Invoke();
        }

        public void AddUserMessage(string text)
        {
            Conversation.Add(new Message { Speaker = Speaker.User, Text = text });
            ClearError();
            Changed?.Invoke();
        }

        void ClearError()
        {
            errorShownThisTurn = false;
            ErrorMessage = null;
        }

        // 返答は文ごとに届くので、利用者の発言のあとの最初の文で新しい吹き出しを作り、続きはそこに足す。
        // 自分から話すとき（ProactiveSpeech の合図）は、"$" で始まる要求が利用者の吹き出しを出さず、直前がキャラの吹き出しのままなので、
        // 次の文で新しい吹き出しを作るよう BeginAvatarMessage で指示する。
        bool beginNewAvatarMessage;

        public void BeginAvatarMessage()
        {
            beginNewAvatarMessage = true;
            ClearError();
            Changed?.Invoke();
        }

        public void AddAvatarSentence(string text)
        {
            // 声の失敗（ErrorKeepsReply）を残すのは、文の合成の失敗が、その文がここに届く前に来ることがあるため。
            if (!ErrorKeepsReply) ErrorMessage = null;
            var last = Conversation.Count > 0 ? Conversation[^1] : null;
            if (last != null && last.Speaker == Speaker.Avatar && !beginNewAvatarMessage)
            {
                last.Text += text;
            }
            else
            {
                Conversation.Add(new Message { Speaker = Speaker.Avatar, Text = text });
                beginNewAvatarMessage = false;
            }
            Changed?.Invoke();
        }

        // 声の合成の失敗は返答の文ごとに来るので、同じ失敗は、利用者の次の発言まで 1 回だけ知らせる。
        // keepsReply が true なら、返答の文が出せるので、端末の吹き出しは返答の文を出す（声の失敗。CompanionScreen.UpdateCaption）。
        public bool ErrorKeepsReply { get; private set; }

        public void RaiseError(string message, string detail, bool keepsReply = false)
        {
            if (detail == LastError && errorShownThisTurn) return;
            LastError = detail;
            ErrorMessage = message;
            ErrorKeepsReply = keepsReply;
            errorShownThisTurn = true;
            Changed?.Invoke();
        }

        // 確認用の値は画面に出さないので、Changed を出さない。音量は 0.25 秒ごとに変わり、そのたびに画面が会話の吹き出しを
        // 全部再生成していた。値を読むのは、CompanionScreen のログと、毎フレーム SetPhase に渡す PhaseOf だけである。
        public void SetDiagnostic(string name, string value)
        {
            Diagnostics[name] = value;
        }
    }
}
