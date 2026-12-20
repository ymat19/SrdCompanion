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

        public void Register(GameObject avatar)
        {
            var settings = AvatarProfile.Parse(profile.text);
            var motions = settings.Motions();
            // ループするクリップ（待機、手を振るなど）は 1 周が短いので、ChatdollKit が表情に使う既定の長さだけ続ける。
            float Duration(AvatarProfile.Motion motion)
            {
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
            // 会話が終わったら（エラーで終わったときも）、身振りを待機に戻す。ChatdollKit の ModelController.AnimatedSay は、
            // 話し終えたあと、動いている身振りの残りの長さだけ待ってから待機に戻すので、感情の姿勢が聞き取りに戻ったあとも
            // 続いた。AIAvatar が自分の Awake で入れる OnEndAsync は残したまま重ねる。
            var previous = dialogProcessor.OnEndAsync;
            dialogProcessor.OnEndAsync = async (endConversation, token) =>
            {
                if (previous != null) await previous(endConversation, token);
                modelController.StartIdling();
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
            contentProcessor.HandleSplittedText = item =>
            {
                split?.Invoke(item);
                // 出した身振りと表情の名前だけを残す（会話の本文はログに出さない決まり）。
                if (item.Data is AnimatedVoiceRequest shown)
                {
                    var faces = shown.AnimatedVoices.SelectMany(v => v.Faces).Select(f => f.Name).ToArray();
                    var anims = shown.AnimatedVoices.SelectMany(v => v.Animations).Select(NameOf).ToArray();
                    if (faces.Length + anims.Length > 0) Debug.Log($"[AvatarGestures] 表情: {(faces.Length > 0 ? string.Join("、", faces) : "-")}  身振り: {(anims.Length > 0 ? string.Join("、", anims) : "-")}");
                }
                // 項目の文は「 [anim:wave_hand]」のように先頭に空白があり、ToAnimatedVoiceRequest はその空白を空の声として足すので、
                // 声の文が空かで見る。
                if (item.Data is AnimatedVoiceRequest request && request.AnimatedVoices.All(v => v.Voices.All(voice => string.IsNullOrWhiteSpace(voice.Text))))
                {
                    request.StartIdlingOnEnd = false;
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
