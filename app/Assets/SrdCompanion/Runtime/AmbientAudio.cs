using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 音楽と環境音（曲と音の一覧は Ambience.json、音声は素材リポジトリの ambience/）。
    // 音ごとの入切と音量、1 曲ずつの再生は、Chill with You の「環境」と Spirit City のプレーヤーに倣う。
    // 利用者が話している間、返答を待つ間、声が鳴っている間は、小さくする（ダッキング）。Unity の AudioMixer の Duck Volume を使わないのは、
    // 鳴っている音にしか反応せず、利用者の声と、返答を待つ間には小さくできないため。
    public sealed class AmbientAudio : MonoBehaviour
    {
        [Serializable]
        sealed class Catalog
        {
            public Track[] music;
            public Sound[] sounds;
        }

        [Serializable]
        public sealed class Track
        {
            public string id;
            public string title;
            public string artist;
        }

        [Serializable]
        public sealed class Sound
        {
            public string id;
            public string label;
            public string icon;
            // 窓の外に降らせる雨の量（0〜1）。
            public float rain;
            // このアクティビティで打鍵している間だけ鳴らす。空なら、いつも鳴らす。
            public string activity;
        }

        [Serializable]
        sealed class SoundSetting
        {
            public string id;
            public bool on;
            public float volume;
        }

        [Serializable]
        sealed class Setting
        {
            public bool playing;
            public string track;
            public float volume = DefaultVolume;
            public List<SoundSetting> sounds = new();
        }

        sealed class Player
        {
            public AudioSource Source;
            public float Gain;
            public float Target;
            // 鳴っている間に読んだ、最後の再生位置（秒）。
            public float Position;
        }

        const string PrefsKey = "SrdCompanion.Ambience";
        const float DefaultVolume = 0.65f;
        // 素材（-23 LUFS）の AudioSource.volume の、音量が最大のときの値と、重ねた音の合計の上限。silero-vad v6.2.1 のシミュレーション（実機のエコーの
        // 遅れとゲイン、27 音、11 発話）で、AEC3 の出力を使う間の、ふだんの声（-38 dBFS）の検出が 0.5 秒を超えて遅れない最大の値。0.56 では、
        // 297 のうち 1 つが 2.2 秒遅れた。DefaultVolume は、AEC3 の出力を使い始める前の、小さい声（-46 dBFS）の検出の遅れが、音楽なしに
        // 近い値（遅れる割合は、音楽なしが 9%、この値が 11%、0.274 では 16%）。
        const float MaxGain = 0.45f;
        // 話している間の倍率（約 -12 dB）と、下げる秒、戻す秒。
        const float DuckedGain = 0.25f;
        const float DuckSeconds = 0.15f;
        const float ReleaseSeconds = 1.5f;
        // 文と文の間で戻し始めないための秒。
        const float HoldSeconds = 1f;
        // 入切と曲の替わり目のフェードの秒。
        const float FadeSeconds = 0.6f;
        // 打鍵の音の入切のフェードの秒。
        const float TypingFadeSeconds = 0.1f;
        // 作業のループには、トラックパッドを使って打鍵を止める約 3 秒がある。指先が、手に対してこの速さ（m/秒）より遅い状態が
        // この秒だけ続いたら、打鍵していないとみなす。
        const float TypingSpeed = 0.01f;
        const float TypingHoldSeconds = 0.2f;

        [SerializeField] TextAsset catalog;
        // 名前が一覧の id の音声。
        [SerializeField] AudioClip[] clips;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] CompanionScreen screen;
        [SerializeField] AvatarActivity activity;
        [SerializeField] TimeOfDayLight daylight;

        Catalog items;
        Setting setting;
        Player music;
        Player[] players;
        // 踊る曲（AvatarDance）。準備してから止めるまで、音楽と環境音は鳴らさない。
        Player song;
        bool performing;
        float duck = 1f;
        float voiceAt = float.MinValue;
        bool dirty;
        (Transform hand, Transform tip, Vector3 previous)[] fingers = Array.Empty<(Transform, Transform, Vector3)>();
        float typedAt = float.MinValue;
        bool typing;

        // 曲か、再生と一時停止が変わった。
        public event Action MusicChanged;

        public IReadOnlyList<Track> Tracks => items.music;
        public IReadOnlyList<Sound> Sounds => items.sounds;
        public Track CurrentTrack => items.music[TrackIndex];
        public bool MusicPlaying => setting.playing;
        public float MusicVolume => setting.volume;
        int TrackIndex => Mathf.Max(0, Array.FindIndex(items.music, t => t.id == setting.track));

        public static IEnumerable<string> ClipNames(string catalogJson)
        {
            var listed = JsonUtility.FromJson<Catalog>(catalogJson);
            return listed.music.Select(t => t.id).Concat(listed.sounds.Select(s => s.id));
        }

        void Awake()
        {
            items = JsonUtility.FromJson<Catalog>(catalog.text);
            var saved = PlayerPrefs.GetString(PrefsKey, "");
            setting = saved == "" ? new Setting() : JsonUtility.FromJson<Setting>(saved);
            // 初回は、作業中のキーボードだけを鳴らす。音楽と環境音は、利用者が選ぶまで鳴らさない。
            foreach (var sound in items.sounds.Where(s => setting.sounds.All(x => x.id != s.id)))
                setting.sounds.Add(new SoundSetting { id = sound.id, on = !string.IsNullOrEmpty(sound.activity), volume = DefaultVolume });
            music = AddPlayer(CurrentTrack.id, false);
            players = items.sounds.Select(s => AddPlayer(s.id, true)).ToArray();
            song = AddPlayer(CurrentTrack.id, false);
        }

        void Start()
        {
            Debug.Log($"[AmbientAudio] {Describe()}");
            ShowRain();
        }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            fingers = new[] { (HumanBodyBones.LeftHand, HumanBodyBones.LeftIndexDistal), (HumanBodyBones.LeftHand, HumanBodyBones.LeftMiddleDistal), (HumanBodyBones.RightHand, HumanBodyBones.RightIndexDistal), (HumanBodyBones.RightHand, HumanBodyBones.RightMiddleDistal) }
                .Select(f => (animator.GetBoneTransform(f.Item1), animator.GetBoneTransform(f.Item2), Vector3.zero)).ToArray();
        }

        void LateUpdate()
        {
            for (var i = 0; i < fingers.Length; i++)
            {
                var (hand, tip, previous) = fingers[i];
                var position = hand.InverseTransformPoint(tip.position);
                if ((position - previous).magnitude > TypingSpeed * Time.deltaTime) typedAt = Time.time;
                fingers[i].previous = position;
            }
            typing = Time.time - typedAt < TypingHoldSeconds;
        }

        // 打鍵の動きが見えている間だけ、作業中のキーボードを鳴らす。
        bool Working(string id) => activity.Is(id) && activity.CurrentPhase == AvatarActivity.Phase.Loop && typing;

        Player AddPlayer(string id, bool loop)
        {
            var source = gameObject.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = loop;
            // 割り込みを保留する間の AudioListener.pause（SpeechAnalyzerListener.HoldReply）では、返答だけを止める。
            source.ignoreListenerPause = true;
            source.volume = 0f;
            source.clip = Clip(id);
            return new Player { Source = source };
        }

        AudioClip Clip(string id) => clips.First(c => c.name == id);

        SoundSetting SettingOf(Sound sound) => setting.sounds.First(s => s.id == sound.id);
        public bool IsOn(Sound sound) => SettingOf(sound).on;
        public float VolumeOf(Sound sound) => SettingOf(sound).volume;

        public void SetOn(Sound sound, bool value)
        {
            SettingOf(sound).on = value;
            Save();
            ShowRain();
        }

        public void SetVolume(Sound sound, float value)
        {
            SettingOf(sound).volume = value;
            dirty = true;
        }

        public void SetMusicVolume(float value)
        {
            setting.volume = value;
            dirty = true;
        }

        public void ToggleMusic()
        {
            setting.playing = !setting.playing;
            Save();
            MusicChanged?.Invoke();
        }

        // 曲を offset だけ進める。最後の次は最初に戻る。
        public void Skip(int offset) => Change(items.music[(TrackIndex + offset + items.music.Length) % items.music.Length]);

        // 一覧から選んだ曲を、最初から再生する。
        public void Play(Track track)
        {
            setting.playing = true;
            Change(track);
        }

        void Change(Track track)
        {
            setting.track = track.id;
            music.Source.Stop();
            music.Source.clip = Clip(setting.track);
            music.Position = 0f;
            music.Gain = 0f;
            Save();
            MusicChanged?.Invoke();
        }

        public float SongLength => song.Source.clip.length;

        public void PrepareSong(AudioClip clip)
        {
            song.Source.Stop();
            song.Source.clip = clip;
            (song.Position, song.Gain) = (0f, 0f);
            performing = true;
        }

        // 曲を time から鳴らし、いま鳴っている位置を返す。音量が 0 の間と、出力が止まっている間は null。
        public float? PlaySong(float time)
        {
            if (song.Target <= 0f)
            {
                song.Target = GainOf(setting.volume);
                song.Position = time;
                // 曲の始まりは、フェードで小さくしない。
                song.Gain = screen.SoundOff ? 0f : song.Target;
                return null;
            }
            return song.Source.isPlaying && !listener.AudioOutputPaused ? song.Source.time : null;
        }

        public void SeekSong(float time)
        {
            song.Position = time;
            if (song.Source.isPlaying) song.Source.time = time;
        }

        public void StopSong()
        {
            song.Target = 0f;
            performing = false;
        }

        // スライダーを動かしている間は保存せず、離したとき（パネルを閉じたときを含む）に保存する。
        public void SaveVolumes()
        {
            if (dirty) Save();
        }

        void Save()
        {
            dirty = false;
            PlayerPrefs.SetString(PrefsKey, JsonUtility.ToJson(setting));
            PlayerPrefs.Save();
            Debug.Log($"[AmbientAudio] {Describe()}");
        }

        string Describe() => $"音楽 {(setting.playing ? "再生" : "停止")} {CurrentTrack.id} {setting.volume:F2}、環境音 [{string.Join(", ", items.sounds.Where(IsOn).Select(s => $"{s.id} {VolumeOf(s):F2}"))}]";

        void ShowRain()
        {
            var amount = items.sounds.Where(IsOn).Select(s => s.rain).DefaultIfEmpty(0f).Max();
            // 端末の画面の部屋（無効の間もある）と ELF-MN1 の部屋の両方に降らせる。
            foreach (var rain in FindObjectsByType<WindowRain>(FindObjectsInactive.Include, FindObjectsSortMode.None)) rain.SetAmount(amount);
            daylight.SetRain(amount);
        }

        static float GainOf(float volume) => volume * volume * MaxGain;

        void Update()
        {
            music.Target = setting.playing && !performing ? GainOf(setting.volume) : 0f;
            if (song.Target > 0f) song.Target = GainOf(setting.volume);
            var ambient = false;
            for (var i = 0; i < players.Length; i++)
            {
                var sound = items.sounds[i];
                var heard = !performing && IsOn(sound) && (string.IsNullOrEmpty(sound.activity) || Working(sound.activity));
                players[i].Target = heard ? GainOf(VolumeOf(sound)) : 0f;
                ambient |= players[i].Target > 0f && string.IsNullOrEmpty(sound.activity);
            }
            var total = music.Target * music.Target + song.Target * song.Target;
            foreach (var player in players) total += player.Target * player.Target;
            var scale = screen.SoundOff ? 0f : total > MaxGain * MaxGain ? MaxGain / Mathf.Sqrt(total) : 1f;

            // 作業中のキーボードの音は、数秒ごとに鳴ったり止まったりするので、数えない。
            listener.SetMusicPlaying(!screen.SoundOff && (performing || music.Target > 0f || ambient));

            var now = Time.realtimeSinceStartup;
            if (listener.UserSpeaking || listener.VoiceActive) voiceAt = now;
            var talking = now - voiceAt < HoldSeconds;
            duck = Mathf.MoveTowards(duck, talking ? DuckedGain : 1f, (1f - DuckedGain) * Time.unscaledDeltaTime / (talking ? DuckSeconds : ReleaseSeconds));

            // 曲が終わったら次へ進める。出力の機器が変わったときも、Unity が再生を止めるので、止まった位置で区別する。
            if (setting.playing && !music.Source.isPlaying && music.Position >= music.Source.clip.length - 1f) Skip(1);
            Drive(music, scale, FadeSeconds);
            Drive(song, scale, FadeSeconds);
            for (var i = 0; i < players.Length; i++) Drive(players[i], scale, string.IsNullOrEmpty(items.sounds[i].activity) ? FadeSeconds : TypingFadeSeconds);
        }

        void Drive(Player player, float scale, float fadeSeconds)
        {
            var source = player.Source;
            player.Gain = Mathf.MoveTowards(player.Gain, player.Target * scale, MaxGain * Time.unscaledDeltaTime / fadeSeconds);
            source.volume = player.Gain * duck;
            if (source.isPlaying) player.Position = source.time;
            if (player.Gain <= 0f)
            {
                if (source.isPlaying) source.Stop();
            }
            else if (!source.isPlaying)
            {
                source.Play();
                source.time = player.Position;
            }
        }
    }
}
