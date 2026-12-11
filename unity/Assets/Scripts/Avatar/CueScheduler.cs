// バックエンドの Cue（発話開始からの相対時刻つき）を、相手の声が実際に鳴り始めた時刻に合わせて順に発火する。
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
        /// <summary>声が鳴っているか</summary>
        public bool Speaking => _startedAt >= 0;
        /// <summary>声が鳴り始めてからの ms（鳴っていなければ 0）</summary>
        public float ElapsedMs => _startedAt < 0 ? 0 : (Time.realtimeSinceStartup - _startedAt) * 1000f;

        readonly List<Cue> _pending = new List<Cue>();
        float _startedAt = -1;

        /// <summary>新しい返答が始まった。前の返答の残りは捨てる</summary>
        public void BeginReply(int replyId)
        {
            if (ReplyId == replyId) return;
            ReplyId = replyId;
            _pending.Clear();
            _startedAt = -1;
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
            _startedAt = Time.realtimeSinceStartup;
            SpeechStarted?.Invoke(replyId);
        }

        public void NotifySpeechEnded(int replyId, bool interrupted)
        {
            if (replyId != ReplyId) return;
            // 推定より早く声が終わったときの残りは出さない（無音で表情だけ変わるのを避ける）
            _pending.Clear();
            _startedAt = -1;
            SpeechEnded?.Invoke(replyId, interrupted);
        }

        /// <summary>割り込み・切断。未発火の Cue を捨てる</summary>
        public void Cancel()
        {
            var id = ReplyId;
            var wasSpeaking = Speaking;
            _pending.Clear();
            _startedAt = -1;
            ReplyId = -1;
            if (wasSpeaking) SpeechEnded?.Invoke(id, true);
        }

        void Update()
        {
            if (_startedAt < 0 || _pending.Count == 0) return;
            float now = ElapsedMs;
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
