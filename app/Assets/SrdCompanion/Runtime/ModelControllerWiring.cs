using ChatdollKit;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // AIAvatar.Awake は、ModelController.Awake で入る ModelController.SpeechController を使う。同じ GameObject の
    // コンポーネントの Awake の順は、実行順を決めていなければ決まらない（Unity の文書）。ビルド 313 の iOS では
    // AIAvatar.Awake が先に走って落ち、手元の Linux では同じ並びでも落ちなかった。ChatdollKit の .cs と .meta は
    // 変えない（実行順を .meta に書くこともしない）ので、ほかより先に Awake するこのコンポーネントで、
    // ModelController.Awake と同じものを先に入れておく。
    [DefaultExecutionOrder(-1000)]
    public sealed class ModelControllerWiring : MonoBehaviour
    {
        void Awake()
        {
            var modelController = GetComponent<ModelController>();
            modelController.SpeechController = GetComponent<SpeechController>();
            modelController.FaceController = GetComponent<FaceController>();
        }

        // すべての Awake の後で、AIAvatar.Awake がどこまで進んだかを 1 行で出す。AIAvatar.Awake は序盤で OnSayStart、
        // 中盤で SpeechListener、終盤で SpeechSynthesizerFunc を入れるので、途中で落ちると後ろが no になる。
        void Start()
        {
            var aiAvatar = GetComponent<AIAvatar>();
            var speech = aiAvatar.ModelController != null ? aiAvatar.ModelController.SpeechController : null;
            var early = speech != null && speech.OnSayStart != null;
            var middle = aiAvatar.SpeechListener != null;
            var late = speech != null && speech.SpeechSynthesizerFunc != null;
            var line = $"[AIAvatar] awake {(early && middle && late ? "completed" : "INCOMPLETE")}: OnSayStart {Yes(early)}  SpeechListener {(middle ? aiAvatar.SpeechListener.GetType().Name : "no")}  SpeechSynthesizerFunc {Yes(late)}";
            if (early && middle && late) Debug.Log(line); else Debug.LogError(line);
        }

        static string Yes(bool value) => value ? "yes" : "no";
    }
}
