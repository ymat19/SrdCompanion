using System.Linq;
using ChatdollKit.Dialog;
using ChatdollKit.LLM;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // AnimatorBuilder がビルド時に作った状態を、ChatdollKit の ModelController に名前で登録する。返答のタグ
    // [anim:名前] は、ここで登録した名前だけが動く（ModelController.ToAnimatedVoiceRequest）。立っている待機は
    // ModelController.AddIdleAnimation の "normal" のモードで回し、アクティビティ（Item 74）は、その id のモードに 1 件ずつ登録する
    // （AvatarRoutine が ChangeIdlingModeAsync で切り替える）。AvatarBootstrap.AvatarReady から受ける。
    public sealed class AvatarGestures : MonoBehaviour
    {
        [SerializeField] TextAsset profile;
        [SerializeField] ModelController modelController;
        [SerializeField] DialogProcessor dialogProcessor;
        // AvatarProfile.Motions の順に、クリップの長さとループかどうか。クリップの名前はファイル名と一致しないものが
        // ある（AGIA_Idle_cry_01.fbx の中は AGIA_Idle_cry）ので、実行時に名前で探さず、ビルド時に AnimatorBuilder が
        // 読んだクリップから SceneBuilder が書き込む。
        [SerializeField] float[] lengths;
        [SerializeField] bool[] loops;
        [SerializeField] AvatarActivity activity;
        [SerializeField] AvatarRoutine routine;
        [SerializeField] AvatarDance dance;
        // アクティビティごとの、Intro と Outro の長さと遷移の長さ（AnimatorBuilder.MeasureSequences）。
        [SerializeField] SequenceTiming[] sequences;

        [System.Serializable]
        public sealed class SequenceTiming
        {
            public string id;
            public float introLength;
            // Intro から出る遷移を始めるまでの、Intro の始まりからの秒（Exit Time × 長さ）。Intro のクリップが無ければ 0。
            public float introExit;
            public float loopToOutro;
            public float outroLength;
            // Outro から出る遷移を始めるまでの、Outro の始まりからの秒。Outro のクリップが無ければ 0（すぐ混ぜ始める）。
            public float outroExit;
            public float blendOut;
            // Outro から、tag を持つアクティビティ（research の work）の Intro へ移る遷移の長さ。
            public float toTag;
        }

        // 返答の身振りを、ベースのレイヤーがアクティビティの Intro、Loop、Outro の中で受けたとき、その身振りの長さに足す秒。
        // ModelController は、身振りを受けた時刻から長さを数え、尽きると待機の値に戻す。Outro から出る遷移は、遷移を始めるフレームの
        // BaseParam の値で行き先が決まるので、Outro が終わる前に値が待機に戻ると、身振りは一度も再生されない（Item 88）。
        // 足す秒は、いまの状態の残りと、Outro から出る遷移を始めるまでの秒と、遷移の長さの合計である。
        public float SecondsUntilOutroEnds(bool toTag)
        {
            if (activity == null || !activity.Ready || sequences == null || activity.Current == null) return 0f;
            var timing = sequences.FirstOrDefault(s => s.id == activity.Current.id);
            if (timing == null) return 0f;
            var state = animator.GetCurrentAnimatorStateInfo(0);
            var elapsed = Mathf.Max(0f, state.normalizedTime);
            var transition = toTag ? timing.toTag : timing.blendOut;
            switch (activity.CurrentPhase)
            {
                case AvatarActivity.Phase.Intro:
                    return Mathf.Max(0f, timing.introExit - elapsed * timing.introLength) + timing.loopToOutro + timing.outroExit + transition;
                case AvatarActivity.Phase.Loop:
                    return timing.loopToOutro + timing.outroExit + transition;
                default:
                    return activity.Leaving ? 0f : Mathf.Max(0f, timing.outroExit - elapsed * timing.outroLength) + transition;
            }
        }

        Animator animator;
        // 解析した時点で Outro が終わるまでの秒を足す対象にした身振り。ModelController が BaseParam に書いた（再生が始まった）時点で、
        // その時点の秒に長さを延ばす。文は解析されてから、前の文を話し終えるまでキューで待つので、解析した時点の秒を足すと、
        // 再生する時点で Outro が終わっていても、身振りがその秒だけ長く続く。
        readonly System.Collections.Generic.List<(ChatdollKit.Model.Animation animation, float baseDuration, bool toTag, float parsedAt, float deadline)> extending = new();
        // 延ばした身振りの再生が終わる実時間。会話が終わっても、それまでは待機に戻さない（OnEndAsync）。
        float playingUntil;
        // 返答の 1 つ目の項目に身振りがあり、後の項目の身振りに替わっていないか。
        bool firstGesture;
        // その身振りの BaseParam の値（加算レイヤーの身振りなら 0）。
        int firstBaseParam;
        // 会話が終わっても残した、1 つ目の項目の身振りの BaseParam の値。次の要求が来たら、待機に戻す。
        int? keptBaseParam;
        int lastBaseParam = int.MinValue;
        // Outro の最中に research を受けた会話の、tag のアクティビティの id。会話が終わっても、その Intro を最後まで再生するまで待機に戻さない。
        string pendingTagIntro;
        float pendingTagDeadline;

        void Update()
        {
            if (extending.Count == 0 || animator == null) return;
            var current = animator.GetInteger(AnimatorBuilderNames.ParameterName);
            var changed = current != lastBaseParam;
            lastBaseParam = current;
            for (var i = extending.Count - 1; i >= 0; i--)
            {
                var (animation, baseDuration, toTag, parsedAt, deadline) = extending[i];
                if (Time.realtimeSinceStartup > deadline) { extending.RemoveAt(i); continue; }
                if (!changed || current != animation.ParameterValue) continue;
                var extra = SecondsUntilOutroEnds(toTag);
                animation.Duration = baseDuration + extra;
                if (!toTag) playingUntil = Mathf.Max(playingUntil, Time.realtimeSinceStartup + animation.Duration);
                extending.RemoveAt(i);
                Debug.Log($"[AvatarGestures] 再生が始まったので、長さに Outro が終わるまでの {extra:F1} 秒を足した（{activity.Current.id} {activity.CurrentPhase}）");
            }
        }

        public void Register(GameObject avatar)
        {
            var settings = AvatarProfile.Parse(profile.text);
            animator = avatar.GetComponent<Animator>();
            var motions = settings.Motions();
            // ループするクリップ（待機、手を振るなど）は 1 周が短いので、ChatdollKit が表情に使う既定の長さだけ続ける。
            float Duration(AvatarProfile.Motion motion)
            {
                if (motion.seconds > 0f) return motion.seconds;
                var i = System.Array.IndexOf(motions, motion);
                return loops[i] ? Mathf.Max(lengths[i], modelController.FaceController.DefaultFaceExpressionDuration) : lengths[i];
            }

            foreach (var motion in settings.Stand.clips)
            {
                modelController.RegisterAnimation(motion.name, new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, settings.BaseParamOf(motion), Duration(motion)));
                modelController.AddIdleAnimation(motion.name, Duration(motion));
            }
            foreach (var activity in settings.Sequences)
            {
                var value = settings.BaseParamOf(activity);
                // モードに 1 件だけ登録するので、ModelController が長さのあとに選び直しても同じ Animation（同じ Id）が選ばれ、
                // ModelController.UpdateAnimation は何もしない。長さは、ModelController.AddIdleFace と同じ float.MaxValue にする。
                modelController.RegisterAnimation(activity.id, new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, value, float.MaxValue));
                modelController.AddIdleAnimation(activity.id, float.MaxValue, mode: activity.id);
                // 返答のタグで始めるとき（調べ物の research）は、調べ終わるまで続けるために holdSec の長さで登録する。
                if (!string.IsNullOrEmpty(activity.tag))
                    modelController.RegisterAnimation(activity.tag, new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, value, activity.holdSec));
            }
            foreach (var motion in settings.gestures)
            {
                var animation = motion.layer
                    // 加算のレイヤーの身振りは、待機（BaseParam 0）に重ねる。
                    ? new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, 0, Duration(motion), motion.name, AnimatorBuilderNames.AdditiveLayerName)
                    : new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, settings.BaseParamOf(motion), Duration(motion));
                modelController.RegisterAnimation(motion.name, animation);
            }
            // ダンスのタグは、ModelController が知らない名前を読み飛ばすので登録する。再生はせず、HandleSplittedText で AvatarDance に渡す。
            foreach (var tag in dance.Tags) modelController.RegisterAnimation(tag, new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, 0, 0f, tag, AnimatorBuilderNames.AdditiveLayerName));
            // 会話が終わったら（エラーで終わったときも）、身振りを待機に戻す。ChatdollKit の ModelController.AnimatedSay は、
            // 話し終えたあと、動いている身振りの残りの長さだけ待ってから待機に戻すので、感情の姿勢が聞き取りに戻ったあとも
            // 続いた。AIAvatar が自分の Awake で入れる OnEndAsync は残したまま重ねる。
            var previous = dialogProcessor.OnEndAsync;
            dialogProcessor.OnEndAsync = async (endConversation, token) =>
            {
                if (previous != null) await previous(endConversation, token);
                // Outro の最中に research を受けた会話は、調べ物が Outro より先に終わっても、tag のアクティビティの Intro を最後まで
                // 再生してから待機に戻す（机に座って調べる動作が必ず 1 回出る）。
                while (pendingTagIntro != null && !token.IsCancellationRequested && Time.realtimeSinceStartup < pendingTagDeadline)
                {
                    if (activity.Is(pendingTagIntro) && activity.CurrentPhase != AvatarActivity.Phase.Intro) break;
                    await System.Threading.Tasks.Task.Yield();
                }
                pendingTagIntro = null;
                // 解析した時点で Outro が終わるまでの秒を足す対象にした身振り（research 以外）が、まだ再生されていないか、再生中なら、
                // 待機に戻さない。StartIdling は、Outro から出る遷移の行き先を待機の値に決めてしまい、身振りが一度も再生されない
                // （最後の文が持つ身振り）。ModelController は、身振りの長さが尽きると自分で待機に戻る（GetQueuedAnimation が空を返し、
                // UpdateAnimation が StartIdling(false) を呼ぶ）ので、待たずに会話を終える。
                var now = Time.realtimeSinceStartup;
                // 1 つ目の項目の身振りは、話し終えたところで切らずに、最後まで再生する。取り消された返答では、次の要求を待つ間に残さない。
                var keepFirst = firstGesture && !token.IsCancellationRequested;
                firstGesture = false;
                var keepGesture = (keepFirst || now < playingUntil || extending.Any(e => !e.toTag && now < e.deadline));
                // extending の身振りは、待機に戻すと一度も再生されないことがあるので、次の要求が来ても残す。
                if (keepFirst && now >= playingUntil && !extending.Any(e => !e.toTag && now < e.deadline)) keptBaseParam = firstBaseParam;
                if (keepGesture) Debug.Log("[AvatarGestures] 身振りが再生を終えるまで、会話が終わっても待機に戻さない");
                else modelController.StartIdling();
            };
            // 会話が終わったあとも残した身振りは、次の要求が来たら待機に戻す。戻さないと、返答を待つ間も手を振り続ける。身振りの長さが尽きて、もう
            // 待機に戻っていれば（BaseParam が変わっている）、何もしない。加算レイヤーの身振りは BaseParam が 0 なので、対象にしない。
            // 触れたときの合図では戻さない。AvatarTouch が、合図を送る直前に反応の身振りを登録しているので、戻すと、その身振りが取り消される。
            var previousRequest = dialogProcessor.OnRequestRecievedAsync;
            dialogProcessor.OnRequestRecievedAsync = (text, payloads, requestToken) =>
            {
                if (keptBaseParam is int kept && kept != 0 && !(text ?? "").StartsWith("$touch_") && animator.GetInteger(AnimatorBuilderNames.ParameterName) == kept)
                {
                    Debug.Log("[AvatarGestures] 次の要求が来たので、残していた身振りを待機に戻す");
                    modelController.StartIdling();
                }
                keptBaseParam = null;
                return previousRequest != null ? previousRequest(text, payloads, requestToken) : Cysharp.Threading.Tasks.UniTask.CompletedTask;
            };
            // 返答のストリームで、タグだけが先に届くと（例: 「[anim:wave_hand]」のあとに「[face:Joy]おかえり！」）、
            // LLMContentProcessor はそれを声の無い 1 つ目の項目に切り分け、AIAvatar はその項目に StartIdlingOnEnd を立てる。
            // すると、声の無い項目の AnimatedSay が終わった直後、身振りが動き出す前に待機で上書きされた。
            // 声の無い項目では待機に戻さない（会話の終わりの待機への戻りは、上の OnEndAsync が受け持つ）。
            var contentProcessor = dialogProcessor.GetComponent<LLMContentProcessor>();
            var split = contentProcessor.HandleSplittedText;
            // ChatdollKit の Animation は登録した名前を持たないので、ログに出すために BaseParam の値から名前を引く。
            var baseNames = settings.Stand.clips.Concat(settings.gestures.Where(g => !g.layer)).ToDictionary(settings.BaseParamOf, m => m.name);
            foreach (var activity in settings.Sequences) baseNames[settings.BaseParamOf(activity)] = string.IsNullOrEmpty(activity.tag) ? activity.id : activity.tag;
            string NameOf(ChatdollKit.Model.Animation a) => a.LayeredAnimationName ?? (baseNames.TryGetValue(a.ParameterValue, out var n) ? n : a.ParameterValue.ToString());
            var held = settings.Sequences.Where(a => !string.IsNullOrEmpty(a.tag)).Select(a => a.tag).ToHashSet();
            var tagActivityId = settings.Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.tag))?.id;
            contentProcessor.HandleSplittedText = item =>
            {
                split?.Invoke(item);
                // 頼まれたことのタグは、身振りとして登録しない。ModelController は、登録した身振りを、いまの内装のまま返答の途中で始める。
                foreach (var errand in settings.errands) if (item.Text.Contains($"[anim:{errand.tag}]")) routine.Request(errand.tag);
                // 出した身振りと表情の名前だけを残す（会話の本文はログに出さない決まり）。
                if (item.Data is AnimatedVoiceRequest shown)
                {
                    var faces = shown.AnimatedVoices.SelectMany(v => v.Faces).Select(f => f.Name).ToArray();
                    var anims = shown.AnimatedVoices.SelectMany(v => v.Animations).Select(NameOf).ToArray();
                    if (faces.Length + anims.Length > 0) Debug.Log($"[AvatarGestures] 表情: {(faces.Length > 0 ? string.Join("、", faces) : "-")}  身振り: {(anims.Length > 0 ? string.Join("、", anims) : "-")}");
                }
                var danceTags = 0;
                if (item.Data is AnimatedVoiceRequest dancing)
                    foreach (var voice in dancing.AnimatedVoices)
                    {
                        danceTags += voice.Animations.RemoveAll(a => dance.Handle(a.LayeredAnimationName));
                        // 踊る間に全身の身振りを受けると、家具を出すアクティビティ（research）に移ることがある。
                        if (dance.Active) voice.Animations.RemoveAll(a => string.IsNullOrEmpty(a.LayeredAnimationName));
                    }
                // AIAvatar は、返答の 1 つ目の項目に StartIdlingOnEnd を立てる。立てたままだと、ModelController.AnimatedSay が、話し終えたあと、身振りの
                // 残りの長さだけ待つので、次の文まで無音が続く（ビルド 845 の wave_hand で 4〜6 秒）。身振りのある項目では下ろす。待機への
                // 戻りは、次の身振り、上の OnEndAsync、登録した長さのどれかが受け持つ。ChatdollKit には、待たせない設定が無い
                // （AIAvatar.cs と ModelController.cs を読んだ）。
                if (item.IsFirstItem) firstGesture = false;
                if (item.Data is AnimatedVoiceRequest gesturing && gesturing.AnimatedVoices.Any(v => v.Animations.Count > 0))
                {
                    // 調べ物の research は holdSec の長さなので、最後まで待つと、話し終えても机に座り続ける。
                    firstGesture = item.IsFirstItem && !gesturing.AnimatedVoices.SelectMany(v => v.Animations).Any(a => held.Contains(NameOf(a)));
                    firstBaseParam = gesturing.AnimatedVoices.SelectMany(v => v.Animations).Last().ParameterValue;
                    gesturing.StartIdlingOnEnd = false;
                }
                // 会話が終わると踊り始めるので、身振りは残さない。
                if (danceTags > 0) firstGesture = false;
                // 項目の文は「 [anim:wave_hand]」のように先頭に空白があり、ToAnimatedVoiceRequest はその空白を空の声として足すので、
                // 声の文が空かで見る。
                if (item.Data is AnimatedVoiceRequest request && request.AnimatedVoices.All(v => v.Voices.All(voice => string.IsNullOrWhiteSpace(voice.Text))))
                {
                    request.StartIdlingOnEnd = false;
                }
                // ベースのレイヤーの身振りは、再生が始まった時点で、Outro が終わるまでの秒を足した長さにする（Update）。解析した時点で
                // 足す対象になった項目は、話し終えたあとの待ちを延ばさないよう、StartIdlingOnEnd を下ろす。ModelController.AnimatedSay は、
                // StartIdlingOnEnd が立った項目では、話し終えたあと、身振りの残りの長さだけ待ち、次の文が始まらない。待機への戻りは、
                // 次の身振り、上の OnEndAsync、登録した長さのどれかが受け持つ（research と同じ）。
                if (item.Data is AnimatedVoiceRequest toExtend)
                    foreach (var voice in toExtend.AnimatedVoices)
                        for (var i = 0; i < voice.Animations.Count; i++)
                        {
                            var animation = voice.Animations[i];
                            if (!string.IsNullOrEmpty(animation.LayeredAnimationName) || animation.ParameterKey != AnimatorBuilderNames.ParameterName) continue;
                            var isTag = held.Contains(NameOf(animation));
                            var extra = SecondsUntilOutroEnds(isTag);
                            if (extra <= 0f) continue;
                            var replaced = new ChatdollKit.Model.Animation(animation.ParameterKey, animation.ParameterValue, animation.Duration);
                            voice.Animations[i] = replaced;
                            extending.Add((replaced, animation.Duration, isTag, Time.realtimeSinceStartup, Time.realtimeSinceStartup + extra + animation.Duration + 10f));
                            toExtend.StartIdlingOnEnd = false;
                            Debug.Log($"[AvatarGestures] {NameOf(animation)} は、再生が始まった時点で、Outro が終わるまでの秒（解析した時点では {extra:F1} 秒）を足す（{activity.Current.id} {activity.CurrentPhase}）");
                            if (isTag)
                            {
                                pendingTagIntro = tagActivityId;
                                pendingTagDeadline = Time.realtimeSinceStartup + extra + 20f;
                            }
                        }
                // タグで始めるアクティビティ（調べ物の research）は、holdSec の長さで登録し、調べ終わるまで続ける。ChatdollKit の
                // ModelController.AnimatedSay は、StartIdlingOnEnd が立った項目では話し終えたあと身振りの残りの長さを待つので、
                // そのままだと調べ終わっても答えの文を話し始めない。待機への戻りは、次の身振りのタグ、上の OnEndAsync、
                // AIAvatar の OnStopAsync、登録した長さのどれかが受け持つ。
                if (item.Data is AnimatedVoiceRequest holding && holding.AnimatedVoices.SelectMany(v => v.Animations).Any(a => held.Contains(NameOf(a))))
                {
                    holding.StartIdlingOnEnd = false;
                }
            };
            Debug.Log($"[AvatarGestures] 登録した身振り: {string.Join("、", settings.gestures.Select(g => g.name).Concat(held))}");
        }
    }

    // AnimatorBuilder（Editor のアセンブリ）と同じ名前を、実行時のアセンブリから使う。
    public static class AnimatorBuilderNames
    {
        public const string ParameterName = "BaseParam";
        public const string AdditiveLayerName = "Additive Layer";
        public const string FacialLayerName = "AFK Facial";
        public const string DozeLayerName = "Doze";
        // 上半身のレイヤー（snack の食べる動き）。AvatarActivity が重みを動かす。
        public const string UpperBodyLayerName = "Upper Body";
        // 上半身のクリップが、かじる瞬間だけ 1 にする曲線（Animator のパラメーター）。SnackBite が読む。
        public const string BiteParameter = "SnackBite";
        // 上半身のクリップが、BlendShape で目を閉じている度合い（0〜1）の曲線（Animator のパラメーター）。FaceBlendShapeSum が読む。
        public const string EyesClosedParameter = "EyesClosed";
        // 上半身のクリップを選ぶ番号（snack.kinds の添字）。SnackBite が、種類を引いたときに書く。
        public const string SnackKindParameter = "SnackKind";
        // ルートを下げる量（アバターのルートの座標、m）。AnimatorBuilder が、groundBone のあるアクティビティのクリップに、この
        // パラメーターを動かす曲線を足す。PropGrounding が読む（Item 87）。
        public const string PropDropParameter = "PropDrop";
        // PropDrop と、クリップの Hips の高さで決める量を混ぜる割合（0 なら PropDrop、1 なら Hips）。phone の Outro が 1。
        public const string PropHipsParameter = "PropHips";
        // 横になるアクティビティの Intro と Outro で、ベッドと体を上げる割合（0〜1）。AnimatorBuilder が、クリップの RootT.y から決めて
        // 曲線にする。AvatarPlacement が読む（Item 88）。
        public const string BedRiseParameter = "BedRise";
        // うとうとのレイヤーの状態の名前（AnimatorBuilder が作り、AvatarDoze が CrossFade で呼ぶ）。
        public const string DozeLight = "Doze50";
        public const string DozeDeep = "Doze100";
        public const string WakeLight = "WakeUp50";
        public const string WakeDeep = "WakeUp100";
    }
}
