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

        static readonly ConcurrentQueue<Action> Inbox = new ConcurrentQueue<Action>();
        static NativeVoiceTransport _active;

#if UNITY_IOS && !UNITY_EDITOR
        const string Lib = "__Internal";
        [DllImport(Lib)] static extern void srdc_voice_start(VoiceCallback callback);
        [DllImport(Lib)] static extern void srdc_voice_stop();
        [DllImport(Lib)] static extern void srdc_voice_enqueue(int replyId, byte[] pcm, int length);
        [DllImport(Lib)] static extern void srdc_voice_end_of_reply(int replyId);
        [DllImport(Lib)] static extern void srdc_voice_interrupt(int replyId);
        [DllImport(Lib)] static extern float srdc_voice_output_level();
        [DllImport(Lib)] static extern float srdc_voice_playback_ms(int replyId);
#else
        static void srdc_voice_start(VoiceCallback callback) { }
        static void srdc_voice_stop() { }
        static void srdc_voice_enqueue(int replyId, byte[] pcm, int length) { }
        static void srdc_voice_end_of_reply(int replyId) { }
        static void srdc_voice_interrupt(int replyId) { }
        static float srdc_voice_output_level() => 0f;
        static float srdc_voice_playback_ms(int replyId) => -1f;
#endif

        public float OutputLevel => srdc_voice_output_level();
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

        /// <summary>メインスレッドの Update から呼ぶ</summary>
        public void Pump()
        {
            while (Inbox.TryDequeue(out var a)) a();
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
