using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using ChatdollKit.SpeechListener;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    // SrdSpeech.swift の NativeEvent と同じ形。種類と各欄の意味は Swift の側にある。
    [Serializable]
    public sealed class SrdSpeechEvent
    {
        public string kind;
        public string text;
        public bool listening;
        public bool engineRunning;
        public float levelDb;
        public double swiftMs;
        public double position;
        // echoDelay の出来事だけに入る。SrdEcho が測った、返答の声がマイクに届くまでの遅れ（ミリ秒）。
        public double echoDelayMs;
        // partial の出来事だけに入る。表示用の最新の結果の Result.range の end（Swift の時間軸の秒）。無ければ -1。
        public double heardEnd;
        // turn の出来事だけに入る。確定の語ごとの、text の中の文字の位置と start（秒）を「位置:start;位置:start」でつないだ文字列。
        public string runs;
        // turn の出来事だけに入る。VAD が 1 回も検出せず、SoundAnalysis の speech の confidence も低い、物音から認識した疑いのある文。
        public bool likelyNoise;
        // level の出来事だけに入る。入力の方式（RemoteIO、AVAudioEngine）、経路（ELF-MN1、内蔵、ほか）、解析器に渡す前の入力に音が
        // あるか、0 のサンプルだけが来ているか、それが異常ではないか（voice processing）、Swift が音を戻す操作をすべて試し終えたか。
        public string inputMethod;
        public string inputRoute;
        public bool inputSound;
        public bool inputZero;
        public bool zeroIsNormal;
        public bool zeroActionsDone;
    }

    // 端末上の SpeechAnalyzer（Plugins/iOS/SrdSpeech.swift）との橋渡し。Swift からの出来事をログに出し、表示する側
    // （CompanionScreen）に配り、話し終えたとみなした文を ChatdollKit の AIAvatar に渡す。AIAvatar は同じ
    // GameObject の ISpeechListener を Awake で探すので、AIAvatar と同じ GameObject に置く。マイクは Swift 側の
    // AVAudioEngine が持つ。
    public sealed class SpeechAnalyzerListener : MonoBehaviour, ISpeechListener
    {
        // ChatdollKit の AIAvatar が ChangeSessionConfig で渡した、録音を止める無音の秒と、認識に渡す最短の秒。
        // 受け取るまでは Swift は区切らない。
        float silenceDurationThreshold = float.MinValue;
        float minRecordingDuration = float.MinValue;

        public event Action<SrdSpeechEvent> NativeEventReceived;
        // 返答の声のエコーではありえない途中経過と、AIAvatar に渡す文。
        public event Action<string> PartialHeard;
        public event Action<string> TurnAccepted;
        // TurnAccepted で渡している文が、物音から認識した疑いがあるか。利用者の小さい声のこともあるので、文は破棄しない。
        public bool TurnLikelyNoise { get; private set; }

        // 認識した文の、句読点や記号を除いた文字数。SpeechAnalyzer は、物音から句読点だけの文を認識することがある。
        // AIAvatar.IgnoreWords（。、？！）は、会話を始めるかの判断では待機中にしか使われず、「…」などを含まないので、ここで数える。
        public static int WordLength(string text) => string.IsNullOrEmpty(text) ? 0 : text.Count(char.IsLetterOrDigit);

        delegate void NativeEvent(IntPtr json);
        static readonly ConcurrentQueue<SrdSpeechEvent> events = new();

        // ミュートと試し聞きの間は false。AIAvatar は Awake でこの値を見て、使うリスナーを選ぶ。
        public bool IsEnabled
        {
            get => !muted && !previewing;
            set => SetMuted(!value);
        }
        public Func<string, UniTask> OnRecognized { get; set; }
        public Action OnBargeIn { get; set; }
        // OnBargeIn のうち、AIAvatar が返答を止めるものの直前に呼ぶ（Item 84）。
        public event Action ReplyStopping;
        public Func<string, float, bool> BargeInCondition { get; set; }
        public bool IsRecording { get; private set; } = true;
        public bool IsVoiceDetected => false;

        // 割り込みの条件。2 文字は ChatdollKit の AIAvatarKitStreamSpeechListener の BargeInMinTextLength の既定値。SpeechAnalyzer に
        // 音声を渡している間は、途中経過が出るので、ストリームのリスナーの条件を使う。返答の音声が鳴っていて渡していない間は、
        // VAD の発話区間の長さで判断する。その長さは、ChatdollKit の SpeechListenerBase の既定値 1.5 秒ではなく、LiveKit Agents の
        // interruption.min_duration の既定値 0.5 秒にする（Item 36）。ビルド 520 では、返答の再生中に VAD が返した発話区間が 1.28 秒で、
        // 1.5 秒に満たず割り込まなかった。1.5 秒は、録音全体を待つ SpeechListenerBase の値で、VAD が検出した区間で割り込む
        // 音声エージェント（LiveKit Agents）の既定値は 0.5 秒である。
        [Header("Barge-in Settings")]
        public int BargeInMinTextLength = 2;
        public float BargeInMinDuration = 0.5f;
        bool partialBargeInTriggered;
        // Item 36: Swift の AEC が適応し、返答の再生中も SpeechAnalyzer に音声を渡しているか（aec の出来事）。
        bool aecPassesReply;
        bool vadBargeInTriggered;
        // Item 36: AEC の出力を使う間（aecPassesReply）の割り込みは、LiveKit Agents と同じ 3 ステップにする。(a) 返答ごとに、再生が
        // 始まってから 3 秒は割り込まない。値は LiveKit Agents の aec_warmup_duration の既定値。(b) 途中経過の文字（BargeInMinTextLength）で
        // 割り込む。(c) 割り込みは、確定の文字が来るまで保留にして返答を一時停止し、文字が 2 秒出なければ返答を再開する
        // （LiveKit Agents の false_interruption_timeout の既定値 2 秒と resume_false_interruption）。
        public float AecWarmupSeconds = 3f;
        public float AecResumeSeconds = 2f;
        // 返答の再生が始まった時刻（Time.realtimeSinceStartup）。対話の終わりで null に戻し、次の返答でまた数える。
        float? replyStartedAt;
        // 割り込みを保留して、返答を一時停止している間 true。
        bool holdingReply;
        bool replyStopNotified;
        float holdDeadline;
        // Item 36: 返答の文のエコーの判定（item36-echo-1220-design.md の 4.2）。ChatdollKit が鳴らした文（SpeechController.Say に渡る
        // Voice の Text）を、鳴らし終わってから EchoSentenceKeepSeconds（遅れが長いときは EchoTailSeconds）の間残し、認識した文字との
        // 比較に使う。Voice の Text は SpeechController.OnSayStart を Start で包んで受ける（ChatdollKit のソースは変えない）。
        sealed class ReplySentence
        {
            public string Text;
            public string Normalized;
            // 鳴る clip の長さ（秒）と、再生が始まった Swift の時間軸の位置（replyStart の出来事）。時刻でエコーを判定するために使う（設計書 4.2.1）。
            public float? ClipLength;
            public double? PlayStart;
            public float AddedAt;
            public float? StartedAt;
            public float? EndedAt;
        }
        readonly List<ReplySentence> replySentences = new();
        const float EchoSentenceKeepSeconds = 1f;
        // 鳴らした相槌と一言。Start と End は、鳴り始めと鳴り終わりの、Swift の時間軸の位置。
        readonly List<(string normalized, bool listen, double start, double end)> interjectionEchoes = new();
        // 認識した時刻が無い文字を、鳴り終わってからエコーと比べる秒。turn は、無音（0.4 秒）と認識の確定のあとに届く。
        const double InterjectionKeepSeconds = 3;
        // 認識した時刻が、エコーの届く時間に入るかを見るときの余裕（秒）。鳴り始めの位置は、直前の出来事の位置から求めるので、
        // マイクの音声をまとめて受ける長さ（約 0.09 秒）と、語の時刻の誤差の分だけずれる。
        const double InterjectionEchoMarginSeconds = 0.3;
        // 聞こえる遅れに足す余裕の秒（設計書 4.2 の 4）。遅れを測れていない間は、この値だけ。
        const float EchoTailMarginSeconds = 0.5f;
        // 未再生のまま残った文を捨てる秒。
        const float UnplayedSentenceKeepSeconds = 10f;
        // エコーとして消す一致の、時刻の差 d（認識した時刻 − 鳴った時刻 − 遅れ）の範囲（設計書 4.2.1。出典は無く、自前で決めた値）と、
        // 遅れを測れていないときの値（ミリ秒。2.2 で測った 234 ms に近い値）。
        const double EchoEarliestSeconds = -0.5;
        const double EchoLatestSeconds = 0.6;
        const double EchoDefaultDelayMs = 250;
        double? echoDelayMs;
        // SpeechController.SpeechSynthesizerFunc が返した clip の長さ（本文をキーにする）。Say と PrefetchVoices のどちらもこの関数を呼び、
        // キャッシュから返す文も通るので、鳴る文の長さを取りこぼさない。AudioSource.clip は、ChatdollKit が PlayOneShot で鳴らすので常に null で、
        // 使えない。溜めすぎないよう、ClipLengthLimit を超えたら空にする。
        readonly Dictionary<string, float> clipLengths = new();
        const int ClipLengthLimit = 64;
        // いま鳴っている文（replyStart の出来事で PlayStart を入れる）。
        ReplySentence playingSentence;
        // 一致のうち、時刻を使えず、時刻を見ずに消した数（clip の長さか再生の位置か、認識した時刻が無い）。ログに出す。
        int timingMissing;
        float lastReplyEndedAt = float.MinValue;
        // 返答の再生中か、鳴り終わってから EchoTailSeconds 以内に、VAD が発話区間に入ったか、途中経過が出た。turn を渡す前に、返答の文との
        // 比較（FilterTurn）をするかを決める。
        bool utteranceNearReply;
        // この発話で、エコーとして止めなかったことをログに出したか（途中経過ごとに出さない）。
        bool echoSuppressionLogged;
        // VAD の区間で保持した音声を SpeechAnalyzer に渡し始めた（Swift の bargeInFeeding）。返答の再生が終わると Swift が戻す。
        bool feedingReply;
        // VAD が発話区間に入った位置（Swift の時間軸の秒）。区間の外では null。
        double? vadStartPosition;
        // 利用者が話し終え、テレビなどほかの声だけで発話区間が続いている。
        bool othersVoice;
        // 最後に受け取った出来事の、Swift の時間軸の位置。
        double latestPosition;
        float latestPositionAt;
        // いまの位置。出来事は 0.25 秒ごとにしか届かないので、最後の出来事からたった時間を足す。
        double PositionNow => latestPosition + (Time.realtimeSinceStartup - latestPositionAt);
        // 返答を待つ間の一言に続けて返答の文が鳴り始めた位置。VAD の発話区間の長さは、この位置以降で数える。一言のエコーで始まった
        // 区間を数えると、返答の文が鳴り始めてすぐ、割り込みとみなすためである。
        double replyAfterInterjectionPosition = double.MinValue;
        // 聞き取りに戻したときの latestPosition。VAD の発話区間の長さは、区間の開始ではなく、この位置以降で数える。Swift は
        // 聞き取りに戻すときに、戻す前の音声を次の発話に使わない（SrdSpeech.swift の resetUtterance(boundary:)）。区間の開始から
        // 数えると、ミュート中から続く区間で、解除した直後に OnBargeIn を呼ぶためである。
        double listeningResumedPosition = double.MinValue;

        // 話し終えたかの値は、ChatdollKit の AIAvatar が会話の状態ごとに渡す（Awake で待機中の値、状態が変わるたびにその
        // 状態の値）。SpeechListenerBase.ChangeSessionConfig と同じく、float.MinValue の引数は前の値のままにする。
        // 使うのは無音と最短で、最長は使わない。RecordingSession は最長を超えた録音を認識せずに破棄するが、ここは認識を流し
        // 続けて途中経過を出す実装で、待機中の最長 3 秒を当てると、それより長い発話を破棄することになるため。
        public void ChangeSessionConfig(float silenceDurationThreshold = float.MinValue, float minRecordingDuration = float.MinValue, float maxRecordingDuration = float.MinValue)
        {
            if (silenceDurationThreshold > float.MinValue) this.silenceDurationThreshold = silenceDurationThreshold;
            if (minRecordingDuration > float.MinValue) this.minRecordingDuration = minRecordingDuration;
            Debug.Log($"[SpeechAnalyzerListener] ChatdollKit から区切りの値を受け取った: 無音 {silenceDurationThreshold} 秒、最短 {minRecordingDuration} 秒、最長 {maxRecordingDuration} 秒（最長は使わない）。Swift に渡す値: 無音 {this.silenceDurationThreshold} 秒、最短 {this.minRecordingDuration} 秒");
            if (this.silenceDurationThreshold <= float.MinValue || this.minRecordingDuration <= float.MinValue) return;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetTurnConfig(this.silenceDurationThreshold, this.minRecordingDuration);
#endif
        }

        // 聞き取りの状態。聞き取ってよいのは、ミュート中でなく、試し聞きの再生中でないとき。対話中も聞き取る（MicrophoneMuteBy が
        // None）。
        bool muted;
        bool previewing;

        // MicrophoneMuteBy が None なので、AIAvatar は対話の前後に呼ばない（呼ぶのは ChangeSpeechListener だけで、このアプリは
        // リスナーを替えない）。対話の終わりは、Start で DialogProcessor.OnEndAsync に重ねた処理で受ける。
        public void StartListening(bool stopBeforeStart = false)
        {
            Debug.Log("[SpeechAnalyzerListener] StartListening が呼ばれた（聞き取りの状態は変えない）");
        }

        public void StopListening()
        {
            Debug.Log("[SpeechAnalyzerListener] StopListening が呼ばれた（聞き取りの状態は変えない）");
        }

        // ウェイクワードのモード。オンの間は、検出するまで、Swift が音声を SpeechAnalyzer に渡さない（SrdWakeWord.swift）。既定はオフで、
        // いつも聞き取る。
        const string WakeWordPrefsKey = "listening.wakeWord";
        // 検出してから、話し始めるのを待つ秒。会話のあとに、もう一度呼ばずに話せる秒（ChatdollKit の AIAvatar の conversationTimeout の
        // 既定値）と同じにする。Google Home の Continued Conversation も約 10 秒である（docs/wake-word.md）。
        const float WakeWaitSeconds = 10f;
        // 途中経過か文が届いてから、AIAvatar の Mode が Conversation に変わるまでの余裕の秒（自前で決めた値）。
        const float WakeHandoffSeconds = 1f;
        // 待つ状態に戻す時点で話している途中なら、話し終えたあと、途中経過が届くまで待つ秒（自前で決めた値）。
        const float WakeResultSeconds = 2f;
        // VAD が発話の開始を知らせるまでの遅れを見込んで、待つ状態に戻す前に置く秒（自前で決めた値）。
        const float WakeVoiceStartSeconds = 0.5f;
        // 呼びかけだけの文とみなす、ウェイクワードの前の文字数の上限（自前で決めた値）。「ねえ」を付けた呼びかけまでを含める。
        // ウェイクワードが別の表記で認識された文では、短い用件と区別しにくいので、文全体がウェイクワードの文字数までのときに限る。
        const int WakeOnlyLeadLetters = 2;
        [SerializeField] TextAsset profile;
        AvatarProfile.WakeWord wakeWord = new();
        bool wakeWordMode;
        bool wakeWordLoaded;
        bool waitingForWakeWord;
        bool partialShown;
        float wokenAt = float.MinValue;
        float heardAt = float.MinValue;
        // 検出した時点の、時間軸の位置。検出のあとの最初の文が届くまで入れておく。
        double? wokenPosition;
        // 呼びかけだけを聞いたので、用件を待っている。
        bool awaitingRequest;
        // 待つ状態に戻すのを、話している途中の発話のために延ばしている間の値。closingAt は延ばし始めた時刻、closingVoice はその時点の
        // 発話区間の開始、closeAt は戻す時刻。
        float? closingAt;
        double? closingVoice;
        float closeAt;
        float voiceEndedAt = float.MinValue;

        // このアバターに、ウェイクワードのモデルがある。
        public bool WakeWordAvailable => !string.IsNullOrEmpty(wakeWord.model);
        public string WakePhrase => wakeWord.phrase;
        public bool WakeWordMode => wakeWordMode;
        // ウェイクワードを待っていて、音声を認識していない。
        public bool WaitingForWakeWord => waitingForWakeWord;
        // ウェイクワードのモードで、利用者が話している。途中経過は、待っている間は届かず、検出した直後は遅れて届くので、VAD で判断する。
        // UtteranceNearReply を使わないのは、turn が届くまで true のまま残るためで、待っている間は turn が届かない。
        // 呼びかけだけを聞いて用件を待つ間も、話しているとみなす。その間に、自発的な発話とリマインダーを始めないためである。
        public bool SpeakingInWakeWordMode => wakeWordMode && ShouldListen
            && (AwaitingRequest || UserSpeaking && !(replyPlaying || InEchoTail || NearInterjection));
        bool AwaitingRequest => awaitingRequest && !waitingForWakeWord && Time.realtimeSinceStartup - wokenAt < WakeWaitSeconds;
        public event Action WaitingForWakeWordChanged;
        // 呼びかけだけの発話を AIAvatar に渡さず、用件を待ち始めた。その発話の NativeEventReceived のあとに呼ぶ。
        public event Action RequestAwaited;
        // 返答を待つ間の、物音から認識した疑いのある短い文を、AIAvatar に渡さず破棄した。その文の NativeEventReceived のあとに呼ぶ。
        public event Action NoiseTurnDropped;

        // CompanionScreen の「聞き取り方」から呼ぶ。
        public void SetWakeWordMode(bool value)
        {
            PlayerPrefs.SetInt(WakeWordPrefsKey, value ? 1 : 0);
            PlayerPrefs.Save();
            ApplyWakeWordMode(value, "利用者が選んだ");
        }

        void ApplyWakeWordMode(bool value, string reason)
        {
            wakeWordMode = value && WakeWordAvailable;
            Debug.Log($"[WakeWord] {(wakeWordMode ? "ウェイクワードで聞き取る" : "いつも聞き取る")}: {reason}");
#if UNITY_IOS && !UNITY_EDITOR
            // モデルは、初めてオンにしたときに読み込む。失敗は wakeFailed の出来事で届く。
            if (wakeWordMode && !wakeWordLoaded) wakeWordLoaded = SrdSpeech_LoadWakeWord($"WakeWord/{wakeWord.model}.onnx", wakeWord.threshold) != 0;
#endif
            WatchWakeWord();
        }

        // 会話が終わったら、ウェイクワードを待つ状態に戻す。会話が続いているかは、ChatdollKit の AIAvatar の Mode で決める（返答のあと
        // conversationTimeout の間は Conversation のまま）。自分から話す発話とリマインダーは、待つ状態を変えない。
        void WatchWakeWord()
        {
            var waiting = wakeWordMode && (waitingForWakeWord || ConversationOver());
            if (waiting == waitingForWakeWord) return;
            waitingForWakeWord = waiting;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_WaitForWakeWord(waiting ? 1 : 0);
#endif
            WaitingForWakeWordChanged?.Invoke();
        }

        bool ConversationOver()
        {
            var now = Time.realtimeSinceStartup;
            // 途中経過は、区切りの文も空の途中経過も届かずに終わることがあるので、更新が止まったら、話しているとみなさない。
            var hearing = now - heardAt < (partialShown ? WakeWaitSeconds : WakeHandoffSeconds);
            if (hearing || now - wokenAt < WakeWaitSeconds || (aiAvatar != null && aiAvatar.Mode >= AIAvatar.AvatarMode.Conversation))
            {
                closingAt = null;
                return false;
            }
            // 時間切れの直前に話し始め、途中経過がまだ届いていない発話を破棄しない。延ばすのは、1 つの発話区間だけにする。
            // 後続の区間でも延ばすと、テレビの声が続く間、戻らない。
            if (closingAt == null)
            {
                closingAt = now;
                closeAt = Mathf.Max(now + WakeVoiceStartSeconds, voiceEndedAt + WakeResultSeconds);
                closingVoice = null;
            }
            if (closingVoice == null && UserSpeaking) closingVoice = vadStartPosition;
            if (closingVoice != null && UserSpeaking && vadStartPosition == closingVoice && now - closingAt < WakeWaitSeconds)
            {
                closeAt = now + WakeResultSeconds;
            }
            if (now < closeAt) return false;
            closingAt = null;
            return true;
        }

        // Swift は、検出した時点で待つのをやめ、直前の音声から SpeechAnalyzer に渡し始めている。
        void OnWake(double position)
        {
            if (!waitingForWakeWord) return;
            waitingForWakeWord = false;
            wokenAt = Time.realtimeSinceStartup;
            wokenPosition = position;
            awaitingRequest = false;
            interjections.Stop();
            // 返答の途中で呼ばれたら、すぐに止める。ウェイクワードは返答の文のエコーではないので、途中経過を待って確かめない。
            if (AIAvatarStopsReply())
            {
                partialBargeInTriggered = true;
                Debug.Log($"[SpeechAnalyzerListener] OnBargeIn を呼んだ: 条件 ウェイクワード、{DescribeDialog()} [位置 {latestPosition:F2} 秒]");
                NotifyReplyStopping();
                OnBargeIn?.Invoke();
            }
            WaitingForWakeWordChanged?.Invoke();
        }

        // 検出のあとの最初の文が、呼びかけだけか。呼びかけだけなら AIAvatar に渡さず、用件を待つ。Alexa Voice Service の UX Attention System も、
        // ウェイクワードのあとは、利用者の要求を待つ状態（Start Listening）になり、要求が無ければ待機に戻る（docs/wake-word.md）。
        // ChatdollKit の AIAvatar には、ウェイクワードだけを聞いたときに返答を作らない設定が無い（OnSpeechListenerRecognized は、
        // ウェイクワードだけの文でも StartDialogAsync を呼ぶ）ので、ここで判断する。
        // 呼びかけは別の表記で認識されることがあるので、文字の一致ではなく、検出した位置よりあとに始まる語が無いことで判断する。
        // 検出はウェイクワードの終わりより遅れることがあり、すぐ続けた短い用件（「止めて」「何時」など）の語が、検出した位置より前に
        // 始まりうるので、文字数と、ウェイクワードの後ろに文字が無いことも見る。語の時刻が無い文は、判断できないので渡す。
        // 句読点にも時刻が付くことがあるので（SpeechPipeline.swift の piece）、文字を含まない部分の時刻は比べない。
        bool IsWakeOnly(SrdSpeechEvent e)
        {
            if (!wakeWordMode || !ShouldListen || wokenPosition is not { } woken) return false;
            var phrase = e.text.IndexOf(wakeWord.phrase, StringComparison.Ordinal);
            var runs = ParseTurnTiming(e.text, e.runs).Runs;
            var starts = runs.Where((run, i) => WordLength(e.text[Math.Min(run.offset, e.text.Length)..(i + 1 < runs.Count ? Math.Min(runs[i + 1].offset, e.text.Length) : e.text.Length)]) > 0)
                .Select(run => run.start - woken).ToList();
            var wakeOnly = starts.Count > 0 && starts.TrueForAll(start => start < 0)
                && (phrase < 0 ? WordLength(e.text) <= WordLength(wakeWord.phrase)
                    : WordLength(e.text[..phrase]) <= WakeOnlyLeadLetters && TailLength(e.text[(phrase + wakeWord.phrase.Length)..]) == 0);
            // 認識した文字は話した内容なので出さない。
            Debug.Log($"[WakeWord] 検出のあとの最初の文: 呼びかけだけ {wakeOnly}、{WordLength(e.text)} 文字、ウェイクワードの表記 {(phrase >= 0 ? "あり" : "なし")}、"
                + $"検出から語の始まりまでの秒 {string.Join("、", starts.Select(start => $"{start:F2}"))} [位置 {latestPosition:F2} 秒]");
            return wakeOnly;
        }

        // 呼びかけの語尾を伸ばすか詰めた文字（「イメリスー」「イメリスっ」）は、用件の文字と数えない。
        static int TailLength(string text) => WordLength(text) - text.Count(c => c is 'ー' or 'っ' or 'ッ');

        // 用件を話し始めるまでの WakeWaitSeconds を、ここから数え直す。過ぎたら、WatchWakeWord がウェイクワードを待つ状態に戻す。
        void AwaitRequest()
        {
            awaitingRequest = true;
            wokenAt = Time.realtimeSinceStartup;
            Debug.Log($"[WakeWord] 呼びかけだけを聞いたので、返答を作らずに用件を待つ [位置 {latestPosition:F2} 秒]");
            RequestAwaited?.Invoke();
        }

        // CompanionScreen のミュートのボタンから呼ぶ。
        public void SetMuted(bool value)
        {
            muted = value;
            ApplyListening(value ? "ミュート" : "ミュートの解除");
        }

        // 0 のサンプルだけが来ている入力を、RemoteIO から AVAudioEngine に切り替える。もう AVAudioEngine なら false。
        public bool UseProvenInput()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return SrdSpeech_UseProvenInput() != 0;
#else
            return false;
#endif
        }

        // CompanionScreen の試し聞きの前後で呼ぶ。
        public void SetPreviewing(bool value)
        {
            previewing = value;
            ApplyListening(value ? "試し聞きの開始" : "試し聞きの終わり");
        }

        bool ShouldListen => !muted && !previewing;

        // 聞き取りを再開してよいかの判断は、ここだけで行う。
        void ApplyListening(string reason)
        {
            var listening = ShouldListen;
            if (listening == IsRecording) return;
            IsRecording = listening;
            if (listening) listeningResumedPosition = latestPosition;
            // Swift は、止めたときに途中経過を破棄し、空の途中経過を送らない。
            else partialShown = false;
            Debug.Log($"[SpeechAnalyzerListener] {(listening ? "聞き取りに戻した" : "聞き取りを止めた")}: {reason}（ミュート {muted}、試し聞き {previewing}）");
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetListening(listening ? 1 : 0);
#endif
        }

        // ChatdollKit の SpeechController が返答の音声を鳴らす AudioSource（試し聞きも同じ AudioSource で鳴らす）。
        AudioSource replyAudio;
        // OnBargeIn の行に、AIAvatar.OnBargeIn が返答を止めるかを決める値（Mode と DialogProcessor.Status）を出すため。
        AIAvatar aiAvatar;
        bool replyAudioPlaying;
        // Item 94。相槌と、返答を待つ間の一言を鳴らす。一言が鳴っている間は、返答と同じく、エコーを SpeechAnalyzer に渡さない。
        [SerializeField] InterjectionVoice interjections;
        enum Sound { None, Waiting, Reply }
        Sound sound;
        // 返答か、返答を待つ間の一言が鳴っている。
        bool replyPlaying => sound != Sound.None;
        bool audioOutputStopped;
        // マイクの操作のために、出力をわざと止めている間は true。
        // 割り込みを保留して返答を一時停止している間も含む。
        public bool AudioOutputPaused => audioOutputStopped || holdingReply;

        // VAD が発話区間の中にあり、ほかの声だけの区間ではない。
        public bool UserSpeaking => vadStartPosition != null && !othersVoice;
        // いまの発話が、返答か一言の再生か、そのエコーと重なる。turn の NativeEventReceived の時点では、その turn の値である。
        public bool UtteranceNearReply => utteranceNearReply || replyPlaying || InEchoTail || NearInterjection;
        // AEC が適応し、鳴らした音声のエコーを消せる。
        public bool EchoCancelled => aecPassesReply;
        // 相槌か一言を鳴らしてよい（聞き取っていて、ほかの音声が鳴っておらず、アプリの出力が止まっていない）。
        public bool CanInterject => ShouldListen && !replyPlaying && !interjections.Playing && !audioOutputStopped;
        // 相槌か一言が鳴っているか、そのエコーが残る間。
        bool NearInterjection => interjections.Playing || Time.realtimeSinceStartup - interjections.LastEndedAt <= EchoTailSeconds;

        bool voiceActive;
        // 対話が続いているか、声（返答、試し聞き、一言）が鳴っている。
        public bool VoiceActive => voiceActive;

        // 対話が続いている間と、声が鳴っている間は、Swift がアプリの出力を止めないようにする（Item 92）。isPlaying だけで判断しないのは、
        // 文と文の間でも false になるため。
        void WatchVoiceActive()
        {
            var active = previewing
                || (replyAudio != null && replyAudio.isPlaying)
                || interjections.Playing
                || (aiAvatar != null && aiAvatar.DialogProcessor.Status != DialogProcessor.DialogStatus.Idling);
            if (active == voiceActive) return;
            voiceActive = active;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetVoiceActive(active ? 1 : 0);
#endif
        }

        bool musicPlaying;

        // 音楽、踊りの曲、環境音が鳴っている間は、0 のマイクから音を戻す操作（アプリの出力を数秒止める）を、Swift が繰り返さないようにする。
        public void SetMusicPlaying(bool playing)
        {
            if (playing == musicPlaying) return;
            musicPlaying = playing;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetMusicPlaying(playing ? 1 : 0);
#endif
        }

        // StartAudioOutput は結果を返さず、始まらなければ返答の声が鳴らないので、始まるまでリトライする。回数でやめると、セッションを
        // 有効にできない状態がそれより長く続いたときに、アプリの音声が戻らない。
        const float AudioOutputRetrySeconds = 1f;
        const int AudioOutputFastRetries = 10;
        const float AudioOutputSlowRetrySeconds = 3f;
        // Swift が始める指示を出さなくても、この秒で始める。Swift が止める最長の約 22 秒（最後の setActive(true) に
        // かかる時間を除く）より長くする。
        const float AudioOutputStopLimitSeconds = 25f;
        // 始まるのを待っている間の、StartAudioOutput を呼んだ回数。待っていなければ 0。
        int audioOutputStarts;
        float audioOutputChangedAt;

        void StopAudioOutput()
        {
            audioOutputStopped = true;
            audioOutputStarts = 0;
            audioOutputChangedAt = Time.realtimeSinceStartup;
            AudioSettings.Mobile.StopAudioOutput();
        }

        void StartAudioOutput()
        {
            audioOutputStopped = false;
            audioOutputStarts++;
            audioOutputChangedAt = Time.realtimeSinceStartup;
            AudioSettings.Mobile.StartAudioOutput();
        }

        void RetryAudioOutput()
        {
            var elapsed = Time.realtimeSinceStartup - audioOutputChangedAt;
            if (audioOutputStopped)
            {
                if (elapsed < AudioOutputStopLimitSeconds) return;
                Debug.LogWarning($"[SpeechAnalyzerListener] Unity の出力を始める指示が {elapsed:F0} 秒来ないので、始める");
                StartAudioOutput();
                return;
            }
            if (audioOutputStarts == 0) return;
            if (elapsed < (audioOutputStarts < AudioOutputFastRetries ? AudioOutputRetrySeconds : AudioOutputSlowRetrySeconds)) return;
            if (AudioSettings.Mobile.audioOutputStarted)
            {
                Debug.Log($"[SpeechAnalyzerListener] Unity の出力が始まった（StartAudioOutput {audioOutputStarts} 回）");
                audioOutputStarts = 0;
                return;
            }
            if (audioOutputStarts == AudioOutputFastRetries) Debug.LogError("[SpeechAnalyzerListener] Unity の出力が始まらない");
            else if (audioOutputStarts < AudioOutputFastRetries) Debug.LogWarning($"[SpeechAnalyzerListener] Unity の出力が始まらないので、StartAudioOutput をもう一度呼ぶ（{audioOutputStarts} 回呼んだ）");
            StartAudioOutput();
        }

        // ChatdollKit の SpeechController.Say は、AudioSource.isPlaying の間、次の文の再生を待つ。同じ値の変化を、再生の
        // 始まりと終わりとしてログに出す。試し聞きでなければ返答の再生とみなし、Swift に伝える。Swift は、その間の音声を
        // SpeechAnalyzer に渡さない（AIAvatarKit の cancel_echo と同じ条件）。
        void WatchReplyAudio()
        {
            var playing = replyAudio != null && replyAudio.isPlaying;
            if (playing != replyAudioPlaying)
            {
                replyAudioPlaying = playing;
                Debug.Log($"[SpeechAnalyzerListener] AudioSource の再生が{(playing ? "始まった" : "終わった")}（試し聞き {previewing}、SpeechAnalyzer に渡さない {playing && !previewing}）");
            }
            var next = playing ? (previewing ? Sound.None : Sound.Reply)
                : interjections.Playing && interjections.Waiting ? Sound.Waiting : Sound.None;
            if (next == sound) return;
            if (next == Sound.Reply && (sound == Sound.Waiting || NearInterjection)) replyAfterInterjectionPosition = PositionNow;
            // 一言から返答に切り替わるときは、一度終わらせる。Swift の replyStart の位置を、返答の文の再生の開始に合わせるため。
            if (sound != Sound.None) ApplySound(Sound.None);
            if (next != Sound.None) ApplySound(next);
        }

        void ApplySound(Sound next)
        {
            sound = next;
            var now = Time.realtimeSinceStartup;
            if (next == Sound.Waiting)
            {
                // NoteSentence を使わないのは、合成を待っている返答の文（未再生）を消すためである。
                var phrase = interjections.Current;
                playingSentence = new ReplySentence
                {
                    Text = phrase.text,
                    Normalized = ReplyEchoMatcher.Normalize(phrase.text),
                    ClipLength = interjections.CurrentLength,
                    AddedAt = now,
                    StartedAt = now
                };
                replySentences.Add(playingSentence);
            }
            else if (next == Sound.Reply)
            {
                // 文は 1 つずつ順に鳴る（SpeechController.Say）ので、鳴り始めた時点で未再生の最後の文が、いま鳴る文。先頭にしないのは、
                // 鳴らなかった文が残っていても、いま鳴る文は最後に足した文だから（NoteSentence が未再生の文を消すので、通常は 1 つだけ）。
                playingSentence = replySentences.FindLast(sentence => sentence.StartedAt == null);
                if (playingSentence != null) playingSentence.StartedAt = now;
            }
            else
            {
                lastReplyEndedAt = now;
                feedingReply = false;
                // Swift は文の再生が終わると、保持した音声を渡す状態（bargeInFeeding）も戻す。vadBargeInTriggered を vadStart でしか
                // 戻さないと、文の境目をまたぐ発話では、次の文で VAD の区間が続いていても SrdSpeech_BargeIn を呼べず、その文の間は
                // 割り込みが確定せず、発話の後半が SpeechAnalyzer に渡らない。ここで戻せば、区間が続いている間は、次の文が鳴り始めた
                // Update で CheckVadBargeIn がもう一度渡し始める（区間の長さは区間の開始から数えるので、すぐ満たす）。
                vadBargeInTriggered = false;
                foreach (var sentence in replySentences)
                {
                    if (sentence.StartedAt != null) sentence.EndedAt ??= now;
                }
            }
            if (next == Sound.Reply && replyStartedAt == null) replyStartedAt = now;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetReplyPlaying(next == Sound.None ? 0 : next == Sound.Reply ? 1 : 2);
#endif
        }

        // 文が鳴り終わったあとに、エコーが残る秒。SrdEcho が測った遅れ（インパルス応答のピーク + 足した参照信号）に 0.5 秒を足す。
        public float EchoTailSeconds => EchoTailMarginSeconds + (echoDelayMs is double delay ? (float)(delay / 1000.0) : 0f);

        bool InEchoTail => !replyPlaying && Time.realtimeSinceStartup - lastReplyEndedAt <= EchoTailSeconds;

        void NoteSentence(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            // ChatdollKit の SpeechController.Say は、OnSayStart を、文の合成の前に呼ぶ。取り消し（割り込み）や合成の失敗で鳴らなかった文は、
            // 未再生のまま残る。Say は文を 1 つずつ処理するので、次の OnSayStart が来た時点で未再生の文は、すべて鳴らなかった文である。
            // 残すと、次の返答で、鳴る文と再生の始まりの位置が 1 つずつずれて対応づき、時刻の比較（設計書 4.2.1）が働かない。
            replySentences.RemoveAll(sentence => sentence.StartedAt == null);
            // 読みが空（記号だけの文）なら、比べる文字が無いので足さない。
            var normalized = ReplyEchoMatcher.Normalize(text);
            if (normalized.Length == 0) return;
            replySentences.Add(new ReplySentence
            {
                Text = text,
                Normalized = normalized,
                ClipLength = clipLengths.TryGetValue(text, out var length) ? length : null,
                AddedAt = Time.realtimeSinceStartup
            });
        }

        void NoteClip(string text, AudioClip clip)
        {
            if (clip == null || string.IsNullOrEmpty(text)) return;
            if (clipLengths.Count >= ClipLengthLimit) clipLengths.Clear();
            clipLengths[text] = clip.length;
            foreach (var sentence in replySentences)
            {
                if (sentence.Text == text) sentence.ClipLength = clip.length;
            }
        }

        void PruneSentences()
        {
            var now = Time.realtimeSinceStartup;
            var keep = Math.Max(EchoSentenceKeepSeconds, EchoTailSeconds);
            replySentences.RemoveAll(s => s.EndedAt is float ended
                ? now - ended > keep
                : s.StartedAt == null && now - s.AddedAt > UnplayedSentenceKeepSeconds);
        }

        // 認識した時刻。turn は語ごとの start（位置、秒）。途中経過は Result.range の end（秒）。どちらも無ければ、時刻を使わない。
        sealed class HeardTiming
        {
            public List<(int offset, double start)> Runs;
            public double? RangeEnd;
            public int OriginalLength;
        }

        static HeardTiming ParseTurnTiming(string text, string runs)
        {
            var parsed = new List<(int offset, double start)>();
            foreach (var part in (runs ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split(':');
                if (pair.Length == 2 && int.TryParse(pair[0], out var offset)
                    && double.TryParse(pair[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var start))
                {
                    parsed.Add((offset, start));
                }
            }
            return new HeardTiming { Runs = parsed, OriginalLength = text.Length };
        }

        static HeardTiming ParsePartialTiming(double heardEnd) => new HeardTiming { RangeEnd = heardEnd >= 0 ? heardEnd : null };

        void NoteInterjection(InterjectionVoice.Phrase phrase, float length)
        {
            var start = PositionNow;
            interjectionEchoes.RemoveAll(e => start - e.end > UnplayedSentenceKeepSeconds);
            interjectionEchoes.Add((InterjectionVoice.NormalizeForEcho(phrase.text), phrase.kind == InterjectionVoice.Listen, start, start + length));
        }

        double EchoDelaySeconds => (echoDelayMs ?? EchoDefaultDelayMs) / 1000.0;

        // 認識した文字の全部が、鳴らした相槌か一言に含まれ、そのエコーが届く時間に認識したものか。ReplyEchoMatcher は 3 文字未満の
        // 一致をエコーとみなさないので、「うん」のような短い句は、ここで比べる。時刻も見るのは、「ちょっと待ってね」のあとの
        // 利用者の「待って」のように、同じ言葉を続けて言った発話を破棄しないためである。
        bool IsInterjectionEcho(string text, HeardTiming heard)
        {
            var normalized = InterjectionVoice.NormalizeForEcho(text);
            if (normalized.Length == 0) return false;
            foreach (var echo in interjectionEchoes)
            {
                var contained = echo.normalized.Contains(normalized);
                if (!contained && !Resembles(echo.normalized, normalized)) continue;
                var first = echo.start + EchoDelaySeconds - InterjectionEchoMarginSeconds;
                var last = echo.end + EchoDelaySeconds + InterjectionEchoMarginSeconds;
                if (heard.Runs != null && heard.Runs.Count > 0)
                {
                    if (heard.Runs[0].start >= first && heard.Runs[^1].start <= last) return true;
                }
                else if (heard.RangeEnd is double end)
                {
                    if (end >= first && end <= last + InterjectionEchoMarginSeconds) return true;
                }
                else if (contained && PositionNow - echo.end <= InterjectionKeepSeconds) return true;
            }
            return false;
        }

        // 認識は、「そっか」のエコーを「そうか」や「どっか」とも書くので、違いが、短い句は 1 文字、4 文字を超える句は 2 文字までなら、
        // 同じ句とみなす（編集距離）。
        static bool Resembles(string phrase, string heard)
        {
            var limit = phrase.Length <= 4 ? 1 : 2;
            if (phrase.Length < 2 || heard.Length < 2 || Math.Abs(phrase.Length - heard.Length) > limit) return false;
            var row = new int[heard.Length + 1];
            for (var j = 0; j <= heard.Length; j++) row[j] = j;
            for (var i = 1; i <= phrase.Length; i++)
            {
                var diagonal = row[0];
                row[0] = i;
                for (var j = 1; j <= heard.Length; j++)
                {
                    var above = row[j];
                    row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (phrase[i - 1] == heard[j - 1] ? 0 : 1));
                    diagonal = above;
                }
            }
            return row[heard.Length] <= limit;
        }

        // 句読点か文の始まりのあとにある、相槌の形。後ろが句読点か文の終わりでないときは、「思うんだ」の「うん」のように、利用者の
        // 言葉の一部であることが多い文字が続くものを除く。句読点が無いときは、助詞など、文節の終わりに多い文字のあとだけを見る。
        // どこでもよいことにすると、「思うん」の「うん」も除く。
        static readonly Regex listenEcho = new(@"(?<=^|[、。！？\s])(?>(?:う[ーぅう]*ん[ー]*|んー*|へ[えぇー]+)+)(?:[、。！？\s]+|$|(?![だでじなすっとざ]))"
            + @"|(?<=[はがをにでもへやてのとねよかたら])(?>(?:う[ーぅう]*ん[ー]*)+|へ[えぇー]+)(?:[、。！？\s]+|$|(?![だでじなすっとざちめどこぱ]))");

        // 相槌の声は、利用者が話している間に鳴らすので、AEC が適応する前は、利用者の文の途中に認識されることがある。エコーが届く時間に
        // 始まる相槌の形だけを除く。全部が相槌の形なら、IsInterjectionEcho で決めるので、除かない。
        void RemoveListenEcho(SrdSpeechEvent e)
        {
            if (aecPassesReply || string.IsNullOrEmpty(e.text)) return;
            var runs = ParseTurnTiming(e.text, e.runs).Runs;
            if (runs.Count == 0) return;
            var removed = 0;
            foreach (Match match in listenEcho.Matches(e.text))
            {
                var run = runs.FindLastIndex(r => r.offset <= match.Index);
                if (run < 0 || match.Length == 0 || match.Length == e.text.Length) continue;
                var at = runs[run].start;
                if (!interjectionEchoes.Exists(i => i.listen
                    && at >= i.start + EchoDelaySeconds - InterjectionEchoMarginSeconds
                    && at <= i.end + EchoDelaySeconds + InterjectionEchoMarginSeconds)) continue;
                var index = match.Index - removed;
                e.text = e.text.Remove(index, match.Length);
                runs = runs.FindAll(r => r.offset < index || r.offset >= index + match.Length)
                    .ConvertAll(r => r.offset < index ? r : (r.offset - match.Length, r.start));
                removed += match.Length;
            }
            if (removed == 0) return;
            e.runs = string.Join(";", runs.ConvertAll(r => FormattableString.Invariant($"{r.offset}:{r.start}")));
            Debug.Log($"[SpeechAnalyzerListener] 利用者の文に混ざった相槌のエコーを {removed} 文字除いた [位置 {latestPosition:F2} 秒]");
        }

        // 認識した文字のうち、いま残している返答の文に含まれない文字数。文が無ければ、全部が含まれない文字になる。3 文字以上の一致は、
        // 返答のその部分が鳴った時刻にエコーが届く頃に認識したときだけ消す（設計書 4.2.1）。
        (int sentences, int matched, int unmatched, string matches) CompareWithReply(string text, HeardTiming heard)
        {
            PruneSentences();
            var normalized = ReplyEchoMatcher.Normalize(text);
            if (replySentences.Count == 0) return (0, 0, normalized.Length, "");
            var offsets = new List<int>(replySentences.Count);
            var length = 0;
            foreach (var sentence in replySentences)
            {
                offsets.Add(length);
                length += sentence.Normalized.Length;
            }
            var reply = string.Concat(replySentences.ConvertAll(s => s.Normalized));
            var delay = EchoDelaySeconds;
            var missing = 0;
            var found = new List<ReplyEchoMatcher.Match>();
            (bool, double?) Judge(int replyIndex, int textIndex, int matchLength)
            {
                var k = offsets.FindLastIndex(offset => offset <= replyIndex);
                var sentence = replySentences[k];
                var perChar = sentence.ClipLength is float clip && sentence.Normalized.Length > 0 ? clip / (double)sentence.Normalized.Length : (double?)null;
                if (perChar == null || sentence.PlayStart == null || heard == null)
                {
                    missing++;
                    return (true, null);
                }
                var played = sentence.PlayStart.Value + perChar.Value * (replyIndex - offsets[k]);
                double? heardAt = null;
                if (heard.Runs != null && heard.Runs.Count > 0 && normalized.Length > 0)
                {
                    // 読みに直した位置を、認識した文字の位置に按分で戻し、その位置を含む語の start を使う。
                    var position = (int)(textIndex * (double)heard.OriginalLength / normalized.Length);
                    var index = Math.Max(0, heard.Runs.FindLastIndex(r => r.offset <= position));
                    heardAt = heard.Runs[index].start;
                }
                else if (heard.RangeEnd is double end)
                {
                    // 途中経過の語の時刻は当てにならない（SrdSpeech.swift の 354 行）ので、結果の終わりから、残りの読みの文字数 ×
                    // 返答の 1 文字あたりの秒を引いて求める。
                    heardAt = end - (normalized.Length - textIndex) * perChar.Value;
                }
                if (heardAt == null)
                {
                    missing++;
                    return (true, null);
                }
                var d = heardAt.Value - (played + delay);
                return (d >= EchoEarliestSeconds && d <= EchoLatestSeconds, d * 1000);
            }
            var (matched, unmatched) = ReplyEchoMatcher.Count(normalized, reply, (i, j, n) => Judge(i, j, n), found);
            timingMissing += missing;
            return (replySentences.Count, matched, unmatched, DescribeMatches(found, missing));
        }

        // 一致ごとの d と、消したか（本文は出さない）。多いときは先頭の 6 件。
        static string DescribeMatches(List<ReplyEchoMatcher.Match> found, int missing)
        {
            var shown = new List<string>();
            foreach (var match in found)
            {
                if (shown.Count == 6) break;
                shown.Add($"{match.Length} 文字 d {(match.DMs is double d ? $"{d:F0} ms" : "なし")} {(match.Erased ? "消した" : "消さなかった")}");
            }
            return $"3 文字以上の一致 {found.Count} 件（{string.Join("、", shown)}）、時刻を使えず 4.2 の判定にした一致 {missing} 件";
        }

        string DescribeReplyTiming() => replyPlaying
            ? "返答の再生中"
            : $"返答の再生が終わってから {Time.realtimeSinceStartup - lastReplyEndedAt:F2} 秒（エコーの残り {EchoTailSeconds:F2} 秒）";

        void CheckPartialBargeIn(string text, double heardEnd)
        {
            // Swift は、区切ったら空の partial を送る。ChatdollKit が final で戻すのと同じく、発話ごとに 1 回にする。
            if (string.IsNullOrEmpty(text))
            {
                partialBargeInTriggered = false;
                echoSuppressionLogged = false;
                return;
            }
            if (replyPlaying || InEchoTail || NearInterjection) utteranceNearReply = true;
            // 相槌と一言のエコーでは、割り込まない。
            if (utteranceNearReply && IsInterjectionEcho(text, ParsePartialTiming(heardEnd))) return;
            // Item 36: 返答の再生中に途中経過が出るのは、AEC が適応している間と、VAD の区間で保持した音声を渡し始めたあと（feedingReply）。
            // どちらでもなければ、返答の再生中の途中経過は、この発話より前の音声に対するものなので割り込まない。
            if ((replyPlaying && !aecPassesReply && !feedingReply) || partialBargeInTriggered) return;
            // 保留中は、文字が出ている間、保留を続ける（文字が 2 秒出なければ再開する）。
            if (holdingReply)
            {
                holdDeadline = Time.realtimeSinceStartup + AecResumeSeconds;
                return;
            }
            // Item 36: 割り込みは、VAD の区間ではなく、途中経過の文字のうち、返答の文に含まれない文字数で確定する。
            var compared = CompareWithReply(text, ParsePartialTiming(heardEnd));
            var shouldBargeIn = BargeInCondition != null
                ? BargeInCondition(text, 0f)
                : compared.unmatched >= BargeInMinTextLength;
            if (!shouldBargeIn)
            {
                // 割り込みの判定のログ（本文は出さない）。エコーとして止めなかった発話ごとに 1 回。
                if (compared.matched > 0 && !echoSuppressionLogged)
                {
                    echoSuppressionLogged = true;
                    Debug.Log($"[SpeechAnalyzerListener] 割り込みの判定: エコーとして止めなかった。途中経過 {text.Length} 文字、返答の文に含まれた {compared.matched} 文字、含まれなかった {compared.unmatched} 文字、比べた文 {compared.sentences} 文、{compared.matches}、{DescribeReplyTiming()}、VAD の区間の開始 {DescribeVadStart()} [位置 {latestPosition:F2} 秒]");
                }
                return;
            }
            // 返答を止める割り込みは、AEC の出力を使う間、warmup のあとに、保留にして確定を待つ。
            if (sound == Sound.Reply && aecPassesReply && AIAvatarStopsReply())
            {
                var elapsed = replyStartedAt is float started ? Time.realtimeSinceStartup - started : 0f;
                if (elapsed < AecWarmupSeconds) return;
                HoldReply(text.Length, elapsed);
                return;
            }
            partialBargeInTriggered = true;
            interjections.Stop();
            Debug.Log($"[SpeechAnalyzerListener] OnBargeIn を呼んだ: 条件 途中経過のうち返答の文に含まれない文字、判定 止めた。途中経過 {text.Length} 文字、返答の文に含まれた {compared.matched} 文字、含まれなかった {compared.unmatched} 文字、比べた文 {compared.sentences} 文、{compared.matches}、{DescribeReplyTiming()}、VAD の区間の開始 {DescribeVadStart()}、AEC が適応済み {aecPassesReply}、{DescribeDialog()} [位置 {latestPosition:F2} 秒]");
            NotifyReplyStopping();
            OnBargeIn?.Invoke();
        }

        // 返答の再生を AudioListener.pause で止める。AudioSource.Pause は使わない。ChatdollKit の SpeechController.Say は、
        // AudioSource.isPlaying の間だけ次の文を待つ（SpeechController.cs の while ループ）ので、isPlaying が false になる
        // AudioSource.Pause だと、止めている間に次の文を鳴らし始める。AudioListener.pause は、
        // Say が使う PlayOneShot で鳴らした音の isPlaying を true のままにする。Play で鳴らした音では false になる（Unity 6000.3.30f1 の
        // エディターで測定）ので、返答を Play で鳴らす実装に変えると、この方法は使えない。
        void HoldReply(int length, float elapsed)
        {
            holdingReply = true;
            holdDeadline = Time.realtimeSinceStartup + AecResumeSeconds;
            AudioListener.pause = true;
            Debug.Log($"[SpeechAnalyzerListener] 割り込みを保留して返答を一時停止した: 条件 途中経過、{length} 文字、返答の再生が始まってから {elapsed:F2} 秒（適応の待ち {AecWarmupSeconds:F1} 秒）、確定が無く文字が {AecResumeSeconds:F1} 秒出なければ再開する、{DescribeDialog()} [位置 {latestPosition:F2} 秒]");
        }

        // 確定が来たら割り込みを確定し、文字が AecResumeSeconds 出なかったら返答を再開する。
        void EndHold(bool confirmed)
        {
            if (!holdingReply) return;
            holdingReply = false;
            AudioListener.pause = false;
            Debug.Log($"[SpeechAnalyzerListener] 保留した割り込みを{(confirmed ? "確定した（返答を止める）" : "取り消して返答を再開した（確定の文字が来なかった）")}、{DescribeDialog()} [位置 {latestPosition:F2} 秒]");
            if (!confirmed) return;
            partialBargeInTriggered = true;
            NotifyReplyStopping();
            OnBargeIn?.Invoke();
        }

        void OnDisable()
        {
            // 保留したまま無効になると、音が戻らない。
            if (holdingReply)
            {
                holdingReply = false;
                AudioListener.pause = false;
            }
        }

        void CheckVadBargeIn()
        {
            // AEC の出力を使う間は、SpeechAnalyzer に返答の再生中も音声が渡るので、途中経過で割り込む（CheckPartialBargeIn）。
            // VAD の区間で割り込むと、返答の warmup と保留を迂回する。
            if (aecPassesReply) return;
            // 返答を待つ間の一言は、エコーと利用者の声を Swift が音で分ける（interjectionUser の出来事）。
            if (sound == Sound.Waiting) return;
            if (!ShouldListen || waitingForWakeWord || !replyPlaying || vadBargeInTriggered || vadStartPosition is not double segmentStart) return;
            var start = Math.Max(Math.Max(segmentStart, listeningResumedPosition), replyAfterInterjectionPosition);
            var duration = (float)(latestPosition - start);
            var shouldBargeIn = BargeInCondition != null
                ? BargeInCondition(null, duration)
                : duration >= BargeInMinDuration;
            if (!shouldBargeIn) return;
            vadBargeInTriggered = true;
            // OnBargeIn の中で StopChatAsync が Status を変えうるので、呼ぶ前に読む。
            var stopsReply = AIAvatarStopsReply();
            // Item 36: VAD の区間では返答を止めない（AIAvatar.OnBargeIn も ReplyStopping も呼ばない）。キャラの声のエコーも VAD は発話と
            // 判定する（ビルド 602）。保持した音声を SpeechAnalyzer に渡し始め、返答は鳴らし続ける。止めるかは、途中経過のうち、
            // 返答の文に含まれない文字数で決める（CheckPartialBargeIn）。止めない場合に渡さないのは、AIAvatar が返答を止めない
            // とき（Mode が Conversation 未満、Status が Responding 以外）に、鳴り続ける返答の声を SpeechAnalyzer に渡さないため。
            Debug.Log($"[SpeechAnalyzerListener] 割り込みの判定: VAD の発話区間が {duration:F2} 秒続いたので、保持した音声を SpeechAnalyzer に渡し始める（返答は止めない）。数え始めた位置 {start:F2} 秒、区間の開始 {segmentStart:F2} 秒、返答の音声の再生中 {replyPlaying}、{DescribeDialog()}、渡す {stopsReply} [位置 {latestPosition:F2} 秒]");
            if (stopsReply)
            {
                feedingReply = true;
#if UNITY_IOS && !UNITY_EDITOR
                SrdSpeech_BargeIn(start);
#endif
            }
        }

        string DescribeVadStart() => vadStartPosition is double position ? $"{position:F2} 秒（長さ {latestPosition - position:F2} 秒）" : "区間の外";

        // AIAvatar.OnBargeIn（private）が返答を止める条件と同じ値を読む。ChatdollKit v0.8.16 の AIAvatar.cs の OnBargeIn は、
        // StopResponseOnBargeIn が true で、Mode が Conversation 以上で、DialogProcessor.Status が Responding のときに
        // StopChatAsync を呼ぶ。ChatdollKit を更新したら、この条件を読み直す。
        bool AIAvatarStopsReply() => aiAvatar != null
            && aiAvatar.StopResponseOnBargeIn
            && aiAvatar.Mode >= AIAvatar.AvatarMode.Conversation
            && aiAvatar.DialogProcessor.Status == DialogProcessor.DialogStatus.Responding;

        // 1 つの返答で 1 回だけ呼ぶ。割り込みのあと、Status が変わる前に turn が届いて 2 回呼ぶと、CompanionState が、続けて取り消された発言を
        // つないだ値を、最後の発言だけで上書きする。
        void NotifyReplyStopping()
        {
            if (replyStopNotified || !AIAvatarStopsReply()) return;
            replyStopNotified = true;
            ReplyStopping?.Invoke();
        }

        // AIAvatar.OnBargeIn は、Mode が Conversation 以上で DialogProcessor.Status が Responding のときだけ返答を止める。
        string DescribeDialog() => aiAvatar == null
            ? "AIAvatar なし"
            : $"AIAvatar の Mode {aiAvatar.Mode}、DialogProcessor.Status {aiAvatar.DialogProcessor.Status}";

        void Awake() => wakeWord = AvatarProfile.Parse(profile.text).wakeWord;

        void Start()
        {
            var speechController = GetComponent<SpeechController>();
            replyAudio = speechController.AudioSource;
            // 鳴る文の長さを、SpeechSynthesizerFunc が返す clip から、本文をキーにして覚える（clipLengths）。AIAvatar が Awake で設定した
            // 関数を包む。
            var previousSynthesizer = speechController.SpeechSynthesizerFunc;
            if (previousSynthesizer != null)
            {
                speechController.SpeechSynthesizerFunc = async (text, parameters, token) =>
                {
                    var clip = await previousSynthesizer(text, parameters, token);
                    NoteClip(text, clip);
                    return clip;
                };
            }
            // AIAvatar が Awake で設定した OnSayStart（字幕）は残したまま重ねる。鳴らす文の本文を、エコーの判定に使う。
            var previousOnSayStart = speechController.OnSayStart;
            speechController.OnSayStart = (voice, token) =>
            {
                previousOnSayStart?.Invoke(voice, token);
                NoteSentence(voice.Text);
            };
            // Item 36: AEC の参照信号。AudioListener は SceneBuilder が置いたカメラにある。
            var listener = FindAnyObjectByType<AudioListener>();
            if (listener == null)
            {
                Debug.LogError("[SpeechAnalyzerListener] AudioListener が無いので、AEC の参照信号を渡せない");
            }
            else if (listener.GetComponent<ReplyEchoReference>() == null)
            {
                listener.gameObject.AddComponent<ReplyEchoReference>();
            }
            interjections.Sounded += NoteInterjection;
            aiAvatar = GetComponent<AIAvatar>();
            // AIAvatar が Awake で設定した OnEndAsync は残したまま重ねる（AvatarGestures と同じ）。
            var dialogProcessor = aiAvatar.DialogProcessor;
            var previousOnEnd = dialogProcessor.OnEndAsync;
            dialogProcessor.OnEndAsync = async (endConversation, token) =>
            {
                if (previousOnEnd != null) await previousOnEnd(endConversation, token);
                NotifyDialogEnded(endConversation, token.IsCancellationRequested);
            };
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_Start(OnNativeEvent, "ja-JP");
#else
            events.Enqueue(new SrdSpeechEvent { kind = "model", text = "エディタでは動かない（Swift のプラグインは iOS の実機だけ）" });
#endif
            ApplyWakeWordMode(PlayerPrefs.GetInt(WakeWordPrefsKey, 0) == 1, "保存した設定");
        }

        // abb1735 で StartListening が SrdSpeech_SetListening(1) を呼んでいた時点と条件（ミュート中と試し聞き中は呼ばない）に合わせる。
        void NotifyDialogEnded(bool endConversation, bool cancelled)
        {
            var listening = ShouldListen;
            Debug.Log($"[SpeechAnalyzerListener] 対話の終わり（DialogProcessor.OnEndAsync）: endConversation {endConversation}、取り消し済み {cancelled}、Swift に伝える {listening}（ミュート {muted}、試し聞き {previewing}） [位置 {latestPosition:F2} 秒]");
            replyStartedAt = null;
            if (!listening) return;
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_DialogEnded();
#endif
        }

        void Update()
        {
            while (events.TryDequeue(out var e))
            {
                latestPosition = e.position;
                latestPositionAt = Time.realtimeSinceStartup;
                if (e.kind == "turn") RemoveListenEcho(e);
                Log(e);
                NativeEventReceived?.Invoke(e);
                switch (e.kind)
                {
                    case "wake":
                        OnWake(e.position);
                        break;
                    case "wakeFailed":
                        // 何を言っても反応しない状態にしないよう、いつも聞き取る。設定は消さず、次の起動でもう一度試す。
                        wakeWordLoaded = false;
                        ApplyWakeWordMode(false, "検出器を使えない");
                        break;
                    case "turn":
                        partialShown = false;
                        heardAt = Time.realtimeSinceStartup;
                        // 句読点だけの発話と、返答の文のエコーだけの発話は、保留した割り込みも確定せず、AIAvatar に渡さない。
                        if (FilterTurn(e.text, e.runs, e.likelyNoise))
                        {
                            EndHold(true);
                            if (IsWakeOnly(e)) AwaitRequest();
                            else
                            {
                                TurnLikelyNoise = e.likelyNoise;
                                Deliver(e.text);
                            }
                        }
                        else
                        {
                            EndHold(false);
                        }
                        wokenPosition = null;
                        break;
                    case "partial":
                        partialShown = !string.IsNullOrEmpty(e.text);
                        if (partialShown) heardAt = Time.realtimeSinceStartup;
                        CheckPartialBargeIn(e.text, e.heardEnd);
                        if (ShouldListen && !utteranceNearReply && !string.IsNullOrEmpty(e.text)) PartialHeard?.Invoke(e.text);
                        break;
                    case "vadStart":
                        // SpeechListenerBase と同じく、録音（発話区間）ごとに 1 回にする。
                        vadStartPosition = e.position;
                        vadBargeInTriggered = false;
                        if (replyPlaying || InEchoTail || NearInterjection) utteranceNearReply = true;
                        break;
                    case "aec":
                        aecPassesReply = e.listening;
                        break;
                    case "audioOutput":
                        // Item 92。止めている間の返答の声は、出力を始めたときに、止めた位置から続きが鳴る。
                        if (!e.listening) StopAudioOutput();
                        else if (audioOutputStopped) StartAudioOutput();
                        break;
                    case "display":
                        SrdDisplaySwitch.ConnectAfterMicrophoneCheck();
                        break;
                    case "echoDelay":
                        echoDelayMs = e.echoDelayMs;
                        break;
                    case "replyStart":
                        // Swift が SrdSpeech_SetReplyPlaying(1) を受けた時点の、時間軸の位置。いま鳴る文の再生の開始とみなす。
                        if (playingSentence != null && playingSentence.PlayStart == null) playingSentence.PlayStart = e.position;
                        break;
                    case "othersVoice":
                        // vadStartPosition を null にしないのは、割り込みの判定（CheckVadBargeIn）が、この区間の長さを使うため。
                        othersVoice = e.text == "start";
                        if (othersVoice) voiceEndedAt = Time.realtimeSinceStartup;
                        break;
                    case "vadEnd":
                        if (UserSpeaking) voiceEndedAt = Time.realtimeSinceStartup;
                        vadStartPosition = null;
                        othersVoice = false;
                        break;
                    case "interjectionUser":
                        interjections.Stop();
                        break;
                }
            }
            WatchReplyAudio();
            WatchVoiceActive();
            RetryAudioOutput();
            if (holdingReply && (!aecPassesReply || Time.realtimeSinceStartup >= holdDeadline)) EndHold(false);
            if (aiAvatar != null && aiAvatar.DialogProcessor.Status != DialogProcessor.DialogStatus.Responding) replyStopNotified = false;
            CheckVadBargeIn();
            WatchWakeWord();
        }

        static void Log(SrdSpeechEvent e)
        {
            // 観測（Item 46）。Swift で起きた時刻と、そのときの時間軸の位置を行末に付ける。error の行には付けない
            // （Sentry は error の行を issue にまとめるので、行ごとに違う値を入れると issue が分かれる）。
            var at = $" [swift {e.swiftMs:F0} ms、位置 {e.position:F2} 秒]";
            switch (e.kind)
            {
                case "partial":
                case "turn":
                    // 認識した文字は話した内容そのものなので、ログには長さだけを出す。
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text.Length} chars{at}");
                    break;
                case "level":
                    // 0.25 秒ごとに届くので、CompanionScreen が 5 秒ごとにまとめて出す。
                    break;
                case "vadStart":
                case "vadBase":
                    // 同じ位置を obsVad の行に出している。
                    break;
                case "backchannel":
                    // 1 分に 20〜30 回届く。反応したときに、ListeningReactions がログに出す。
                    break;
                case "replyStart":
                    // 文ごとに 1 回届く。値は playingSentence に入れるだけで、ログには出さない。
                    break;
                case "listening":
                    Debug.Log($"[SpeechAnalyzer] listening: {e.listening} {e.text}{at}");
                    break;
                case "engine":
                    Debug.Log($"[SpeechAnalyzer] engine: {(e.engineRunning ? "running" : "stopped")} {e.text}{at}");
                    break;
                case "wakeFailed":
                case "error":
                    Debug.LogError($"[SpeechAnalyzer] {e.text}");
                    break;
                default:
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text}{at}");
                    break;
            }
        }

        // Item 36: 返答の再生中か、再生が終わってからエコーの残りの間に始まった発話の turn は、返答の文に含まれない文字が
        // BargeInMinTextLength 未満なら、AIAvatar に渡さない。含まれない文字が足りていれば、返答の文に含まれる部分も削らずに渡す
        // （利用者が返答の言葉を繰り返したときに、発話を変えないため）。本文は出さず、文字数だけをログに出す。渡すなら true。
        bool FilterTurn(string text, string runs, bool likelyNoise)
        {
            var near = utteranceNearReply || replyPlaying || InEchoTail || NearInterjection;
            utteranceNearReply = false;
            // 会話の直後（AIAvatar の Mode が Conversation）は、句読点だけの文でも AIAvatar が LLM に送るので、渡さない。
            if (!string.IsNullOrEmpty(text) && WordLength(text) == 0)
            {
                Debug.Log($"[SpeechAnalyzerListener] turn の判定: 句読点だけなので破棄した。turn {text.Length} 文字 [位置 {latestPosition:F2} 秒]");
                return false;
            }
            // 渡すと、AIAvatar が、返答を待っている前の要求を取り消す。返答の再生中と同じく、BargeInMinTextLength 未満では取り消さない。
            if (likelyNoise && !WakeWordMode && WordLength(text) < BargeInMinTextLength && aiAvatar.DialogProcessor.Status != DialogProcessor.DialogStatus.Idling)
            {
                Debug.Log($"[SpeechAnalyzerListener] turn の判定: 返答を待つ間の、物音から認識した疑いのある短い文なので破棄した。turn {text.Length} 文字 [位置 {latestPosition:F2} 秒]");
                NoiseTurnDropped?.Invoke();
                return false;
            }
            if (!near || string.IsNullOrEmpty(text)) return true;
            var heard = ParseTurnTiming(text, runs);
            if (IsInterjectionEcho(text, heard))
            {
                Debug.Log($"[SpeechAnalyzerListener] turn の判定: 相槌か一言のエコーとして破棄した。turn {text.Length} 文字 [位置 {latestPosition:F2} 秒]");
                return false;
            }
            var compared = CompareWithReply(text, heard);
            var pass = compared.sentences == 0 || compared.unmatched >= BargeInMinTextLength;
            Debug.Log($"[SpeechAnalyzerListener] turn の判定: {(pass ? "渡した" : "エコーとして破棄した")}。{DescribeReplyTiming()}、turn {text.Length} 文字、返答の文に含まれた {compared.matched} 文字、含まれなかった {compared.unmatched} 文字、比べた文 {compared.sentences} 文、{compared.matches} [位置 {latestPosition:F2} 秒]");
            return pass;
        }

        void Deliver(string text)
        {
            if (OnRecognized == null)
            {
                Debug.LogError("[SpeechAnalyzerListener] AIAvatar がこの ISpeechListener を登録していないので、文を破棄した");
                return;
            }
            // 聞き取りを止めている間に、キューに残っていた turn は渡さない（ミュート、試し聞き）。
            if (!ShouldListen)
            {
                Debug.Log($"[SpeechAnalyzerListener] 聞き取りを止めている間にキューに入った発話（{text.Length} 文字）を破棄した（ミュート {muted}、試し聞き {previewing}）");
                return;
            }
            // Swift が返答の再生中に区切った文は、割り込みを経ずに返答を止める。返答が鳴り始める前に呼ばないのは、Status は最初の文の前から
            // Responding なので、返答を待つ間の短い文でも、取り消した発言の記録（CompanionState の unansweredRequest）が変わるため。
            if (replyStartedAt != null) NotifyReplyStopping();
            awaitingRequest = false;
            TurnAccepted?.Invoke(text);
            OnRecognized(text).Forget();
        }

        // Swift はメインスレッドから呼ぶが、受け取ったら積むだけにし、Update で処理する。
        [AOT.MonoPInvokeCallback(typeof(NativeEvent))]
        static void OnNativeEvent(IntPtr json)
        {
            events.Enqueue(JsonUtility.FromJson<SrdSpeechEvent>(Marshal.PtrToStringUTF8(json)));
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdSpeech_Start(NativeEvent callback, string locale);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetTurnConfig(double silenceSeconds, double minSpeechSeconds);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetListening(int listening);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetReplyPlaying(int playing);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetVoiceActive(int active);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetMusicPlaying(int playing);

        [DllImport("__Internal")]
        static extern void SrdSpeech_DialogEnded();

        [DllImport("__Internal")]
        static extern void SrdSpeech_BargeIn(double position);

        [DllImport("__Internal")]
        static extern int SrdSpeech_LoadWakeWord(string path, float threshold);

        [DllImport("__Internal")]
        static extern void SrdSpeech_WaitForWakeWord(int waiting);

        [DllImport("__Internal")]
        static extern int SrdSpeech_UseProvenInput();
#endif
    }
}
