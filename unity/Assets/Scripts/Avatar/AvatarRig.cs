// 読み込んだ VRM に表情と口パクを付け、VoiceSession の出来事（Cue・声の開始と終了・TTS 音声・音量）につなぐ。
// CueScheduler は身振り（Motion）とも共有するので、CompanionApp と同じオブジェクトに1つだけ置く。
using UniVRM10;
using UnityEngine;

namespace SrdCompanion
{
    public class AvatarRig : MonoBehaviour
    {
        public VoiceSession voice;
        public CueScheduler Scheduler { get; private set; }
        public AvatarExpression Expression { get; private set; }
        public LipSync LipSync { get; private set; }
        public AvatarOutfit Outfit { get; private set; }

        void Awake()
        {
            if (voice == null) voice = GetComponent<VoiceSession>();
            Scheduler = GetComponent<CueScheduler>();
            if (Scheduler == null) Scheduler = gameObject.AddComponent<CueScheduler>();
            if (voice == null) return;
            Scheduler.Clock = () => voice.PlaybackMs;
            voice.ReplyStarted += Scheduler.BeginReply;
            voice.CuesReceived += OnCues;
            voice.SpeechStarted += Scheduler.NotifySpeechStarted;
            voice.SpeechEnded += OnSpeechEnded;
            voice.AudioReceived += OnAudio;
            voice.StateChanged += OnStateChanged;
            Scheduler.CueStarted += OnCue;
        }

        void OnDestroy()
        {
            if (voice == null || Scheduler == null) return;
            voice.ReplyStarted -= Scheduler.BeginReply;
            voice.CuesReceived -= OnCues;
            voice.SpeechStarted -= Scheduler.NotifySpeechStarted;
            voice.SpeechEnded -= OnSpeechEnded;
            voice.AudioReceived -= OnAudio;
            voice.StateChanged -= OnStateChanged;
            Scheduler.CueStarted -= OnCue;
        }

        /// <summary>VRM を読み込んだら呼ぶ。前のアバターの表情・口パクは外す</summary>
        public void Attach(Vrm10Instance avatar)
        {
            if (Expression != null) Destroy(Expression);
            if (LipSync != null) Destroy(LipSync);
            Expression = avatar.gameObject.AddComponent<AvatarExpression>();
            Expression.Bind(avatar, Scheduler);
            if (voice != null) Expression.SetState(voice.State);
            LipSync = avatar.gameObject.AddComponent<LipSync>();
            LipSync.Bind(avatar, Scheduler, voice != null ? () => voice.LipSyncLevel : (System.Func<float>)null);
            // 服（ビルド時にアバター設定から付く）。着られる服を hello で送り、会話の Cue で着替える
            Outfit = avatar.GetComponent<AvatarOutfit>();
            if (voice != null) voice.Outfits = Outfit != null ? Outfit.Infos() : null;
        }

        void OnCue(Cue c)
        {
            if (c.kind == "outfit" && Outfit != null) Outfit.Apply(c.name);
        }

        void OnCues(int replyId, Cue[] cues, bool final) => Scheduler.AddCues(replyId, cues);
        void OnSpeechEnded(int replyId, float ms, bool interrupted) => Scheduler.NotifySpeechEnded(replyId, interrupted);
        // 割り込み（利用者が話し始めた）と切断では、声の終わりを待たずに表情と口を戻す
        void OnStateChanged(CompanionState s)
        {
            if (Expression != null) Expression.SetState(s);
            if (s == CompanionState.Listening || (s == CompanionState.Idle && !voice.IsConnected)) Scheduler.Cancel();
        }

        void OnAudio(int replyId, byte[] pcm) => LipSync?.AddAudio(replyId, pcm);
    }
}
