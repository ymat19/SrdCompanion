// local モードの音声経路。Assets/Plugins/iOS/SrdcVoice.swift を呼ぶ。iOS 以外では何もしない。
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AOT;

namespace SrdCompanion
{
    public sealed class NativeVoiceTransport : IVoiceTransport
    {
        public event Action UserSpeechStarted;
        public event Action<string, string, bool> UserText;
        public event Action<int> RemoteSpeechStarted;
        public event Action<int, float, bool> RemoteSpeechEnded;
        public event Action<string> Error;

        delegate void VoiceCallback(int kind, int replyId, float ms, IntPtr id, IntPtr text, int final);
        delegate void AppCallback(int kind);

        /// <summary>マイクと音声認識の許可の要求が済んだ（許可されたかは問わない）。メインスレッド（Pump）で呼ぶ</summary>
        public static event Action PermissionsRequested;
        /// <summary>バックグラウンドに入った。OS の通知の中で（メインスレッドで）すぐ呼ぶ</summary>
        public static event Action EnteredBackground;
        /// <summary>前面に戻る。メインスレッド（Pump）で呼ぶ</summary>
        public static event Action WillEnterForeground;

        static readonly ConcurrentQueue<Action> Inbox = new ConcurrentQueue<Action>();
        static NativeVoiceTransport _active;

#if UNITY_IOS && !UNITY_EDITOR
        const string Lib = "__Internal";
        [DllImport(Lib)] static extern void srdc_app_prepare(AppCallback callback);
        [DllImport(Lib)] static extern void srdc_voice_start(VoiceCallback callback);
        [DllImport(Lib)] static extern void srdc_voice_stop();
        [DllImport(Lib)] static extern void srdc_voice_enqueue(int replyId, byte[] pcm, int length);
        [DllImport(Lib)] static extern void srdc_voice_end_of_reply(int replyId);
        [DllImport(Lib)] static extern void srdc_voice_interrupt(int replyId);
        [DllImport(Lib)] static extern float srdc_voice_output_level();
        [DllImport(Lib)] static extern float srdc_voice_input_level();
        [DllImport(Lib)] static extern float srdc_voice_playback_ms(int replyId);
#else
        static void srdc_app_prepare(AppCallback callback) => callback(0);
        static void srdc_voice_start(VoiceCallback callback) { }
        static void srdc_voice_stop() { }
        static void srdc_voice_enqueue(int replyId, byte[] pcm, int length) { }
        static void srdc_voice_end_of_reply(int replyId) { }
        static void srdc_voice_interrupt(int replyId) { }
        static float srdc_voice_output_level() => 0f;
        static float srdc_voice_input_level() => 0f;
        static float srdc_voice_playback_ms(int replyId) => -1f;
#endif

        public float OutputLevel => srdc_voice_output_level();
        public float InputLevel => srdc_voice_input_level();
        public float PlaybackMs(int replyId) => srdc_voice_playback_ms(replyId);

        public void Start()
        {
            _active = this;
            srdc_voice_start(OnNativeEvent);
        }

        public void Stop() => srdc_voice_stop();
        public void EnqueueAudio(int replyId, byte[] pcm) => srdc_voice_enqueue(replyId, pcm, pcm.Length);
        public void EndOfReply(int replyId) => srdc_voice_end_of_reply(replyId);
        public void Interrupt(int replyId) => srdc_voice_interrupt(replyId);

        /// <summary>起動時に接続より前に1回だけ呼ぶ。許可を求め、済んだら PermissionsRequested。あわせてアプリの状態を受け始める</summary>
        public static void PrepareApp() => srdc_app_prepare(OnAppEvent);

        /// <summary>メインスレッドの Update から呼ぶ</summary>
        public static void Pump()
        {
            while (Inbox.TryDequeue(out var a)) a();
        }

        [MonoPInvokeCallback(typeof(AppCallback))]
        static void OnAppEvent(int kind)
        {
            switch (kind)
            {
                case 0: Inbox.Enqueue(() => PermissionsRequested?.Invoke()); break;
                // Unity はバックグラウンドでは止まっているので、Pump を待たずに通知の中で処理する
                case 1: EnteredBackground?.Invoke(); break;
                case 2: Inbox.Enqueue(() => WillEnterForeground?.Invoke()); break;
            }
        }

        [MonoPInvokeCallback(typeof(VoiceCallback))]
        static void OnNativeEvent(int kind, int replyId, float ms, IntPtr id, IntPtr text, int final)
        {
            var idStr = id == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(id);
            var textStr = text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text);
            Inbox.Enqueue(() =>
            {
                var t = _active;
                if (t == null) return;
                switch (kind)
                {
                    case 1: t.UserSpeechStarted?.Invoke(); break;
                    case 2: t.UserText?.Invoke(idStr, textStr, final != 0); break;
                    case 3: t.RemoteSpeechStarted?.Invoke(replyId); break;
                    case 4: t.RemoteSpeechEnded?.Invoke(replyId, ms, final != 0); break;
                    case 9: t.Error?.Invoke(textStr); break;
                }
            });
        }

        public void Dispose()
        {
            Stop();
            if (_active == this) _active = null;
        }
    }
}
