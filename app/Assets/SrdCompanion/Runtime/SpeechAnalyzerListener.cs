using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ChatdollKit;
using ChatdollKit.Dialog;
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
    public sealed class SpeechAnalyzerListener : MonoBehaviour, ISpeechListener
    {
        // 最後に文字が変わってから、話し終えたとみなすまでの秒数。
        [SerializeField] float silenceSeconds = 0.8f;

        public event Action<SrdSpeechEvent> NativeEventReceived;

        delegate void NativeEvent(IntPtr json);
        static readonly ConcurrentQueue<SrdSpeechEvent> events = new();

        public bool IsEnabled { get; set; } = true;
        public Func<string, UniTask> OnRecognized { get; set; }
        public Action OnBargeIn { get; set; }
        public Func<string, float, bool> BargeInCondition { get; set; }
        public bool IsRecording { get; private set; } = true;
        public bool IsVoiceDetected => false;
        // 割り込みとみなす partial の文字数。ChatdollKit のストリームのリスナー（AIAvatarKitStreamSpeechListener）と同じ名前と既定。
        public int BargeInMinTextLength = 2;

        // 返答の間に partial で OnBargeIn を呼んだか（1 回の発話で 1 回だけ呼ぶ）。turn か final で戻す。
        bool bargeInTriggered;
        AIAvatar aiAvatar;

        // 話し終えたかは Swift 側が文字の変化で決めるので、ChatdollKit の録音の区切りの設定は使わない。
        public void ChangeSessionConfig(float silenceDurationThreshold = float.MinValue, float minRecordingDuration = float.MinValue, float maxRecordingDuration = float.MinValue)
        {
        }

        public void StartListening(bool stopBeforeStart = false)
        {
            // ミュートの間（IsEnabled が false）は、ChatdollKit が返答のあとに呼んでも、聞き取りに戻さない。
            if (!IsEnabled) return;
            SetListening(true);
        }

        public void StopListening()
        {
            SetListening(false);
        }

        void SetListening(bool listening)
        {
            IsRecording = listening;
            // ミュート（CompanionScreen が IsEnabled を false にしてから StopListening を呼ぶ）と、返答の間の停止を、
            // Sentry のログで見分けられるよう、理由を分けて出す。
            Debug.Log($"[SpeechAnalyzerListener] {(listening ? "聞き取りに戻した" : IsEnabled ? "返答の間、聞き取りを止めた" : "ミュートで、聞き取りを止めた")}");
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_SetListening(listening ? 1 : 0);
#endif
        }

        void Start()
        {
            aiAvatar = GetComponent<AIAvatar>();
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_Start(OnNativeEvent, "ja-JP", silenceSeconds);
#else
            events.Enqueue(new SrdSpeechEvent { kind = "model", text = "エディタでは動かない（Swift のプラグインは iOS の実機だけ）" });
#endif
        }

        void Update()
        {
            while (events.TryDequeue(out var e))
            {
                Log(e);
                NativeEventReceived?.Invoke(e);
                switch (e.kind)
                {
                    case "partial":
                        BargeIn(e.text);
                        break;
                    case "final":
                        bargeInTriggered = false;
                        break;
                    case "turn":
                        bargeInTriggered = false;
                        Deliver(e.text);
                        break;
                    case "voiceProcessing":
                        ApplyVoiceProcessing(e.text);
                        break;
                }
            }
        }

        // ChatdollKit のストリームのリスナー（AIAvatarKitStreamSpeechListener の partial）と同じ判定で、OnBargeIn を 1 回呼ぶ。
        // 止めるかは AIAvatar が決める（会話のモードで返答中のときだけ止める）。
        void BargeIn(string text)
        {
            if (bargeInTriggered || string.IsNullOrEmpty(text)) return;
            var shouldBargeIn = BargeInCondition != null ? BargeInCondition(text, 0f) : text.Length >= BargeInMinTextLength;
            if (!shouldBargeIn) return;
            bargeInTriggered = true;
            // 認識した文字は話した内容そのものなので、ログには長さだけを出す。AIAvatar が止めるのは返答中のときだけなので、
            // そのときの状態も出す（返答していないときの発話と見分ける）。
            Debug.Log($"[SpeechAnalyzerListener] 割り込み: partial {text.Length} chars で OnBargeIn を呼んだ（会話の状態 {aiAvatar?.DialogProcessor?.Status}）");
            OnBargeIn?.Invoke();
        }

        // 返答の間も聞き取る（MicrophoneMuteBy を None にする）のは、Swift が voice processing（エコーキャンセル）を効かせている
        // ときだけにする。効いていない経路（ELF-MN1 など）で聞き取ると、アバターが自分の声と会話を始める。ChatdollKit は
        // MicrophoneMuteBy を返答の始めと終わりにその時点の値で読むだけなので、返答の途中で変えると、始めに止めた聞き取りが
        // 終わりで戻らないか、残りの返答を聞き取ってしまう。切り替えたときに、いまの聞き取りを新しい値の返答中の状態に合わせる。
        void ApplyVoiceProcessing(string text)
        {
            if (aiAvatar == null) return;
            // 本文は SrdSpeech.swift の "enabled=<true|false> bypassed=<true|false>…"。読めなければ、安全な側（StopListener）にする。
            var match = System.Text.RegularExpressions.Regex.Match(text ?? "", @"^enabled=(true|false) bypassed=(true|false)");
            if (!match.Success) Debug.LogWarning($"[SpeechAnalyzerListener] voiceProcessing の本文を読めなかったので、返答の間は聞き取りを止める（{text}）");
            var effective = match.Success && match.Groups[1].Value == "true" && match.Groups[2].Value == "false";
            var next = effective ? AIAvatar.MicrophoneMuteStrategy.None : AIAvatar.MicrophoneMuteStrategy.StopListener;
            if (aiAvatar.MicrophoneMuteBy == next) return;
            aiAvatar.MicrophoneMuteBy = next;
            var responding = aiAvatar.DialogProcessor != null && aiAvatar.DialogProcessor.Status != DialogProcessor.DialogStatus.Idling;
            if (next == AIAvatar.MicrophoneMuteStrategy.None) StartListening();
            else if (responding) StopListening();
            Debug.Log($"[SpeechAnalyzerListener] MicrophoneMuteBy を {next} にした（voice processing {(effective ? "有効" : "無効")}、返答中 {responding}、聞き取り {IsRecording}、ミュート {!IsEnabled}）");
        }

        static void Log(SrdSpeechEvent e)
        {
            switch (e.kind)
            {
                case "partial":
                case "final":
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
        static extern void SrdSpeech_Start(NativeEvent callback, string locale, double silenceSeconds);

        [DllImport("__Internal")]
        static extern void SrdSpeech_SetListening(int listening);
#endif
    }
}
