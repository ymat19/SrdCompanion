using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
                if (e.kind == "turn")
                {
                    Deliver(e.text);
                }
            }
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
