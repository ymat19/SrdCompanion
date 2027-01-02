using ChatdollKit.Dialog;
using ChatdollKit.LLM;
using ChatdollKit.Model;
using Cysharp.Threading.Tasks;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 利用者が話し終えてから、返答の音声が鳴るまでの間に、短い一言を鳴らす（Item 94）。返答の要求と合成は待たせない。
    // 返答の文が届いたら新しい一言は鳴らさず、返答の音声が始まったら InterjectionVoice が止める。身振りは付けない（Item 31）。
    // Agora の filler words と Inworld の responsiveness（どちらもサーバーの機能で、このアプリの POST /chat には使えない）と同じく、
    // 待ちが長引いたときに、間隔を空けて次の一言を足す。
    public sealed class WaitingVoice : MonoBehaviour
    {
        // 利用者の発話が確定してから、1 つ目（受け止める一言）、2 つ目（考えている一言）、3 つ目以降（待ってもらう一言）を鳴らす秒。
        // 2 つ目は Agora の response_wait_ms の例（1.5 秒）と Inworld の initial_wait_timeout_ms の例（1.2 秒）に近く、普段の返答の
        // 最初の文が届く 1.25〜1.5 秒より後の値。以降の間隔は Inworld の min_filler_gap_ms の例（8 秒）。
        const float AcknowledgeSeconds = 0.2f;
        const float ThinkSeconds = 1.8f;
        // 2 つ目は、最初の文が届く直前に始まると、返答の音声で途中から切れる。切れる割合を下げるため、短い方からこの数の句だけを使う。
        const int ThinkPhrases = 4;
        const float WaitSeconds = 5f;
        const float RepeatSeconds = 8f;
        // 返答の途中で、届いた文を全部話し終えて、次の文を待っているときの、1 つ目を鳴らす秒。
        const float MidReplySeconds = 3f;
        // これより短い発話（「うん」「はい」など）には、受け止める一言を返さない。
        const int MinTextLength = 4;
        // これ以上の長さの発話には、「そっか」「なるほどね」も使う。
        const int LongTextLength = 12;
        // 直前の相槌から、受け止める一言までに空ける秒。
        const float AfterBackchannelSeconds = 1f;

        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] LLMContentProcessor contentProcessor;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] InterjectionVoice voice;

        bool active;
        bool unsure;  // Claude が無言を選ぶことのある要求で、まだ返答の文が届いていないか。
        // 要求か、直前の文を話し終えた時刻。
        float waitingSince;
        float nextAt;
        int step;
        int parsed;
        int shown;
        int dialog;
        int textLength;
        bool question;

        // AIAvatar が Awake で入れた処理は残したまま重ねる（AvatarGestures と同じ）。
        void Start()
        {
            var previousRequest = dialogProcessor.OnRequestRecievedAsync;
            dialogProcessor.OnRequestRecievedAsync = (text, payloads, token) =>
            {
                Begin(text);
                return previousRequest?.Invoke(text, payloads, token) ?? UniTask.CompletedTask;
            };
            var previousSplit = contentProcessor.HandleSplittedText;
            contentProcessor.HandleSplittedText = item =>
            {
                previousSplit?.Invoke(item);
                // タグだけの項目は音声が無いので、数えない。
                if (!HasVoice(item)) return;
                parsed++;
                // 返答の文が届けば、Claude は話すと決めているので、途中の間は、ほかの要求と同じように扱う。
                if (unsure) active = true;
                unsure = false;
                voice.TrailOff();
            };
            var previousShow = contentProcessor.ShowContentItemAsync;
            contentProcessor.ShowContentItemAsync = async (item, token) =>
            {
                var startedIn = dialog;
                try
                {
                    if (previousShow != null) await previousShow(item, token);
                }
                finally
                {
                    // 取り消された前の返答の項目が、次の返答の数に入らないようにする。
                    if (startedIn == dialog && HasVoice(item))
                    {
                        shown++;
                        step = Mathf.Max(step, 1);
                        waitingSince = Time.realtimeSinceStartup;
                        nextAt = waitingSince + MidReplySeconds;
                    }
                }
            };
        }

        static bool HasVoice(LLMContentItem item) => item.Data is AnimatedVoiceRequest request
            && request.AnimatedVoices.Any(v => v.Voices.Any(voice => !string.IsNullOrWhiteSpace(voice.Text)));

        void Begin(string text)
        {
            dialog++;
            parsed = shown = 0;
            // $ で始まる要求は、アプリが送る合図（ProactiveSpeech、TouchSpeech、ReminderClock）で、利用者は返答を待っていない。
            // 物音から認識した疑いのある文には、Claude が無言を選ぶことがあるので、先に一言を鳴らさない。
            var waiting = !string.IsNullOrEmpty(text) && !text.StartsWith("$");
            unsure = waiting && listener.TurnReplyOptional;
            active = waiting && !unsure;
            if (!waiting) return;
            textLength = text.Length;
            var trimmed = text.TrimEnd('。', ' ', '、');
            question = trimmed.EndsWith("？") || trimmed.EndsWith("?") || trimmed.EndsWith("か") || trimmed.EndsWith("かな") || trimmed.EndsWith("っけ");
            waitingSince = Time.realtimeSinceStartup;
            var acknowledge = active && textLength >= MinTextLength && waitingSince - voice.LastEndedAt > AfterBackchannelSeconds && !voice.Playing;
            step = acknowledge ? 0 : 1;
            nextAt = waitingSince + (acknowledge ? AcknowledgeSeconds : ThinkSeconds);
        }

        void Update()
        {
            if (!active) return;
            var status = dialogProcessor.Status;
            if (status is DialogProcessor.DialogStatus.Idling or DialogProcessor.DialogStatus.Error)
            {
                active = false;
                if (voice.Waiting) voice.Stop();
                return;
            }
            // 返答を待つ間に利用者が話し直すと、取り消した前の会話が、次の会話の途中で Status を Finalizing にし、次の文が届くまで
            // 戻らない。文がまだ届いていなければ、返答を待っているとみなす。
            if (status == DialogProcessor.DialogStatus.Finalizing && parsed > 0) return;
            // 届いた文を合成しているか、話している。
            if (parsed > shown) return;
            if (Time.realtimeSinceStartup < nextAt) return;
            // 利用者が話している間は、かぶせずに待つ。
            if (listener.UserSpeaking || !listener.CanInterject) return;
            string[] kinds = step switch
            {
                0 when question => new[] { InterjectionVoice.Think },
                0 when textLength >= LongTextLength => new[] { InterjectionVoice.Acknowledge, InterjectionVoice.AcknowledgeLong },
                0 => new[] { InterjectionVoice.Acknowledge },
                1 => new[] { InterjectionVoice.Think },
                _ => new[] { InterjectionVoice.Wait },
            };
            if (!voice.Play(step == 1 ? voice.Shortest(InterjectionVoice.Think, ThinkPhrases) : null, kinds)) return;
            Debug.Log($"[WaitingVoice] 返答を待つ間の一言: {step + 1} 段目、待ち始めてから {Time.realtimeSinceStartup - waitingSince:F2} 秒");
            step++;
            nextAt = step switch
            {
                1 => waitingSince + ThinkSeconds,
                2 => Mathf.Max(waitingSince, Time.realtimeSinceStartup - ThinkSeconds) + WaitSeconds,
                _ => Time.realtimeSinceStartup + RepeatSeconds,
            };
        }
    }
}
