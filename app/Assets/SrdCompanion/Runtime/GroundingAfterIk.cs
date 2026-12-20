using UnityEngine;

namespace SrdCompanion
{
    // 足の IK（Final IK の LimbIK。実行順 9997）を解いたあとに、AvatarGrounding の確認を呼ぶ（Item 87 の設計書 8.4 節）。
    [DefaultExecutionOrder(25000)]
    public sealed class GroundingAfterIk : MonoBehaviour
    {
        [SerializeField] AvatarGrounding grounding;

        void LateUpdate()
        {
            if (grounding != null) grounding.AfterIk();
        }
    }
}
