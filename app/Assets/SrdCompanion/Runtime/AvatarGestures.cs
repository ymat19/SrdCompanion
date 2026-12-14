using System.Linq;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // AnimatorBuilder がビルド時に作った状態を、ChatdollKit の ModelController に名前で登録する。返答のタグ
    // [anim:名前] は、ここで登録した名前だけが動く（ModelController.ToAnimatedVoiceRequest）。普段の待機は
    // ModelController.AddIdleAnimation で回す。AvatarBootstrap.AvatarReady から受ける。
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

            modelController.RegisterAnimation("idle", new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, 0, Duration(motions[0])));
            modelController.AddIdleAnimation("idle", Duration(motions[0]));
            foreach (var motion in settings.idleMixes)
            {
                modelController.RegisterAnimation(motion.name, new ChatdollKit.Model.Animation(AnimatorBuilderNames.ParameterName, settings.BaseParamOf(motion), Duration(motion)));
                modelController.AddIdleAnimation(motion.name, Duration(motion));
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
            Debug.Log($"[AvatarGestures] 登録した身振り: {string.Join("、", settings.gestures.Select(g => g.name))}");
        }
    }

    // AnimatorBuilder（Editor のアセンブリ）と同じ名前を、実行時のアセンブリから使う。
    public static class AnimatorBuilderNames
    {
        public const string ParameterName = "BaseParam";
        public const string AdditiveLayerName = "Additive Layer";
    }
}
