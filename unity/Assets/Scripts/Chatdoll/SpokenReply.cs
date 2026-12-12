// 返事のうち、読み上げ終えた文を数える（利用者が遮ったとき、バックエンドの /interrupted に「どこまで聞こえていたか」を渡すため）。
// 文は ChatdollKit の LLMContentProcessor が分けた単位（LLMContentItem）。その文の声（Voice）をすべて再生し終えたら「話した」とする。
// 声の再生の終わりは AudioSource の再生が止まったことで見る（ChatdollKit の Say の取り消しではない。声の後の間で遮られても、声は聞こえている）。
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ChatdollKit.Model;

namespace SrdCompanion.Chatdoll
{
    public class SpokenReply
    {
        class Sentence
        {
            public string Text;
            public HashSet<Voice> Pending;
        }

        readonly List<Sentence> _sentences = new();
        Voice _current;
        bool _currentPlayed;

        public void Reset()
        {
            _sentences.Clear();
            _current = null;
            _currentPlayed = false;
        }

        /// <summary>ChatdollKit が分けた文と、その文の声（空の声は再生されないので除く）。text はタグを含む元の文字列</summary>
        public void AddSentence(string text, IEnumerable<Voice> voices) =>
            _sentences.Add(new Sentence { Text = text, Pending = voices.Where(v => !string.IsNullOrWhiteSpace(v.Text)).ToHashSet() });

        /// <summary>声の再生が始まる前（ChatdollKit の SpeechController.OnSayStart）</summary>
        public void OnSayStart(Voice voice)
        {
            _current = voice;
            _currentPlayed = false;
        }

        /// <summary>毎フレームと、止める直前に呼ぶ。isPlaying は SpeechController.AudioSource.isPlaying</summary>
        public void Observe(bool isPlaying)
        {
            if (_current == null) return;
            if (isPlaying)
            {
                _currentPlayed = true;
                return;
            }
            if (!_currentPlayed) return; // 合成を待っているか、再生前の間
            foreach (var s in _sentences) s.Pending.Remove(_current);
            _current = null;
        }

        /// <summary>頭から順に、声をすべて再生し終えた文をつないだもの</summary>
        public string Text()
        {
            var sb = new StringBuilder();
            foreach (var s in _sentences)
            {
                if (s.Pending.Count > 0) break;
                sb.Append(s.Text);
            }
            return sb.ToString();
        }
    }
}
