// Aniwaffle の囲みタグ（<whisper>…</whisper> など）を、ChatdollKit が切った文ごとに閉じる。
// Waffle TTS は閉じていない囲みタグがあると要求ごと拒む（声が出ない）。ChatdollKit は「。」などで文に切ってから
// 1文ずつ合成するので、LLM が <happy>…。…</happy> のように文をまたいで囲むと、切った文の片方は閉じず、もう片方は開きが無い。
// そこで、開いたままのタグを文の終わりで閉じ、次の文の頭で開き直す（囲みの効き目は文をまたいでも保つ）。
// 対応する開きが無い閉じタグは捨て、内側で閉じ忘れたものは外側を閉じる前に閉じる。
// 以前のバックエンドの balanceTags（backend/src/cues/text.ts）と同じ規則を、文をまたぐ形にしたもの。
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace SrdCompanion.Chatdoll
{
    public sealed class WaffleSpanTags
    {
        static readonly Regex Tag = new(@"<(/?)([a-z][a-z:]*)>");
        static readonly Regex Empty = new(@"<([a-z][a-z:]*)>(\s*)</\1>");

        readonly List<string> _open = new();

        /// <summary>返事の最初の文の前に呼ぶ（前の返事の開いたままのタグを持ち越さない）</summary>
        public void Reset() => _open.Clear();

        /// <summary>1文を、開きと閉じのそろった形にする。開いたままのタグは次の文に持ち越す</summary>
        public string Balance(string sentence)
        {
            var stack = new List<string>(_open);
            var sb = new StringBuilder();
            foreach (var name in _open) sb.Append('<').Append(name).Append('>');
            var last = 0;
            foreach (Match m in Tag.Matches(sentence))
            {
                sb.Append(sentence, last, m.Index - last);
                last = m.Index + m.Length;
                var name = m.Groups[2].Value;
                if (m.Groups[1].Length == 0)
                {
                    stack.Add(name);
                    sb.Append(m.Value);
                    continue;
                }
                var i = stack.LastIndexOf(name);
                if (i < 0) continue;
                while (stack.Count > i + 1)
                {
                    sb.Append("</").Append(stack[stack.Count - 1]).Append('>');
                    stack.RemoveAt(stack.Count - 1);
                }
                stack.RemoveAt(i);
                sb.Append(m.Value);
            }
            sb.Append(sentence, last, sentence.Length - last);
            _open.Clear();
            _open.AddRange(stack);
            for (var k = stack.Count - 1; k >= 0; k--) sb.Append("</").Append(stack[k]).Append('>');
            return Empty.Replace(sb.ToString(), "$2");
        }
    }
}
