using System.Runtime.InteropServices;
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
#if UNITY_IOS && !UNITY_EDITOR
            // Item 42。ELF-MN1 の電源で自動起動したかを、実機のログで見分けるため（SrdLaunchReason.mm）。
            Debug.Log($"[App] 起動のきっかけ: {SrdLaunch_Reason()}");
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern string SrdLaunch_Reason();
#endif
    }
}
