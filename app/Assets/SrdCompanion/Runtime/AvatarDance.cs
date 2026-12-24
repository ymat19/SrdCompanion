using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRM;

namespace SrdCompanion
{
    // 曲に合わせて踊る。曲とモーションと口の動きは unitychan-crs（素材リポジトリの dance/）、曲の一覧は Dance.json。
    // 返答のタグ（[anim:dance] など。AvatarGestures が渡す）か、端末のメニューから始める。
    // AnimatorController の状態にしないのは、曲の再生位置に合わせて毎フレーム時刻を指定するためである。Timeline の PlayableDirector を
    // 使わないのは、Stop が姿勢を 1 フレームで戻し、途中でやめるときに待機へ混ぜられないためである（Timeline 1.8.13 の
    // AnimationOutputWeightProcessor が、出力の重みを毎フレーム上書きする）。
    // アニメーションのあとで体を動かすので、体の位置を読む AvatarActivity（-8）より後のどの LateUpdate よりも先に動かす。
    [DefaultExecutionOrder(-9)]
    public sealed class AvatarDance : MonoBehaviour
    {
        [Serializable]
        sealed class Catalog
        {
            public Song[] songs;
        }

        [Serializable]
        public sealed class Song
        {
            public string id;
            public string tag;
            public string title;
            public string artist;
            // 曲の時刻と、そこで踊るモーションの時刻（秒）。ショートは、途中でモーションの先へ飛ぶ。
            public Section[] sections;
            // 踊り終える、曲の時刻（秒）。曲より後まで続く。
            public float end;
        }

        [Serializable]
        public sealed class Section
        {
            public float song;
            public float motion;
        }

        // 曲より先に踊り始める秒。曲の始まりに合わせた動きは、モーションの 2 秒目から始まる。
        const float LeadIn = 1.5f;
        const float FadeInSeconds = 0.6f;
        const float FadeOutSeconds = 0.8f;
        // ショートで、モーションの先へ飛ぶときに混ぜる秒（unitychan-crs の StageDirector と同じ）。
        const float SectionBlend = 0.5f;
        // モーションの時刻が曲とこの秒より離れたら、曲を合わせ直す。出力の機器が替わったときと、マイクの操作で出力を止めたときに起きる。
        const float ResyncSeconds = 0.2f;
        // 立ち上がるのと返答が終わるのを、この秒より長く待ったら始めない。
        const float StartTimeout = 40f;
        // 踊る間の、上着の裾の揺れ骨の硬さと減衰。元の値（1 と 0.4）は、踊る速さではとなりの骨と別々に振れて、裾が裂けて見える。
        // イメリスのスカートの揺れ骨と同じ値にする。ふだんの柔らかい揺れは変えない。
        const float HemStiffness = 3.5f;
        const float HemDrag = 1f;
        const string StopTag = "dance_stop";

        // 踊りをやめる言葉。認識の途中では、「やめ」のあとに「ないで」が続くかがまだ分からないので、語尾まで見る。
        static readonly Regex stopWords = new(@"(?:や|辞|止|(?<!ま)と)め(?:て|ろ|よう|なさい|ます|た$|$)|[止と]まって|ストップ|もういい|おしまい|終わりに");

        [SerializeField] TextAsset profile;
        [SerializeField] TextAsset catalog;
        // 名前が Dance.json の id の曲。
        [SerializeField] AudioClip[] clips;
        [SerializeField] AnimationClip motion;
        // A、I、U、E、O の、モーションの時刻ごとの重み（0〜1）。
        [SerializeField] AnimationCurve[] mouthCurves;
        // モーションの時刻ごとの、体の移動のうちゆっくりした分（X と Z。Humanoid の体の座標）。
        [SerializeField] AnimationCurve[] travelCurves;
        [SerializeField] AmbientAudio ambience;
        [SerializeField] AvatarActivity activity;
        [SerializeField] AvatarRoutine routine;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] SpeechController speechController;
        [SerializeField] ModelController modelController;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] SrdLipSyncBlendShape mouth;

        Song[] songs;
        Animator animator;
        Transform hips;
        (VRMSpringBone spring, float stiffness, float drag)[] hems;
        Song requested;
        float requestedAt;
        Song playing;
        // 曲の時刻（秒）。始まる前は負。
        float time;
        float weight;
        bool stopping;
        PlayableGraph graph;
        AnimationPlayableOutput output;
        AnimationMixerPlayable mixer;
        readonly AnimationClipPlayable[] sections = new AnimationClipPlayable[2];

        public event Action Changed;

        public IReadOnlyList<Song> Songs => songs;
        // 踊っているか、踊り始めるのを待っている。
        public bool Active => requested != null || playing != null && !stopping;
        // モーションが姿勢を決めている（やめて待機に混ぜている間を含む）。
        public bool Moving => playing != null;
        public Song Current => requested ?? playing;
        public IEnumerable<string> Tags => songs.Select(s => s.tag).Append(StopTag);

        public static IEnumerable<string> ClipNames(string catalogJson) => JsonUtility.FromJson<Catalog>(catalogJson).songs.Select(s => s.id);

        void Awake()
        {
            songs = JsonUtility.FromJson<Catalog>(catalog.text).songs;
            listener.PartialHeard += OnPartial;
            listener.TurnAccepted += OnTurn;
        }

        void OnDestroy()
        {
            listener.PartialHeard -= OnPartial;
            listener.TurnAccepted -= OnTurn;
            if (graph.IsValid()) graph.Destroy();
        }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            animator = avatar.GetComponent<Animator>();
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            var hemBone = AvatarProfile.Parse(profile.text).jacket.hemBone;
            hems = avatar.GetComponentsInChildren<VRMSpringBone>(true)
                .Where(s => !string.IsNullOrEmpty(hemBone) && s.RootBones.Any(b => b != null && b.name.StartsWith(hemBone)))
                .Select(s => (s, s.m_stiffnessForce, s.m_dragForce)).ToArray();
        }

        // 返答のタグ。ダンスのタグでなければ false。
        public bool Handle(string tag)
        {
            if (tag == StopTag)
            {
                Stop("返答のタグ");
                return true;
            }
            var song = songs.FirstOrDefault(s => s.tag == tag);
            if (song == null) return false;
            Request(song);
            return true;
        }

        // 返答を話し終えて、立ってから踊り始める。
        public void Request(Song song)
        {
            requested = song;
            requestedAt = Time.realtimeSinceStartup;
            if (playing != null) stopping = true;
            Debug.Log($"[AvatarDance] 踊る曲: {song.id}（{activity.Current?.id} {activity.CurrentPhase} から）");
            Changed?.Invoke();
        }

        public void Stop(string reason)
        {
            if (!Active) return;
            Debug.Log($"[AvatarDance] やめる: {reason}（{(playing != null ? $"{playing.id} の {time:F1} 秒" : "始まる前")}）");
            requested = null;
            if (playing != null) stopping = true;
            Changed?.Invoke();
        }

        void OnPartial(string text)
        {
            if (Active && stopWords.Match(text) is { Success: true } match && !match.Value.EndsWith("め")) Stop("認識の途中の言葉");
        }

        void OnTurn(string text)
        {
            if (Active && stopWords.IsMatch(text)) Stop("利用者の言葉");
        }

        bool Speaking => dialogProcessor.Status != DialogProcessor.DialogStatus.Idling || speechController.AudioSource.isPlaying;

        void Update()
        {
            if (animator == null) return;
            if (requested != null && playing == null)
            {
                if (Speaking) requestedAt = Time.realtimeSinceStartup;
                else if (activity.Is("stand") && !animator.IsInTransition(0)) Begin();
                else if (Time.realtimeSinceStartup - requestedAt > StartTimeout) Stop("立ち上がらない");
            }
            if (playing != null) Advance();
        }

        void Begin()
        {
            (playing, requested) = (requested, null);
            (time, weight, stopping) = (-LeadIn, 0f, false);
            ambience.PrepareSong(clips.First(c => c.name == playing.id));
            graph = PlayableGraph.Create(nameof(AvatarDance));
            output = AnimationPlayableOutput.Create(graph, nameof(AvatarDance), animator);
            mixer = AnimationMixerPlayable.Create(graph, sections.Length);
            for (var i = 0; i < sections.Length; i++)
            {
                sections[i] = AnimationClipPlayable.Create(graph, motion);
                sections[i].SetApplyFootIK(true);
                sections[i].SetSpeed(0);
                graph.Connect(sections[i], 0, mixer, i);
            }
            output.SetSourcePlayable(mixer);
            output.SetWeight(0f);
            graph.Play();
            foreach (var (spring, _, _) in hems) (spring.m_stiffnessForce, spring.m_dragForce) = (HemStiffness, HemDrag);
            modelController.FaceController.SetFace(new List<FaceExpression> { new("Fun", float.MaxValue, string.Empty) });
            Debug.Log($"[AvatarDance] 踊り始めた: {playing.id}");
            Changed?.Invoke();
        }

        void Advance()
        {
            time += Time.deltaTime;
            Follow();
            if (!stopping && time >= playing.end)
            {
                stopping = true;
                Debug.Log($"[AvatarDance] 踊り終えた: {playing.id}");
                Changed?.Invoke();
            }
            weight = Mathf.MoveTowards(weight, stopping ? 0f : 1f, Time.deltaTime / (stopping ? FadeOutSeconds : FadeInSeconds));
            if (stopping && weight <= 0f)
            {
                End();
                return;
            }
            if (stopping) ambience.StopSong();
            var index = Array.FindLastIndex(playing.sections, s => time >= s.song);
            var section = playing.sections[Mathf.Max(0, index)];
            var blend = index > 0 ? Mathf.Clamp01((time - section.song) / SectionBlend) : 1f;
            Place(0, section, blend);
            Place(1, playing.sections[Mathf.Max(0, index - 1)], 1f - blend);
            output.SetWeight(Mathf.SmoothStep(0f, 1f, weight));
            var at = MotionTime(section);
            // 返答の声が鳴っている間は、返答の口の形だけにする。
            mouth.SetSong(speechController.AudioSource.isPlaying ? null : mouthCurves.Select(c => c.Evaluate(at) * weight).ToArray());
        }

        // モーションは舞台の上を 1 m 以上移動するので、そのままでは画面から出る。ルートモーションとして全部捨てると、足が床を滑って見えるので、
        // ゆっくりした移動だけを引き、足踏みに合う揺れは残す。
        void LateUpdate()
        {
            if (playing == null) return;
            var travel = Vector3.zero;
            for (var i = 0; i < sections.Length; i++)
            {
                var at = (float)sections[i].GetTime();
                travel += new Vector3(travelCurves[0].Evaluate(at), 0f, travelCurves[1].Evaluate(at)) * mixer.GetInputWeight(i);
            }
            hips.position -= animator.transform.TransformVector(travel * (animator.humanScale * output.GetWeight()));
        }

        float MotionTime(Section section) => Mathf.Clamp(section.motion + time - section.song, 0f, motion.length);

        void Place(int input, Section section, float share)
        {
            sections[input].SetTime(MotionTime(section));
            mixer.SetInputWeight(input, share);
        }

        // 曲の再生位置は音声のブロックの単位でしか進まず、出力が止まると進まない。時刻はフレームの時間で進め、曲との差を少しずつ詰める。
        void Follow()
        {
            if (stopping || time < 0f || time >= ambience.SongLength) return;
            var heard = ambience.PlaySong(time);
            if (heard is not float position) return;
            var gap = position - time;
            if (Mathf.Abs(gap) > ResyncSeconds)
            {
                ambience.SeekSong(time);
                Debug.Log($"[AvatarDance] 曲を合わせ直した（差 {gap:F2} 秒、{time:F1} 秒）");
            }
            else time += gap * Mathf.Min(1f, Time.deltaTime * 4f);
        }

        void End()
        {
            graph.Destroy();
            foreach (var (spring, stiffness, drag) in hems) (spring.m_stiffnessForce, spring.m_dragForce) = (stiffness, drag);
            ambience.StopSong();
            mouth.SetSong(null);
            playing = null;
            stopping = false;
            modelController.FaceController.SetFace(new List<FaceExpression> { new("Neutral", 0f, string.Empty) });
            Changed?.Invoke();
        }
    }
}
