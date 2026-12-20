using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SrdCompanion
{
    // Item 36。SpeechAnalyzer が認識した文字のうち、キャラが鳴らした返答の文に含まれる分（エコー）を除いた文字数を数える。
    // 比べ方は、両方を同じ読み（ひらがな）にそろえ、句読点と空白を除き、認識した文字を先頭から、返答の文の部分文字列として
    // 最長一致で消していき、消えなかった文字を数える（item36-echo-1220-design.md の 4.2）。
    public static class ReplyEchoMatcher
    {
        // 消す一致の最短の長さ。1 文字の一致を消すと、ひらがなの 1 文字は返答の文のどこかに必ず出るので、利用者の発話もすべて消えて、
        // 含まれない文字が常に 0 になる。1〜2 文字の一致（「して」「です」など）も返答の文に頻繁に出るので、消さずに数える。3 文字は出典のある値ではなく、自前で決めた値（設計書 4.2）。
        public const int EchoMinMatchChars = 3;

        // 比べる文字列にそろえる。読み（ひらがな）に直し、カタカナをひらがなに、全角を半角にし、文字と数字だけを残す。
        public static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var reading = Reading(text);
            try
            {
                reading = reading.Normalize(NormalizationForm.FormKC);
            }
            catch (Exception)
            {
                // IL2CPP で Normalize が使えない場合は、そのまま比べる。
            }
            var builder = new StringBuilder(reading.Length);
            foreach (var c in reading)
            {
                if (!char.IsLetterOrDigit(c)) continue;
                builder.Append(c >= 'ァ' && c <= 'ヶ' ? (char)(c - 0x60) : char.ToLowerInvariant(c));
            }
            return builder.ToString();
        }

        // normalizedText のうち、reply（返答の文を連ねた、Normalize 済みの文字列）に含まれる文字数と含まれない文字数。
        public static (int matched, int unmatched) Count(string normalizedText, string reply)
        {
            var matched = 0;
            var unmatched = 0;
            var i = 0;
            while (i < normalizedText.Length)
            {
                var length = 0;
                for (var candidate = normalizedText.Length - i; candidate >= EchoMinMatchChars; candidate--)
                {
                    if (reply.IndexOf(normalizedText.Substring(i, candidate), StringComparison.Ordinal) < 0) continue;
                    length = candidate;
                    break;
                }
                if (length == 0)
                {
                    unmatched++;
                    i++;
                }
                else
                {
                    matched += length;
                    i += length;
                }
            }
            return (matched, unmatched);
        }

        static string Reading(string text)
        {
#if UNITY_IOS && !UNITY_EDITOR
            var buffer = new byte[Encoding.UTF8.GetByteCount(text) * 4 + 64];
            var written = SrdSpeech_Reading(text, buffer, buffer.Length);
            return written < 0 ? text : Encoding.UTF8.GetString(buffer, 0, written);
#else
            return text;
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern int SrdSpeech_Reading(string text, byte[] output, int capacity);
#endif
    }
}
