using UnityEngine;

namespace SrdCompanion
{
    // Sentry のログで、どのビルドのどの端末から届いたかを最初の 1 行で分かるようにする。
    public sealed class StartupLog : MonoBehaviour
    {
        [SerializeField] string buildInfo;

        void Awake()
        {
            Debug.Log($"[App] start {buildInfo} / {SystemInfo.operatingSystem} / {SystemInfo.deviceModel}");
        }
    }
}
