// 音声経路の差し替え口。バックエンドが session で返す transport で選ぶ。
//   native（local）: Swift プラグインが AVAudioEngine でマイク→音声認識と TTS 再生を受け持つ
//   livekit（agents）: LiveKit Unity SDK（段階6）
using System;

namespace SrdCompanion
{
    public interface IVoiceTransport : IDisposable
    {
        /// <summary>利用者が話し始めた</summary>
        event Action UserSpeechStarted;
        /// <summary>認識結果（utteranceId, text, final）。local のみ</summary>
        event Action<string, string, bool> UserText;
        /// <summary>相手の声が鳴り始めた（replyId）</summary>
        event Action<int> RemoteSpeechStarted;
        /// <summary>相手の声が止んだ（replyId, 鳴らした ms, 割り込まれたか）</summary>
        event Action<int, float, bool> RemoteSpeechEnded;

        /// <summary>再生中の音量（0〜1）。口パクに使う</summary>
        float OutputLevel { get; }
        /// <summary>マイクの入力の大きさ（0〜1）。画面のマイク表示に使う</summary>
        float InputLevel { get; }
        /// <summary>その返答の再生位置（ms、スピーカーから出た位置）。Cue・表情・口の形の時計。鳴っていなければ負</summary>
        float PlaybackMs(int replyId);

        void Start();
        void Stop();
        /// <summary>TTS 音声を鳴らす（local のみ）。受信スレッドから直接呼ぶ。今の返答より古い・割り込んだ返答の音声は捨てる</summary>
        void EnqueueAudio(int replyId, byte[] pcm16Mono48k);
        /// <summary>これ以上その返答の音声は来ない</summary>
        void EndOfReply(int replyId);
        /// <summary>再生中の返答を止め、replyId までの返答の残りの音声を捨てる（割り込み）</summary>
        void Interrupt(int replyId);
    }
}
