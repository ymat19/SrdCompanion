using UnityEngine;

namespace SrdCompanion
{
    // 手に持つ小物（読書の本）を、手が持つ位置に着いてから大きさを広げて出し、手が離れる前に縮めて隠す。遷移の途中で見せると、
    // 手と前腕が本を突き抜ける。大きさを変えて出し入れするのは、VRSuya の Working の家具のクリップと同じ方式である。
    // クリップの曲線（m_LocalScale）にしないのは、クリップが、どこから入り、どこへ出るかを区別できないため。遷移の長さは遷移元で変わるので、
    // 決まった時刻に出すと、game から入るときに、残っている右手に本が重なる。同じ本を使う動作へ移るときにも、本が消えて空の両手が残る。
    // AvatarActivity（-8）が重みを決めたあとに読む。
    [DefaultExecutionOrder(-7)]
    public sealed class PropReveal : MonoBehaviour
    {
        [SerializeField] AvatarActivity activity;
        // AvatarProfile.Activity の splitProp と propGrowSec。
        [SerializeField] string prop;
        [SerializeField] float seconds;

        // 遷移の重みの合計は、浮動小数の誤差で 1 に届かないことがある。
        const float Full = 0.999f;

        Vector3 size;
        float shown;

        void Awake() => size = transform.localScale;

        // 家具のクリップが m_IsActive で表示したフレームから、大きさを 0 にしておく。
        void OnEnable() => Apply(0f);

        void LateUpdate()
        {
            var held = 0f;
            foreach (var (a, weight) in activity.Weights) if (a.splitProp == prop) held += weight;
            var leaving = activity.CurrentPhase == AvatarActivity.Phase.Outro && activity.Next.splitProp != prop;
            Apply(Mathf.MoveTowards(shown, held >= Full && !leaving ? 1f : 0f, Time.deltaTime / seconds));
        }

        void Apply(float value)
        {
            shown = value;
            transform.localScale = size * value;
        }
    }
}
