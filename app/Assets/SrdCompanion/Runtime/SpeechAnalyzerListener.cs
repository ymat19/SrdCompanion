using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ChatdollKit.Dialog;
using ChatdollKit.LLM;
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
    }

    // 端末上の SpeechAnalyzer（Plugins/iOS/SrdSpeech.swift）との橋渡し。Swift からの出来事をログに出し、表示する側
    // （CompanionScreen）に配り、話し終えたとみなした文を ChatdollKit の AIAvatar に渡す。AIAvatar は同じ
    // GameObject の ISpeechListener を Awake で探すので、AIAvatar と同じ GameObject に置く。マイクは Swift 側の
    // AVAudioEngine が持つ。
    //
    // 返答の音声が鳴り始めるまでは聞き取りを続け、その間に確定した後続の発話は、前の発話と連結して AIAvatar に渡し直す
    // （AIAvatar の StartDialogAsync が、前の対話を取り消す）。AIAvatar は要求を受けた時点で StopListening を呼ぶが
    // （MicrophoneMuteBy が StopListener）、その時点ではまだ音声が鳴っておらず、エコーが無いので、ここでは止めない。
    // 止めるのは、SpeechController の AudioSource が鳴り始めた時点。ChatdollKit の mergeRequestThreshold を使わないのは、
    // 秒数で判断し、英語の固定の文を本文に足すため。HandlePlayingSamples を使わないのは、設定すると Say の再生の分岐が
    // 変わるため（SpeechController.cs:83〜137）。
    public sealed class SpeechAnalyzerListener : MonoBehaviour, ISpeechListener
    {
        // ChatdollKit の AIAvatar が ChangeSessionConfig で渡した、録音を止める無音の秒と、認識に渡す最短の秒。
        // 受け取るまでは Swift は区切らない。
        float silenceDurationThreshold = float.MinValue;
        float minRecordingDuration = float.MinValue;

        public event Action<SrdSpeechEvent> NativeEventReceived;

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
        public Func<string, float, bool> BargeInCondition { get; set; }
        public bool IsRecording { get; private set; } = true;
        public bool IsVoiceDetected => false;

        // 話し終えたかの値は、ChatdollKit の AIAvatar が会話の状態ごとに渡す（Awake で待機中の値、状態が変わるたびにその
        // 状態の値）。SpeechListenerBase.ChangeSessionConfig と同じく、float.MinValue の引数は前の値のままにする。
        // 使うのは無音と最短で、最長は使わない。RecordingSession は最長を超えた録音を認識せずに捨てるが、ここは認識を流し
        // 続けて途中経過を出す作りで、待機中の最長 3 秒を当てると、それより長い発話を捨てることになるため。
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

        // 聞き取りの状態。聞き取ってよいのは、ミュート中でなく、試し聞きの再生中でなく、返答の音声が鳴り始めていないとき。
        bool muted;
        bool previewing;
        bool replyStarted;
        // AIAvatar が StopListening を呼んだ回数から、StartListening を呼んだ回数を引いた数（開いている対話の数）。
        // 連結で取り消された前の対話の StartListening は、新しい対話の StopListening より後に呼ばれるので、数えないと、
        // 前の対話が終わった時点で、返答の状態を消してしまう。
        int openDialogs;
        int stopCalls;
        // 返答の音声が鳴る前に後続の発話が来たら、これに連結して渡し直す。null なら連結しない。
        string pendingText;
        int mergeCount;
        // ScreenMessageWindow が利用者の発言を出すときに、書き換える前半の文（CompanionScreen.ShowUserMessage が使う）。
        string replacingText;
        // いまの対話で、声の無い項目（身振りと表情だけ）を表示した数（取り消した返答の身振りが残った回数のログに使う）。
        int voicelessShown;
        // いまの対話で、声のある項目のうち、身振りか表情が付いた項目を表示した数。AnimatedSay は声より先に身振りと表情を
        // 出すので、返答の音声が鳴る前に取り消しても、その身振りと表情は再生される。
        int gestureShown;
        // いまの対話で、LLM のストリームを最後まで受信したか。受信していれば、aiavatar はその発言と返答を履歴に保存している。
        bool streamEnded;
        AudioSource replyAudio;

        // AIAvatar が対話の終わり（OnEndAsync）で呼ぶ。
        public void StartListening(bool stopBeforeStart = false)
        {
            openDialogs = Math.Max(0, openDialogs - 1);
            if (openDialogs > 0) return;
            replyStarted = false;
            ClearPending("対話が終わった");
            ApplyListening("対話が終わった");
        }

        // AIAvatar が要求を受けた時点（OnRequestRecievedAsync）で呼ぶ。返答の音声が鳴るまでは止めない。
        public void StopListening()
        {
            openDialogs++;
            stopCalls++;
        }

        // CompanionScreen のミュートのボタンから呼ぶ。
        public void SetMuted(bool value)
        {
            muted = value;
            ApplyListening(value ? "ミュート" : "ミュートの解除");
        }

        // CompanionScreen の試し聞きの前後で呼ぶ。試し聞きは返答を取り消すので、連結用の文も消す。
        public void SetPreviewing(bool value)
        {
            previewing = value;
            if (value) ClearPending("試し聞き");
            ApplyListening(value ? "試し聞きの開始" : "試し聞きの終わり");
        }

        // CompanionScreen の「止める」ボタンから、AIAvatar.StopChat の前に呼ぶ。
        public void ClearPending(string reason)
        {
            if (pendingText == null) return;
            Debug.Log($"[SpeechAnalyzerListener] 連結用の文（{pendingText.Length} 文字）を消した: {reason}");
            pendingText = null;
        }

        // CompanionScreen.ShowUserMessage が呼ぶ。連結して渡し直した直後なら、書き換える前半の文を返す。
        public string TakeReplacingText()
        {
            var text = replacingText;
            replacingText = null;
            return text;
        }

        bool ShouldListen => !muted && !previewing && !replyStarted;

        // 聞き取りを再開してよいかの判断は、ここだけで行う。
        void ApplyListening(string reason)
        {
            var listening = ShouldListen;
            if (listening == IsRecording) return;
            IsRecording = listening;
            Debug.Log($"[SpeechAnalyzerListener] {(listening ? "聞き取りに戻した" : "聞き取りを止めた")}: {reason}（ミュート {muted}、試し聞き {previewing}、返答の再生 {replyStarted}、開いている対話 {openDialogs}）");
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetListening(listening ? 1 : 0);
#endif
        }

        void Start()
        {
            // AIAvatar が Awake で設定した処理を残したまま重ねる（AvatarGestures と同じ手順）。
            replyAudio = GetComponent<SpeechController>()?.AudioSource;
            var contentProcessor = GetComponent<LLMContentProcessor>();
            if (contentProcessor != null)
            {
                var show = contentProcessor.ShowContentItemAsync;
                contentProcessor.ShowContentItemAsync = async (item, token) =>
                {
                    if (item.Data is AnimatedVoiceRequest request)
                    {
                        if (!HasVoice(request)) voicelessShown++;
                        else if (HasGesture(request)) gestureShown++;
                    }
                    if (show != null) await show(item, token);
                };
            }
            // OnStreamingEnd は要求のたびに LLMServiceExtensions から LLM のサービスへ設定し直されるので、
            // LLMServiceExtensions の側に重ねる（ConversationContextStore と同じ）。
            var dialog = GetComponent<DialogProcessor>();
            if (dialog != null)
            {
                var previousEnd = dialog.LLMServiceExtensions.OnStreamingEnd;
                dialog.LLMServiceExtensions.OnStreamingEnd = async (text, payloads, llmSession, token) =>
                {
                    // 取り消した対話の通知が、次の対話の値を変えないようにする。
                    if (!token.IsCancellationRequested) streamEnded = true;
                    if (previousEnd != null) await previousEnd(text, payloads, llmSession, token);
                };
            }
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_Start(OnNativeEvent, "ja-JP");
#else
            events.Enqueue(new SrdSpeechEvent { kind = "model", text = "エディタでは動かない（Swift のプラグインは iOS の実機だけ）" });
#endif
        }

        void Update()
        {
            // 先に、返答の音声が鳴り始めたかを見る。鳴り始めたフレームでは、そのあとの turn を連結しない。
            // 試し聞きは同じ AudioSource で鳴るので、試し聞き中は見ない。
            if (!replyStarted && openDialogs > 0 && !previewing && replyAudio != null && replyAudio.isPlaying)
            {
                replyStarted = true;
                Debug.Log("[SpeechAnalyzerListener] 返答の音声が鳴り始めた");
                ClearPending("返答の音声が鳴り始めた");
                ApplyListening("返答の音声が鳴り始めた");
            }
            while (events.TryDequeue(out var e))
            {
                Log(e);
                NativeEventReceived?.Invoke(e);
                if (e.kind == "turn")
                {
                    Deliver(e.text);
                }
            }
        }

        static bool HasVoice(AnimatedVoiceRequest request)
        {
            foreach (var animatedVoice in request.AnimatedVoices)
            {
                foreach (var voice in animatedVoice.Voices)
                {
                    if (!string.IsNullOrWhiteSpace(voice.Text)) return true;
                }
            }
            return false;
        }

        // AIAvatar は、表情のタグが無い 1 文目に Neutral を足す（AIAvatar.cs の HandleSplittedText）。Neutral は表情を
        // 戻すだけなので、数えない。
        static bool HasGesture(AnimatedVoiceRequest request)
        {
            foreach (var animatedVoice in request.AnimatedVoices)
            {
                if (animatedVoice.Animations?.Count > 0) return true;
                if (animatedVoice.Faces != null && animatedVoice.Faces.Exists(face => face.Name != "Neutral")) return true;
            }
            return false;
        }

        static void Log(SrdSpeechEvent e)
        {
            switch (e.kind)
            {
                case "partial":
                case "turn":
                    // 認識した文字は話した内容そのものなので、ログには長さだけを出す。
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text.Length} chars");
                    break;
                case "level":
                    // 0.25 秒ごとに届くので、CompanionScreen が 5 秒ごとにまとめて出す。
                    break;
                case "listening":
                    Debug.Log($"[SpeechAnalyzer] listening: {e.listening} {e.text}");
                    break;
                case "engine":
                    Debug.Log($"[SpeechAnalyzer] engine: {(e.engineRunning ? "running" : "stopped")} {e.text}");
                    break;
                case "error":
                    Debug.LogError($"[SpeechAnalyzer] {e.text}");
                    break;
                default:
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text}");
                    break;
            }
        }

        void Deliver(string text)
        {
            if (OnRecognized == null)
            {
                Debug.LogError("[SpeechAnalyzerListener] AIAvatar がこの ISpeechListener を登録していないので、文を捨てた");
                return;
            }
            // 聞き取りを止めている間に、キューに残っていた turn は渡さない（ミュート、試し聞き、返答の再生中）。
            if (!ShouldListen)
            {
                Debug.Log($"[SpeechAnalyzerListener] 聞き取りを止めている間にキューに入った発話（{text.Length} 文字）を破棄した（ミュート {muted}、試し聞き {previewing}、返答の再生 {replyStarted}）");
                return;
            }
            var request = text;
            if (pendingText != null && openDialogs > 0)
            {
                // 後続の発話（返答の音声が鳴る前）。区切り文字を挟まずに連結する（SpeechTranscriber が出力した文字列を加工しない）。
                request = pendingText + text;
                replacingText = pendingText;
                mergeCount++;
                Debug.Log($"[SpeechAnalyzerListener] 返答の音声が鳴る前の発話を、前の発話と連結して送り直す（連結 {mergeCount} 回目、前 {pendingText.Length} 文字 + 後 {text.Length} 文字、前の対話のストリーム: {(streamEnded ? "完了済み" : "未完了")}）");
                if (voicelessShown > 0)
                {
                    Debug.Log($"[SpeechAnalyzerListener] 取り消す返答で、声の無い項目を {voicelessShown} 件表示していた");
                }
                if (gestureShown > 0)
                {
                    Debug.Log($"[SpeechAnalyzerListener] 取り消す返答で、身振りか表情が付いた声のある項目を {gestureShown} 件表示していた");
                }
            }
            voicelessShown = 0;
            gestureShown = 0;
            streamEnded = false;
            var before = stopCalls;
            pendingText = request;
            OnRecognized(request).Forget();
            // AIAvatar が対話を始めれば、OnRecognized から同期で StopListening が呼ばれる。呼ばれなければ、対話を始めなかった
            // （Idle と Sleep で句読点だけの文など）ので、連結用の文を消す。
            if (stopCalls == before)
            {
                replacingText = null;
                ClearPending("AIAvatar が対話を始めなかった");
            }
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
#endif
    }
}
