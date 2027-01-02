using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ChatdollKit.Dialog;
using ChatdollKit.LLM;
using ChatdollKit.Model;
using ChatdollKit.SpeechSynthesizer;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace SrdCompanion
{
    // ChatdollKit の AIAvatarKitSpeechSynthesizer は、POST /synthesize に失敗すると LogError に出して null を返すだけで、
    // DialogProcessor.OnErrorAsync には届かない。継承して、取り消しと空の文の場合を除いた null を、声を作れなかった
    // 失敗として画面に出す。
    //
    // また、ModelController は [face:名前] を parameters["style"] に入れて渡すが（VoicevoxSpeechSynthesizer などは
    // それで話者を替える）、AIAvatarKitSpeechSynthesizer は text と language しか送らない。要求の本文を組む処理は
    // 基底のメソッドの中にあって差し替えられないので、同じ本文に AIAvatarKit の SynthesizeRequest の style_info を
    // 足して組み直し、送信は基底の protected な DownloadAudioClipAsync(url, data, headers, token) に任せる。
    // styled_text は、AIAvatarKit の STSPipeline が LLM の返答の文をそのまま渡すのと同じ [face:名前] の形にする。
    //
    // LLMContentProcessor は返答を読点でも区切り、ModelController.ToAnimatedVoiceRequest は区切りごとに TTSConfiguration を作るので、
    // [face:名前] の style は、その区切りにしか付かない。バックエンドは、感情タグのある文を文の終わりまで Waffle Mono で合成する
    // （オーナーが選んだ使い分け。docs/backend.md の「Mono と Flash の使い分け」）。/synthesize の要求は区切りごとに独立していて、
    // バックエンドは文のつながりを知らないので、同じ文の後続の区切りに、その文の表情を style_info の sentence_styled_text で付ける。
    //
    // バックエンドは選んだ声を覚えないので、文ごとの要求の全部に、いま選んでいる声の ID を style_info の voice で付ける。
    public sealed class ReportingSpeechSynthesizer : AIAvatarKitSpeechSynthesizer
    {
        [SerializeField] CompanionScreen screen;
        [SerializeField] DialogProcessor dialogProcessor;

        // 声の ID（Aniwaffle の builtin_voice_NNN）。空なら voice を付けず、バックエンドの既定の声で合成される。
        public string VoiceId { get; set; }

        // 同じ文の前の区切りにあった表情を入れる、TTSConfig.Params のキー。ChatdollKit が使う "style" とは別にして、声色のタグは変えない。
        const string SentenceStyleKey = "sentenceStyle";

        // HMAC の鍵は起動ごとに RandomNumberGenerator で生成し、保存もログ出力もしない。キャッシュのキーは audioCache と
        // audioDownloadTasks でしか使わないので、起動ごとに値が変わっても動作は同じである。
        readonly HMACSHA256 cacheKeyHash = new HMACSHA256(NewKey());
        bool pendingRelease;

        // 返答の文の TTSConfig.Params から、その返答を取り消したかを調べる。
        readonly ConditionalWeakTable<Dictionary<string, object>, StrongBox<CancellationToken>> replies = new ConditionalWeakTable<Dictionary<string, object>, StrongBox<CancellationToken>>();

        static byte[] NewKey()
        {
            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(key);
            return key;
        }

        // 基底は合成した音声を「文と parameters」で覚えて使い回す。声の ID はそこに入らず、声を替えても同じ文は前の声のまま
        // 鳴るので、覚えるときの名前に声の ID を足す。
        // SpeechSynthesizerBase は、このキーを警告（Download task ends with no cache など）に出し、警告は Sentry に送られる。
        // AIAvatarKitSpeechSynthesizer.GetCacheKey は返答の文を含む値を返すので、HMAC-SHA256 の 16 進にして文を出さない。
        // 鍵の無い SHA-256 にしないのは、短い文（「うん。」など）を候補の文のハッシュと比べて推測できるためである。
        // SpeechSynthesizerBase と同じ string.GetHashCode にしないのは、audioCache が起動から AudioClip を溜めるので、32 ビットでは
        // 異なる文が同じキーになり、別の文の音声が鳴る確率を無視できないためである。
        protected override string GetCacheKey(string text, Dictionary<string, object> parameters)
        {
            // 同じ区切りの文でも、感情タグのある文の続きかどうかで、バックエンドが選ぶモデルが違うので、その表情もキーに足す。
            var hash = cacheKeyHash.ComputeHash(Encoding.UTF8.GetBytes($"{base.GetCacheKey(text, parameters)}_{VoiceId}_{SentenceStyle(parameters)}"));
            return BitConverter.ToString(hash).Replace("-", "");
        }

        // audioCache に残す音声の長さの合計の上限。48 kHz・1ch・Int16 で約 29 MB になる。返答の文は毎回違い、会話をまたいで使い回せるのは
        // 短い文だけなので、上限を超えたら全部を解放する。
        const float MaxCachedSeconds = 300f;

        // ChatdollKit は audioCache の AudioClip を解放しないので、合計が MaxCachedSeconds を超えたときと、iOS がメモリ不足を通知したときに
        // 解放する。通知だけを待つと、長く起動している間、話すたびにメモリが増え続ける。
        // 会話の途中で解放すると、先読みした文が鳴らなくなる。そのため、会話をしていないとき（Idling か、取り消されずに
        // 最後まで終わった会話の OnEndAsync）まで待つ。取り消された会話の OnEndAsync では、割り込んだ次の会話が
        // 始まっている場合がある。
        void OnEnable() => Application.lowMemory += OnLowMemory;
        void OnDisable() => Application.lowMemory -= OnLowMemory;

        void Start()
        {
            // AIAvatar が Awake で設定した OnEndAsync は残したまま重ねる（AvatarGestures と同じ）。
            var previousOnEnd = dialogProcessor.OnEndAsync;
            dialogProcessor.OnEndAsync = async (endConversation, token) =>
            {
                if ((pendingRelease || audioCache.Values.Sum(c => c.length) > MaxCachedSeconds) && !token.IsCancellationRequested) ReleaseAudioCache();
                if (previousOnEnd != null) await previousOnEnd(endConversation, token);
            };
            SkipStoppedReplies();
            MarkTaggedSentences();
        }

        static string SentenceStyle(Dictionary<string, object> parameters) =>
            parameters.TryGetValue(SentenceStyleKey, out var style) ? style as string : null;

        // 区切りは、LLMContentProcessor が返答の順に 1 つずつ HandleSplittedText に渡す。表情のある区切りから、文を終える区切り
        // （LLMContentProcessor の SplitChars か改行で終わる）までの、表情の無い区切りに、その表情を付ける。返答が替わったら引き継がない。
        void MarkTaggedSentences()
        {
            var contentProcessor = GetComponent<LLMContentProcessor>();
            // AIAvatar が Awake で設定した HandleSplittedText（区切りを AnimatedVoiceRequest にする）のあとに重ねる（AvatarGestures と同じ）。
            var previousSplit = contentProcessor.HandleSplittedText;
            string sentenceStyle = null;
            contentProcessor.HandleSplittedText = item =>
            {
                previousSplit?.Invoke(item);
                if (item.IsFirstItem) sentenceStyle = null;
                if (item.Data is AnimatedVoiceRequest request)
                {
                    foreach (var animated in request.AnimatedVoices)
                        foreach (var voice in animated.Voices)
                        {
                            if (voice.TTSConfig == null) continue;
                            if (voice.TTSConfig.Params.TryGetValue("style", out var style) && !string.IsNullOrEmpty(style as string)) sentenceStyle = style as string;
                            else if (sentenceStyle != null) voice.TTSConfig.Params[SentenceStyleKey] = sentenceStyle;
                        }
                }
                var text = item.Text.TrimEnd(' ');
                if (text.EndsWith("\n", StringComparison.Ordinal) || contentProcessor.SplitChars.Exists(c => text.EndsWith(c.Trim(), StringComparison.Ordinal))) sentenceStyle = null;
            };
        }

        // ChatdollKit の SpeechController.PrefetchVoices は、渡された CancellationToken を使わずに文をキューに積み、キューを空にする
        // 手段も無い。返答を止めても、残りの文を 1 つずつ合成し続け、鳴らない声の費用がかかり、次の返答の 2 文目から先の先読みが待たされる。
        // キューは SpeechSynthesizerFunc に文の TTSConfig.Params をそのまま渡すので、Params ごとに返答の CancellationToken を覚え、
        // 取り消した返答の文は合成しない。合成中の 1 文は止めない。次の返答に同じ文があると、ChatdollKit がその合成の完了を待って
        // 使うので、止めるとその文の声が出なくなるためである。
        void SkipStoppedReplies()
        {
            var contentProcessor = GetComponent<LLMContentProcessor>();
            var previousProcess = contentProcessor.ProcessContentItemAsync;
            contentProcessor.ProcessContentItemAsync = async (item, token) =>
            {
                if (item.Data is AnimatedVoiceRequest request)
                {
                    foreach (var animated in request.AnimatedVoices)
                        foreach (var voice in animated.Voices)
                            if (voice.TTSConfig != null) replies.GetValue(voice.TTSConfig.Params, _ => new StrongBox<CancellationToken>()).Value = token;
                }
                if (previousProcess != null) await previousProcess(item, token);
            };
            var speechController = GetComponent<SpeechController>();
            var synthesize = speechController.SpeechSynthesizerFunc;
            speechController.SpeechSynthesizerFunc = async (text, parameters, token) =>
                replies.TryGetValue(parameters, out var reply) && reply.Value.IsCancellationRequested ? null : await synthesize(text, parameters, token);
        }

        void OnLowMemory()
        {
            if (dialogProcessor.Status == DialogProcessor.DialogStatus.Idling) ReleaseAudioCache();
            else pendingRelease = true;
        }

        // ClearCache は Dictionary を空にするだけで、AudioClip のメモリは減らない（エディタでの計測）ので、先に Destroy する。
        void ReleaseAudioCache()
        {
            foreach (var clip in audioCache.Values) Destroy(clip);
            ClearCache();
            pendingRelease = false;
        }

        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            var clip = await RequestAsync(text, parameters, VoiceId, token);
            if (clip == null && !token.IsCancellationRequested && !string.IsNullOrWhiteSpace(text))
            {
                screen.State.RaiseError("声を作れませんでした。返事は文字で表示しています。", "POST /synthesize が失敗した（理由はログの Error occured while processing AIAvatarKit text-to-speech）", keepsReply: true);
            }
            return clip;
        }

        // 試し聞き: 指定した声で 1 文を合成する。失敗の出し方は返答の声と同じ。
        public async UniTask<AudioClip> SynthesizeSampleAsync(string text, string voiceId, CancellationToken token)
        {
            var clip = await RequestAsync(text, new Dictionary<string, object>(), voiceId, token);
            if (clip == null && !token.IsCancellationRequested)
            {
                screen.State.RaiseError("試し聞きの声を作れませんでした。もう一度選んでください。", "POST /synthesize が失敗した（試し聞き。理由はログの Error occured while processing AIAvatarKit text-to-speech）");
            }
            return clip;
        }

        async UniTask<AudioClip> RequestAsync(string text, Dictionary<string, object> parameters, string voiceId, CancellationToken token)
        {
            if (token.IsCancellationRequested) return null;
            if (string.IsNullOrEmpty(text.Replace(" ", "").Replace("\n", "").Trim()))
            {
                Debug.LogWarning("Query for AIAvatarKit TTS is empty");
                return null;
            }

            var headers = new Dictionary<string, string> { { "Content-Type", "application/json" } };
            if (!string.IsNullOrEmpty(ApiKey)) headers.Add("Authorization", $"Bearer {ApiKey}");

            var data = new Dictionary<string, object>
            {
                { "text", text },
                { "language", parameters.ContainsKey("language") ? parameters["language"] as string : Language },
            };
            var styleInfo = new Dictionary<string, object>();
            if (parameters.TryGetValue("style", out var style) && !string.IsNullOrEmpty(style as string))
            {
                styleInfo["styled_text"] = $"[face:{style}]";
            }
            else if (!string.IsNullOrEmpty(SentenceStyle(parameters)))
            {
                styleInfo["sentence_styled_text"] = $"[face:{SentenceStyle(parameters)}]";
            }
            if (!string.IsNullOrEmpty(voiceId)) styleInfo["voice"] = voiceId;
            if (styleInfo.Count > 0) data["style_info"] = styleInfo;

            return await DownloadAudioClipAsync(EndpointUrl, System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data)), headers, token);
        }
    }
}
