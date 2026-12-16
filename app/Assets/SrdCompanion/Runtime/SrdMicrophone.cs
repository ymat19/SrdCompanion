using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ChatdollKit.SpeechListener;
using UnityEngine;

namespace SrdCompanion
{
    // SrdMicrophone.swift の NativeEvent と同じ形。種類と各欄の意味は Swift の側にある。
    [Serializable]
    public sealed class SrdMicrophoneEvent
    {
        public string kind;
        public string text;
        public bool listening;
        public bool engineRunning;
        public float levelDb;
    }

    // マイクの音声を、ChatdollKit の MicrophoneManager に IMicrophoneProvider として渡す。音声は Swift の AVAudioEngine が
    // 録り（Plugins/iOS/SrdMicrophone.swift。ELF-MN1 の経路と voice processing の扱いを含む）、16000Hz、1ch に変換して
    // ためている。既定の Unity の Microphone API（UnityMicrophoneProvider）を使わないのは、iOS で ELF-MN1 のマイク
    // （in=USBAudio）から録るかを、Unity の文書で確認できないため。Swift の経路は、実機で ELF-MN1 のマイクから録れている。
    // MicrophoneManager と同じ GameObject に置く。
    public sealed class SrdMicrophone : MonoBehaviour, IMicrophoneProvider
    {
        const string DeviceName = "SrdMicrophone";
        // Swift が変換するサンプルレート（SrdMicrophone.swift の sampleRate）。SceneBuilder が MicrophoneManager に同じ値を設定する。
        public const int SampleRate = 16000;

        public event Action<SrdMicrophoneEvent> NativeEventReceived;

        delegate void NativeEvent(IntPtr json);
        static readonly ConcurrentQueue<SrdMicrophoneEvent> events = new();

        // MicrophoneManager が Start で作らせる、ループの AudioClip と、そこに書き終えた位置。
        AudioClip clip;
        int writePosition;
        float[] readBuffer = Array.Empty<float>();

        // ミュート、試し聞き、返答の間は、Swift が音声をためない。エディタでは Swift のプラグインが動かないので、
        // この 3 つの間も、Unity の Microphone API で録った音声を MicrophoneManager が渡す。
        bool muted;
        bool previewing;
        bool responding;

        public bool Listening => !muted && !previewing && !responding;

        void Awake()
        {
#if UNITY_IOS && !UNITY_EDITOR
            // MicrophoneManager は Start で MicrophoneProvider を使い始める（null なら Unity の Microphone API）。
            GetComponent<MicrophoneManager>().MicrophoneProvider = this;
#endif
        }

        void Start()
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdMicrophone_Start(OnNativeEvent);
#else
            Debug.Log("[SrdMicrophone] エディタでは Swift のプラグインが動かないので、MicrophoneManager は Unity の Microphone API を使う");
#endif
        }

        void Update()
        {
            while (events.TryDequeue(out var e))
            {
                Log(e);
                NativeEventReceived?.Invoke(e);
            }
        }

        // CompanionScreen のミュートのボタンから呼ぶ。
        public void SetMuted(bool value)
        {
            muted = value;
            ApplyListening(value ? "ミュート" : "ミュートの解除");
        }

        // CompanionScreen の試し聞きの前後で呼ぶ。
        public void SetPreviewing(bool value)
        {
            previewing = value;
            ApplyListening(value ? "試し聞きの開始" : "試し聞きの終わり");
        }

        // ListenerSession が、DialogProcessor の状態から毎フレーム呼ぶ。
        public void SetResponding(bool value)
        {
            if (responding == value) return;
            responding = value;
            ApplyListening(value ? "返答の開始" : "返答の終わり");
        }

        void ApplyListening(string reason)
        {
            Debug.Log($"[SrdMicrophone] {(Listening ? "音声を渡す" : "音声を渡さない")}: {reason}（ミュート {muted}、試し聞き {previewing}、返答 {responding}）");
#if UNITY_IOS && !UNITY_EDITOR
            SrdMicrophone_SetListening(Listening ? 1 : 0);
#endif
        }

        public string[] devices => new[] { DeviceName };

        public bool IsRecording(string deviceName) => clip != null;

        public AudioClip Start(string deviceName, bool loop, int lengthSec, int frequency)
        {
            if (frequency != SampleRate)
            {
                Debug.LogError($"[SrdMicrophone] MicrophoneManager のサンプルレート {frequency} Hz が、Swift が変換する {SampleRate} Hz と違う");
            }
            clip = AudioClip.Create(DeviceName, lengthSec * frequency, 1, frequency, false);
            writePosition = 0;
            return clip;
        }

        public void End(string deviceName)
        {
            clip = null;
        }

        // MicrophoneManager が Update ごとに呼ぶ。Swift がためた音声をここで AudioClip に書き、書き終えた位置を返す。
        public int GetPosition(string deviceName)
        {
#if UNITY_IOS && !UNITY_EDITOR
            if (clip == null) return 0;
            // 1 回に書くのは AudioClip の長さより短くする。1 周すると、MicrophoneManager が前に読んだ位置と区別できない。
            var capacity = clip.samples - 1;
            if (readBuffer.Length != capacity) readBuffer = new float[capacity];
            var count = SrdMicrophone_Read(readBuffer, capacity);
            var written = 0;
            while (written < count)
            {
                var length = Math.Min(count - written, clip.samples - writePosition);
                var part = new float[length];
                Array.Copy(readBuffer, written, part, 0, length);
                clip.SetData(part, writePosition);
                writePosition = (writePosition + length) % clip.samples;
                written += length;
            }
#endif
            return writePosition;
        }

        static void Log(SrdMicrophoneEvent e)
        {
            switch (e.kind)
            {
                case "level":
                    // 0.25 秒ごとに届くので、CompanionScreen が 5 秒ごとにまとめて出す。
                    break;
                case "listening":
                    Debug.Log($"[SrdMicrophone] listening: {e.listening} {e.text}");
                    break;
                case "engine":
                    Debug.Log($"[SrdMicrophone] engine: {(e.engineRunning ? "running" : "stopped")} {e.text}");
                    break;
                case "error":
                    Debug.LogError($"[SrdMicrophone] {e.text}");
                    break;
                default:
                    Debug.Log($"[SrdMicrophone] {e.kind}: {e.text}");
                    break;
            }
        }

        // Swift はメインスレッドから呼ぶが、受け取ったら積むだけにし、Update で処理する。
        [AOT.MonoPInvokeCallback(typeof(NativeEvent))]
        static void OnNativeEvent(IntPtr json)
        {
            events.Enqueue(JsonUtility.FromJson<SrdMicrophoneEvent>(Marshal.PtrToStringUTF8(json)));
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdMicrophone_Start(NativeEvent callback);

        [DllImport("__Internal")]
        static extern void SrdMicrophone_SetListening(int listening);

        [DllImport("__Internal")]
        static extern int SrdMicrophone_Read([Out] float[] destination, int capacity);
#endif
    }
}
