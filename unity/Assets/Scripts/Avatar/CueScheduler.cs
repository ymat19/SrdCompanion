// バックエンドの Cue（返答の音声の先頭からの時刻つき）を、音声の再生位置に合わせて順に発火する。
// 時計は再生側（Clock = VoiceSession.PlaybackMs）の1本だけ。TTS が途切れれば止まり、フレームが詰まってもずれない。
// 表情・口パク（このフォルダ）と身振り・姿勢（Motion）の両方がここを購読する。
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    public class CueScheduler : MonoBehaviour
    {
        /// <summary>Cue の時刻になった（メインスレッド）</summary>
        public event Action<Cue> CueStarted;
        /// <summary>返答の声が鳴り始めた（replyId）</summary>
        public event Action<int> SpeechStarted;
        /// <summary>返答の声が止んだ（replyId, 割り込まれたか）。未発火の Cue は捨てる</summary>
        public event Action<int, bool> SpeechEnded;

        /// <summary>今の返答。-1 なら無し</summary>
        public int ReplyId { get; private set; } = -1;
        /// <summary>今の返答の再生位置（ms）を返す時計。AvatarRig が VoiceSession.PlaybackMs をつなぐ</summary>
        public Func<float> Clock;
        /// <summary>声が鳴っているか</summary>
        public bool Speaking { get; private set; }
        /// <summary>今の返答の再生位置（ms）。鳴っていなければ負。時計はフレームごとに1回だけ読む</summary>
        public float ElapsedMs
        {
            get
            {
                if (!Speaking || Clock == null) return -1f;
                if (_clockFrame != Time.frameCount)
                {
                    _clockFrame = Time.frameCount;
                    _clockMs = Clock();
                }
                return _clockMs;
            }
        }

        readonly List<Cue> _pending = new List<Cue>();
        int _clockFrame = -1;
        float _clockMs;

        /// <summary>新しい返答が始まった。前の返答の残りは捨てる</summary>
        public void BeginReply(int replyId)
        {
            if (ReplyId == replyId) return;
            ReplyId = replyId;
            _pending.Clear();
            Speaking = false;
        }

        /// <summary>Cue を受け取った。声が鳴る前でも後でもよい（atMs は声の開始から）</summary>
        public void AddCues(int replyId, Cue[] cues)
        {
            if (cues == null || cues.Length == 0) return;
            if (replyId != ReplyId) BeginReply(replyId);
            _pending.AddRange(cues);
            _pending.Sort((a, b) => a.atMs.CompareTo(b.atMs));
        }

        public void NotifySpeechStarted(int replyId)
        {
            if (replyId != ReplyId) BeginReply(replyId);
            Speaking = true;
            _clockFrame = -1;
            SpeechStarted?.Invoke(replyId);
        }

        public void NotifySpeechEnded(int replyId, bool interrupted)
        {
            if (replyId != ReplyId) return;
            // 推定より早く声が終わったときの残りは出さない（無音で表情だけ変わるのを避ける）
            _pending.Clear();
            Speaking = false;
            SpeechEnded?.Invoke(replyId, interrupted);
        }

        /// <summary>割り込み・切断。未発火の Cue を捨てる</summary>
        public void Cancel()
        {
            var id = ReplyId;
            var wasSpeaking = Speaking;
            _pending.Clear();
            Speaking = false;
            ReplyId = -1;
            if (wasSpeaking) SpeechEnded?.Invoke(id, true);
        }

        void Update()
        {
            if (!Speaking || _pending.Count == 0) return;
            float now = ElapsedMs;
            if (now < 0) return;
            int n = 0;
            while (n < _pending.Count && _pending[n].atMs <= now) n++;
            if (n == 0) return;
            var due = _pending.GetRange(0, n);
            _pending.RemoveRange(0, n);
            foreach (var c in due) Fire(c);
        }

        void Fire(Cue c)
        {
            try { CueStarted?.Invoke(c); }
            catch (Exception e) { Debug.LogException(e); }
        }
    }
}
