using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // AIAvatar.Awake は、ModelController.Awake で入る ModelController.SpeechController を使う。同じ GameObject の
    // コンポーネントの Awake の順は、実行順を決めていなければ決まらない（Unity の文書）。ビルド 313 の iOS では
    // AIAvatar.Awake が先に走って落ち、ローカルの Linux では同じ並びでも落ちなかった。ChatdollKit の .cs と .meta は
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
    }
}
