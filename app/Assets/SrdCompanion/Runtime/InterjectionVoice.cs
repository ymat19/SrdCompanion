using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // 相槌（ListeningReactions）と、返答を待つ間の一言（WaitingVoice）を、選んでいる声であらかじめ合成した音声で鳴らす（Item 94）。
    // 句は Interjections.json、音声は素材リポジトリの interjections/（SceneBuilder が入れる）。
    // ChatdollKit の SpeechController で鳴らさないのは、SpeechController.Say が、次の文の合成を待つ前に同じ AudioSource を止めるので、
    // 返答の最初の文が届いた時点で一言が途切れ、合成を待つ間が無音に戻るためである。リップシンクは、返答と同じ uLipSync を、この
    // AudioSource の GameObject にも付けて動かす。
    public sealed class InterjectionVoice : MonoBehaviour
    {
        [Serializable]
        sealed class PhraseList
        {
            public Phrase[] phrases;
        }

        [Serializable]
        public sealed class Phrase
        {
            public string id;
            public string kind;
            public string text;
        }

        public const string Listen = "listen";
        public const string Acknowledge = "acknowledge";
        public const string AcknowledgeLong = "acknowledgeLong";
        public const string Think = "think";
        public const string Wait = "wait";

        // 返答の音声が鳴り始めたときと、利用者が話し始めたときに、音量を 0 まで下げる秒。
        const float FadeSeconds = 0.08f;
        // 返答の最初の文が届いてから、音声が鳴り始めるまでに、一言の音量を 0 まで下げる秒。合成にかかる時間（約 0.77 秒）より短くする。
        const float TrailSeconds = 0.6f;
        // 相槌は、利用者の声に重なるので、返答より小さく鳴らす。
        const float ListenVolume = 0.6f;

        [SerializeField] TextAsset phrases;
        // 名前が「<声の ID の末尾 3 桁>_<句の id>」の音声。
        [SerializeField] AudioClip[] clips;
        [SerializeField] AudioSource source;
        [SerializeField] SpeechController speechController;
        [SerializeField] ReportingSpeechSynthesizer synthesizer;
        [SerializeField] uLipSync.uLipSync lipSync;
        [SerializeField] SrdLipSyncBlendShape mouth;

        Phrase[] all;
        readonly Dictionary<string, AudioClip> byName = new();
        // 種類ごとの、直前に鳴らした句の id。同じ句を続けて鳴らさない。種類を分けないと、2 つ目の一言の間に受け止める一言が入るので、
        // 毎回同じ句になりうる。
        readonly Dictionary<string, string> previousIds = new();
        float volume;
        float? fadeStartedAt;
        float fadeSeconds;

        // 鳴らし始めた句と、その長さ（秒）。
        public event Action<Phrase, float> Sounded;

        public bool Playing => source.isPlaying;
        // 返答を待つ間の一言が鳴っているか（相槌では false）。
        public bool Waiting { get; private set; }
        // 鳴り終わった時刻（Time.realtimeSinceStartup）。
        public float LastEndedAt { get; private set; } = float.MinValue;
        public Phrase Current { get; private set; }
        public float CurrentLength => source.clip != null ? source.clip.length : 0f;

        void Awake()
        {
            all = JsonUtility.FromJson<PhraseList>(phrases.text).phrases;
            foreach (var clip in clips) byName[clip.name] = clip;
        }

        public static IEnumerable<string> ClipNames(string phrasesJson, IEnumerable<string> voiceIds)
        {
            var ids = JsonUtility.FromJson<PhraseList>(phrasesJson).phrases.Select(p => p.id).Distinct().ToArray();
            return voiceIds.SelectMany(voice => ids.Select(id => ClipName(voice, id)));
        }

        static string ClipName(string voiceId, string phraseId) => $"{voiceId.Substring(voiceId.LastIndexOf('_') + 1)}_{phraseId}";

        // kinds のどれかの句を 1 つ選んで鳴らす。鳴らしている間と、返答の音声が鳴っている間は、何もしない。
        public bool Play(params string[] kinds) => Play(null, kinds);

        // ids があれば、その中から選ぶ。
        public bool Play(string[] ids, string[] kinds)
        {
            if (source.isPlaying || speechController.AudioSource.isPlaying || string.IsNullOrEmpty(synthesizer.VoiceId)) return false;
            var candidates = all.Where(p => kinds.Contains(p.kind) && (ids == null || ids.Contains(p.id)) && p.id != previousIds.GetValueOrDefault(p.kind) && byName.ContainsKey(ClipName(synthesizer.VoiceId, p.id))).ToArray();
            if (candidates.Length == 0) return false;
            Current = candidates[UnityEngine.Random.Range(0, candidates.Length)];
            previousIds[Current.kind] = Current.id;
            Waiting = Current.kind != Listen;
            volume = Waiting ? 1f : ListenVolume;
            fadeStartedAt = null;
            source.volume = volume;
            source.clip = byName[ClipName(synthesizer.VoiceId, Current.id)];
            source.Play();
            Sounded?.Invoke(Current, source.clip.length);
            Debug.Log($"[InterjectionVoice] 鳴らした: {Current.kind} {Current.id}（{source.clip.length:F2} 秒）");
            return true;
        }

        // 選んでいる声で、kind の句のうち短い方から数えて count 個の id。
        public string[] Shortest(string kind, int count) => all
            .Where(p => p.kind == kind && byName.ContainsKey(ClipName(synthesizer.VoiceId, p.id)))
            .OrderBy(p => byName[ClipName(synthesizer.VoiceId, p.id)].length)
            .Take(count).Select(p => p.id).ToArray();

        public void Stop() => Fade(FadeSeconds);

        // 返答の音声がまもなく鳴る。残りが短ければ言い終え、長ければ、途中で切れて聞こえないよう、だんだん小さくする。
        public void TrailOff()
        {
            if (Waiting && source.isPlaying && source.clip.length - source.time > TrailSeconds) Fade(TrailSeconds);
        }

        void Fade(float seconds)
        {
            if (!source.isPlaying) return;
            var now = Time.realtimeSinceStartup;
            if (fadeStartedAt is not float started)
            {
                fadeStartedAt = now;
                fadeSeconds = seconds;
            }
            else if (seconds < fadeSeconds)
            {
                // 下げている途中で、返答の音声か利用者の声が始まった。いまの音量から、短い秒で下げる。
                fadeStartedAt = now - (now - started) / fadeSeconds * seconds;
                fadeSeconds = seconds;
            }
        }

        // スピーカーオフ（CompanionScreen.SetOutputGain）。返答の声と同じく、口の解析に使った後の音だけを変える。
        public void SetOutputGain(float gain) => lipSync.outputSoundGain = gain;

        // 口の形は、鳴っている方の uLipSync の値だけで動かす。どちらの uLipSync も、無音の間も毎フレーム音量 0 の値を送るためである。
        bool OwnsMouth => source.isPlaying && !speechController.AudioSource.isPlaying;

        public void OnReplyLipSync(uLipSync.LipSyncInfo info)
        {
            if (!OwnsMouth) mouth.OnLipSyncUpdate(info);
        }

        public void OnInterjectionLipSync(uLipSync.LipSyncInfo info)
        {
            if (OwnsMouth) mouth.OnLipSyncUpdate(info);
        }

        void LateUpdate()
        {
            if (Current == null) return;
            if (source.isPlaying)
            {
                // 返答を遅らせないよう、返答の音声が始まったら、一言の途中でも止める。
                if (speechController.AudioSource.isPlaying) Stop();
                if (fadeStartedAt is not float started) return;
                source.volume = volume * Mathf.Clamp01(1f - (Time.realtimeSinceStartup - started) / fadeSeconds);
                if (source.volume > 0f) return;
                source.Stop();
            }
            LastEndedAt = Time.realtimeSinceStartup;
            Current = null;
            Waiting = false;
        }

        // 認識は「んー」を「うーん」や「ううん」、「えーっと」を「えっと」や「ええっと」のように書くので、長音と促音を除き、
        // 同じ母音の連続を 1 つにし、「うん」と「ん」を同じにする。
        public static string NormalizeForEcho(string text)
        {
            var plain = ReplyEchoMatcher.Normalize(text).Replace("ー", "").Replace("っ", "").Replace("ぇ", "え").Replace("ぁ", "あ").Replace("ぅ", "う");
            return Regex.Replace(Regex.Replace(plain, @"([あえう])\1+", "$1"), "う?ん+", "ん");
        }
    }
}
