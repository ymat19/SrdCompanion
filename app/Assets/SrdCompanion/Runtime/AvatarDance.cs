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
            // 曲の時刻（秒）と、そこから出す表情（VRM の表情か、IMERIS.json の faces の名前）。
            public Face[] faces;
            // 紙吹雪を降らせる、曲の時刻（秒）の区間。
            public Span[] confetti;
            // 踊り終える、曲の時刻（秒）。曲より後まで続く。
            public float end;
        }

        [Serializable]
        public sealed class Section
        {
            public float song;
            public float motion;
        }

        [Serializable]
        public sealed class Face
        {
            public float song;
            public string name;
        }

        [Serializable]
        public sealed class Span
        {
            public float from;
            public float to;
        }

        // 曲より先に踊り始める秒。曲の始まりに合わせた動きは、モーションの 2 秒目から始まる。
        const float LeadIn = 1.5f;
        const float FadeInSeconds = 0.6f;
        const float LegEaseSeconds = 0.4f;
        const float FadeOutSeconds = 0.8f;
        // ショートで、モーションの先へ飛ぶときに混ぜる秒（unitychan-crs の StageDirector と同じ）。
        const float SectionBlend = 0.5f;
        // モーションの時刻が曲とこの秒より離れたら、曲を合わせ直す。出力の機器が替わったときと、マイクの操作で出力を止めたときに起きる。
        const float ResyncSeconds = 0.2f;
        // 立ち上がるのと返答が終わるのを、この秒より長く待ったら始めない。
        const float StartTimeout = 40f;
        // 立ってから構図が止まるのを待つ秒の上限。利用者が視点を動かし続けている間は、止まらない。
        const float SettleTimeout = 8f;
        // 踊る間の、上着の裾の揺れ骨の硬さと減衰。元の値（1 と 0.4）は、踊る速さではとなりの骨と別々に振れて、裾が裂けて見える。
        // イメリスのスカートの揺れ骨と同じ値にする。ふだんの柔らかい揺れは変えない。
        const float HemStiffness = 3.5f;
        const float HemDrag = 1f;
        const string StopTag = "dance_stop";
        const string WideKey = "SrdCompanion.DanceWide";
        // 引いた構図の、立つ構図に対する大きさ。ELF-MN1 の画面の幅に、最も広げた両手が収まる上限は 0.646 倍である。
        public const float WideZoom = 0.64f;
        // 引いた構図で、両足を付けたまま腕を左右に大きく振る間（widePulls）の大きさ。この大きさなら、体をほとんど滑らせずに手が収まる。
        const float PulledZoom = 0.54f;

        // 踊りをやめる言葉。「仕事をやめて」「電車が止まって」のように、別の物事をやめる話では止めないよう、前に来る言葉を限る。
        // 一致しない言い方では、返答のタグ（dance_stop）で止まる。
        const string Dancing = "(?:(?:踊り|おどり|ダンス|ライブ|ステージ|曲|歌|音楽|(?:(?<![ァ-ヶー一-龠々の])|(?<=[こそ今曲歌]の))音|それ|これ|(?:踊る|おどる|歌う|うたう|動く)の)(?:を|は|も)?)";
        // 言い切りの形。「やめて」だけで命令になるので、別の物事を示す助詞か名詞（「タイマー止めて」）が直前に無ければ止める。
        const string Command =
            @"(?:(?:や|辞|(?<![きびけみ])止)め(?:て(?!る|た|い[るたなま]|な[かいく]|よか|から|も(?!ら)|は|しま|み|き|おい?た|\d|[一二三四五六七八九十])|ろ(?!って)|なさい)"
            + @"|(?:止|と)まって(?!る|た|い[るたなま]|から|も|は)"
            + @"|(?<!ノン)ストップ(?!ウ|モ)|(?:中止|終了)(?:して(?!る|た|い[るたなま]|から|も|は)|$|[。！!]))";
        // 「暖房もう本当に止めて」で止めないように、命令の前の、強調、時、程度の語を読み飛ばし、その前に別の物事があるかを見る。
        // 読み飛ばす語は、IPADIC の品詞の「副詞」「名詞-副詞可能」「名詞-形容動詞語幹」から選んだ。形態素解析のライブラリは使わない。
        // iOS の NLTagger は、日本語の品詞を返すと確認できず（Apple の開発者フォーラムの 669890）、MeCab 系は辞書の同梱が要るためである。
        const string Firm =
            "(?:マジで?|ガチで?|ダメ|イヤ|ヤダ|本当に?|ほんとう?に?|絶対に?|すぐに?|無理|駄目|嫌|即|今日?|いま(?=すぐ)|全部[をは]?|もう|ちょっと|とりあえず|いったん|やっぱり?|そろそろ|早く|はやく|まず|とにかく"
            + "|とても|いつも|さすがに|流石に|先に|いい加減に?|[今一][回旦度]|(?:大?至急|早急|即座|即刻|速やか|ただち|直ち)に?)";
        const string Aside =
            "(?:(?:[ァ-ヶー一-龠々]?[日月年時夜朝昼夕晩春夏秋冬曜旬週後度回旦頃次末々]|[ァ-ヶー一-龠々]{0,2}[中前間])"
            // 時の漢字で終わるが、時を表さない名詞。
            + "(?<!徹夜|通夜|出前|名前|人間|仲間|手間|隙間|世間|空間|[制速温湿角濃態支仕]度|集中|熱中|夢中|始末|端末|[挽撤巡周旋]回|[来在訪]日)"
            + "|以上|今|[夕朝]方|明け方|昔|普段|当分|当面|現在|将来|場合|[十充半多随]分|全体|結局|結構|普通|正直|全然|一緒|是非"
            + "|実際|本来|当然|大体|最近|一[切部番瞬生体層応斉]|[突断]然|直接|早速|即刻|折角|流石|案外|余計|今更|何故|極力|特別|勝手|(?:近所)?迷惑|危険|緊急|最悪|残念|大変|失礼|勘弁|邪魔|面倒|不快|限界|了解|来客|嘘|私|ゴメン)";
        const string Skip = "(?:" + Firm + "|" + Aside + "(?:だけ|くらい|ぐらい|ばかり|まで|から|こそ)?(?:[でに]?[はも]|[でに])?)";
        const string Free = "(?:(?<!" + Skip + "|[をはがもにの])(?<![ァ-ヶー一-龠々])|(?<=イメリス))";
        // 強調の言葉の前にあっても、止める物事を示さない助詞（「外では」「疲れたの」「人が来るの」「母の前では」）。
        const string Aloof = "(?:(?<!" + Skip + ")(?<=に|[でに][はも]|[たいな]の|[こそあ]の|[こそあ][れこ](?:だけ)?[はも]|が[ァ-ヶー一-龠々]?[ぁ-ん]{1,3}の|の(?=[前中間後横]では)))";
        const string Alone = "(?:" + Free + "|(?<=(?:" + Free + "|" + Aloof + ")" + Skip + "*(?:" + Firm + "|" + Aside + "(?:[はで]|だけ|こそ|まで)|私|嘘|最悪|[回旦度])))";
        // ほかの意味にもなる形。踊りを指す言葉か、文の始まり、区切り、「もう」などのあとだけで止める。
        const string Ambiguous =
            @"(?:(?:や|辞|止)め(?:よう?(?![かと])|ます|たい|た$|に[しす]|$)|とめ(?:て(?!る|た|い[るたなま])|ろよ?(?=$|[。！!]))|[待ま]って(?!る|た|て|い|ま)"
            + @"|(?:やめ){2}|終わり(?=$|[。！!、]|ね$)|(?:踊|おど)らない(?:で|$)|おしまい(?!ま)|終わって(?=$|[。！!、]|ください|ほしい|よ|いい)|終わりに[しす]|終わりで(?:いい(?!の|ん|か|わけ|な)|お願い|頼む)|そこまで(?=$|[。！!、]|で(?!す)|に[しす]))";
        // 曲の音を指す言い方と、頼みの取り消し。「黙って見てるね」「外がうるさい」「明日の予約、キャンセルして」で止めないよう、言い切ったときだけ止める。
        const string Hush =
            "(?:静かに|しずかに)(?:して(?=(?:[よね]|ください|くれ(?:る|ない|ません)?|ほしい|ちょうだい)?(?:$|[。！!？?])|、?お願い)|しろよ?(?=$|[。！!])|しなさい(?=$|[。！!])|(?=$|[！!]))";
        // 感想や、ほかの用事の話にもなるので、文の始まりか、踊りを指す言葉のあとに限る。
        const string Shout =
            "(?:(?:^|[。！!？?])(?:(?:イメリス|ねえ|もう|ちょっと|やっぱり?|じゃあ|はい|今すぐ)[、,\\s]?)*(?:(?:踊り|ダンス|曲|歌|音楽)[がをはも]?)?)"
            + "(?:(?:黙|だま)(?:って(?:て|よ|くれ|ください|ほしい)?|れよ?|りなさい)(?=$|[。！!])|うるさい(?:よ|な[あぁ]?|ね)?(?=$|[。！!])"
            + "|キャンセル(?:(?:して|で)(?:よ|ください|ほしい|お願い(?:します)?)?)?(?=$|[。！!]))";
        static readonly Regex stopWords = new(
            $"{Dancing}{Skip}*{Command}|{Alone}{Command}"
            + $@"|(?:{Dancing}|(?:^|もう|ちょっと|そろそろ|いったん|一旦|一回|から|ので|はい|じゃあ|ねえ|[、。,\s])(?:を|は|も)?){Ambiguous}|{Shout}"
            + $@"|(?:{Dancing}|(?:^|イメリス|今すぐ|もう|ちょっと|そろそろ|いったん|一旦|一回|から|ので|はい|じゃあ|ねえ|[、。,\s])(?:を|は|も)?){Hush}"
            + "|(?:踊|おど)らなくて(?:も)?(?:いい|大丈夫)(?!の|ん|か)|(?:ダンス|曲|歌|音楽)を?(?:消|け|切)(?:して|って)(?!る|た|い|も|から|な)"
            + "|もういい(?:よ|から|や|です|$)");
        // 続きの言葉で意味が変わる終わり方。認識の途中では止めず、文が終わるのを待つ。
        static readonly Regex unfinished = new("(?:め|めた|まって|待って|ない|ストップ|もういい|中止|終了|終わって|終わり|おしまい|そこまで|いい|大丈夫|消して|切って|静かに|しずかに|かにして|キャンセルして|黙って|だまって|黙れ|だまれ|うるさい|キャンセル|キャンセルで|ろ|(?:静|しず)かに(?:してよ|してね|してください|してくれる?|してほしい|しなさい)|(?:黙|だま)(?:ってよ|ってください|ってほしい|れよ|りなさい|ってて|ってくれ)|うるさい(?:よ|ね|な[あぁ]?)|キャンセル(?:して|で)(?:よ|ください|ほしい)|ろよ|いいわ)$");

        [SerializeField] TextAsset profile;
        [SerializeField] TextAsset catalog;
        // 名前が Dance.json の id の曲。
        [SerializeField] AudioClip[] clips;
        [SerializeField] AnimationClip motion;
        // A、I、U、E、O の、モーションの時刻ごとの重み（0〜1）。
        [SerializeField] AnimationCurve[] mouthCurves;
        // モーションの時刻ごとの、体の移動のうち引く分（X と Z。Humanoid の体の座標。SceneBuilder の DanceTravel）。
        [SerializeField] AnimationCurve[] travelCurves;
        // 同じ値の、引いた構図の分。
        [SerializeField] AnimationCurve[] wideTravelCurves;
        // 引いた構図で、カメラをさらに引く間。モーションの時刻の、始まりと終わり（SceneBuilder の DanceTravel）。
        [SerializeField] Vector2[] widePulls;
        [SerializeField] AmbientAudio ambience;
        [SerializeField] AvatarActivity activity;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] RoomChange roomChange;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] SpeechController speechController;
        [SerializeField] ModelController modelController;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] SrdLipSyncBlendShape mouth;

        Song[] songs;
        Animator animator;
        Transform hips;
        Transform[] legs = Array.Empty<Transform>();
        Quaternion[] legShown, legOffsets;
        float legEase;
        bool graphWasValid;
        (VRMSpringBone spring, float stiffness, float drag)[] hems;
        Song requested;
        float requestedAt;
        // 返答のタグで頼まれたか。
        bool requestedByReply;
        float standingSince;
        Song playing;
        // 曲の時刻（秒）。始まる前は負。
        float time;
        float motionTime;
        float weight;
        bool stopping;
        bool wide;
        // 返答の声が鳴り始めてから、返答が終わるまで。
        bool replying;
        string face;
        float[] mouthShape;
        PlayableGraph graph;
        AnimationPlayableOutput output;
        AnimationMixerPlayable mixer;
        readonly AnimationClipPlayable[] sections = new AnimationClipPlayable[2];

        public event Action Changed;

        public IReadOnlyList<Song> Songs => songs;
        // 踊っているか、踊り始めるのを待っている。
        public bool Active => requested != null || playing != null && !stopping;
        // 返答を話し終えて、寝室に立つのを待っている。
        public bool Waiting => requested != null && playing == null && !Speaking;
        // モーションが姿勢を決めている（やめて待機に混ぜている間を含む）。
        public bool Moving => playing != null;
        // 待機の姿勢に対する、踊る姿勢の割合。
        public float Share => playing != null ? output.GetWeight() : 0f;
        // 曲の、紙吹雪を降らせる区間か。
        public bool Celebrating
        {
            get
            {
                if (playing == null) return false;
                foreach (var span in playing.confetti)
                    if (time >= span.from && time < span.to) return true;
                return false;
            }
        }
        // 引いた構図で映す間。
        public bool Wide => wide && Moving && Active;
        // 引いた構図の、いまの大きさ。
        public float WideShare => WideZoomAt(widePulls, motionTime);
        public static float WideZoomAt(Vector2[] pulls, float at) => Array.Exists(pulls, p => at >= p.x && at < p.y) ? PulledZoom : WideZoom;
        public Song Current => requested ?? playing;
        public IEnumerable<string> Tags => songs.Select(s => s.tag).Append(StopTag);

        // 踊る間の構図の設定。体の横の移動も構図ごとに違い、途中で替えると体が横に飛ぶので、次に踊り始めるときから使う。
        public static bool WideOn
        {
            get => PlayerPrefs.GetInt(WideKey, 0) == 1;
            set
            {
                PlayerPrefs.SetInt(WideKey, value ? 1 : 0);
                PlayerPrefs.Save();
                Debug.Log($"[AvatarDance] 踊る間の構図: {(value ? "引いた構図" : "いまの大きさ")}");
            }
        }

        public static IEnumerable<string> ClipNames(string catalogJson) => JsonUtility.FromJson<Catalog>(catalogJson).songs.Select(s => s.id);

        void Awake()
        {
            songs = JsonUtility.FromJson<Catalog>(catalog.text).songs;
            listener.PartialHeard += OnPartial;
            listener.TurnAccepted += OnTurn;
            listener.ReplyStopping += OnReplyStopping;
        }

        void OnDestroy()
        {
            listener.PartialHeard -= OnPartial;
            listener.TurnAccepted -= OnTurn;
            listener.ReplyStopping -= OnReplyStopping;
            if (graph.IsValid()) graph.Destroy();
        }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            animator = avatar.GetComponent<Animator>();
            // dance.fbx のモーションには、unitychan-crs のイベント（OnCallMusicPlay）が入っている。このアプリには
            // イベントを受け取るクラスが無く、踊るたびに「has no receiver」のエラーがログと Sentry に出るので、イベントを送らない。
            animator.fireEvents = false;
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            mouthShape = new float[mouthCurves.Length];
            legs = new[] { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot }
                .Select(animator.GetBoneTransform).ToArray();
            legShown = legs.Select(l => l.localRotation).ToArray();
            legOffsets = new Quaternion[legs.Length];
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
            requestedByReply = true;
            return true;
        }

        // 返答を話し終えて、立ってから踊り始める。
        public void Request(Song song)
        {
            requested = song;
            requestedByReply = false;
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
            if (Active && stopWords.IsMatch(text) && !unfinished.IsMatch(text)) Stop("認識の途中の言葉");
        }

        void OnTurn(string text)
        {
            if (Active && stopWords.IsMatch(text)) Stop("利用者の言葉");
        }

        // 「踊って」への返答を、利用者が途中で止めた。
        void OnReplyStopping()
        {
            if (requested != null && requestedByReply && playing == null) Stop("返答への割り込み");
        }

        bool Speaking => dialogProcessor.Status != DialogProcessor.DialogStatus.Idling || speechController.AudioSource.isPlaying;

        void Update()
        {
            if (animator == null) return;
            if (playing == null && graph.IsValid() && !animator.IsInTransition(0)) graph.Destroy();
            if (requested != null && playing == null)
            {
                var standing = activity.Is("stand") && !animator.IsInTransition(0) && roomChange.InBedroom && !roomChange.Dark;
                if (!standing) standingSince = Time.realtimeSinceStartup;
                if (Speaking) requestedAt = Time.realtimeSinceStartup;
                else if (standing && (fit.Settled || Time.realtimeSinceStartup - standingSince > SettleTimeout)) Begin();
                else if (Time.realtimeSinceStartup - requestedAt > StartTimeout) Stop("立ち上がらない");
            }
            if (playing != null) Advance();
        }

        void Begin()
        {
            (playing, requested) = (requested, null);
            (time, weight, stopping, replying, face) = (-LeadIn, 0f, false, false, null);
            wide = WideOn;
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
            Debug.Log($"[AvatarDance] 踊り始めた: {playing.id}{(wide ? "（引いた構図）" : "")}");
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
            var index = playing.sections.Length - 1;
            while (index >= 0 && time < playing.sections[index].song) index--;
            var section = playing.sections[Mathf.Max(0, index)];
            var blend = index > 0 ? Mathf.Clamp01((time - section.song) / SectionBlend) : 1f;
            Place(0, section, blend);
            Place(1, playing.sections[Mathf.Max(0, index - 1)], 1f - blend);
            output.SetWeight(Mathf.SmoothStep(0f, 1f, weight));
            var at = motionTime = MotionTime(section);
            // 返答の声が鳴り始めてから返答が終わるまでは、文の間も、返答の口の形だけにする。
            replying = speechController.AudioSource.isPlaying || replying && Speaking;
            UpdateFace();
            for (var i = 0; i < mouthShape.Length; i++) mouthShape[i] = mouthCurves[i].Evaluate(at) * weight;
            mouth.SetSong(replying ? null : mouthShape);
        }

        // 曲に合わせた表情。返答の間は、返答の表情に任せ、終わったら戻す。
        void UpdateFace()
        {
            if (Speaking)
            {
                face = null;
                return;
            }
            var index = playing.faces.Length - 1;
            while (index > 0 && time < playing.faces[index].song) index--;
            var next = playing.faces[index].name;
            if (next == face) return;
            face = next;
            modelController.FaceController.SetFace(new List<FaceExpression> { new(face, float.MaxValue, string.Empty) });
        }

        // PlayableGraph をつないだフレームと外したフレームで、足の IK が重みに関係なく切り替わり、脚が数 cm 飛ぶ。IK を使わないと足の滑りが
        // 増えるので、切り替わりの差を足して、時間をかけて消す。
        void EaseLegs()
        {
            if (graph.IsValid() != graphWasValid)
            {
                graphWasValid = graph.IsValid();
                legEase = 1f;
                for (var i = 0; i < legs.Length; i++) legOffsets[i] = legShown[i] * Quaternion.Inverse(legs[i].localRotation);
            }
            legEase = Mathf.MoveTowards(legEase, 0f, Time.deltaTime / LegEaseSeconds);
            for (var i = 0; i < legs.Length; i++)
            {
                if (legEase > 0f) legs[i].localRotation = Quaternion.Slerp(Quaternion.identity, legOffsets[i], Mathf.SmoothStep(0f, 1f, legEase)) * legs[i].localRotation;
                legShown[i] = legs[i].localRotation;
            }
        }

        // モーションは舞台の上を 1 m 以上移動するので、画面に収まる分だけを残して引く。
        void LateUpdate()
        {
            EaseLegs();
            if (playing == null) return;
            var travel = Vector3.zero;
            var curves = wide ? wideTravelCurves : travelCurves;
            for (var i = 0; i < sections.Length; i++)
            {
                var at = (float)sections[i].GetTime();
                travel += new Vector3(curves[0].Evaluate(at), 0f, curves[1].Evaluate(at)) * mixer.GetInputWeight(i);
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

        // 待機の遷移の途中では、PlayableGraph を破棄しない。遷移が別の遷移に割り込まれた間は、Animator は、割り込まれた時点の姿勢から混ぜる。
        // そこで破棄すると、その姿勢が失われ、全部のマッスルが 0 の姿勢（膝を曲げてしゃがみ、足が浮く）が、遷移が終わるまで混ざる。重みを 0 にして残し、
        // 遷移が終わってから Update で破棄する。踊り始めるのも、遷移していないときだけである（Update の standing）。
        void End()
        {
            output.SetWeight(0f);
            foreach (var (spring, stiffness, drag) in hems) (spring.m_stiffnessForce, spring.m_dragForce) = (stiffness, drag);
            ambience.StopSong();
            mouth.SetSong(null);
            playing = null;
            stopping = false;
            if (face != null) modelController.FaceController.SetFace(new List<FaceExpression> { new("Neutral", 0f, string.Empty) });
            Changed?.Invoke();
        }
    }
}
