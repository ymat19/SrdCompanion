using System;
using System.Collections.Generic;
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

        // 一致 1 件の判定。erase は、エコーとして消すか。dMs は、時刻の差 d（ミリ秒）で、時刻を使えなかったときは null。
        public delegate (bool erase, double? dMs) Judge(int replyIndex, int textIndex, int length);

        public readonly struct Match
        {
            public readonly int Length;
            public readonly double? DMs;
            public readonly bool Erased;

            public Match(int length, double? dMs, bool erased)
            {
                Length = length;
                DMs = dMs;
                Erased = erased;
            }
        }

        // normalizedText のうち、reply（返答の文を連ねた、Normalize 済みの文字列）に含まれて消した文字数と、消さずに数えた文字数。
        // 3 文字以上の一致ごとに judge を呼び、消してよいと答えた出現があれば、その長さを消す（設計書 4.2.1）。最長一致のどの出現も
        // 消せなければ、その長さの全部を、消さずに数える。一致ごとの結果（最長一致の長さ、d、消したか）を matches に足す。
        public static (int matched, int unmatched) Count(string normalizedText, string reply, Judge judge, List<Match> matches)
        {
            var matched = 0;
            var unmatched = 0;
            var i = 0;
            while (i < normalizedText.Length)
            {
                var erased = 0;
                var longest = 0;
                double? longestD = null;
                for (var candidate = normalizedText.Length - i; candidate >= EchoMinMatchChars && erased == 0; candidate--)
                {
                    var part = normalizedText.Substring(i, candidate);
                    var found = reply.IndexOf(part, StringComparison.Ordinal);
                    while (found >= 0)
                    {
                        var (erase, dMs) = judge(found, i, candidate);
                        if (longest == 0)
                        {
                            longest = candidate;
                            longestD = dMs;
                        }
                        if (erase)
                        {
                            erased = candidate;
                            matches.Add(new Match(candidate, dMs, true));
                            break;
                        }
                        found = reply.IndexOf(part, found + 1, StringComparison.Ordinal);
                    }
                }
                if (erased > 0)
                {
                    matched += erased;
                    i += erased;
                }
                else if (longest > 0)
                {
                    matches.Add(new Match(longest, longestD, false));
                    unmatched += longest;
                    i += longest;
                }
                else
                {
                    unmatched++;
                    i++;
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
