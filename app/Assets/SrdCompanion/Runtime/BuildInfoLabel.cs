using UnityEngine;

namespace SrdCompanion
{
    // どのビルドが動いているかを実機で見分けるため、画面の下に小さく版とビルド番号を出す。
    // アバターを読めなかったときは、その理由もここに出す。
    public sealed class BuildInfoLabel : MonoBehaviour
    {
        [SerializeField] string text;
        string error;
        GUIStyle style;

        // Sentry のログで、どのビルドのどの端末から届いたかを最初の 1 行で分かるようにする。
        void Awake()
        {
            Debug.Log($"[App] start {text} / {SystemInfo.operatingSystem} / {SystemInfo.deviceModel}");
        }

        public void ShowError(string message)
        {
            error = message;
        }

        void OnGUI()
        {
            var unit = Mathf.Min(Screen.width, Screen.height);
            style ??= new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.LowerCenter,
                fontSize = Mathf.Max(18, unit / 36),
                wordWrap = true,
                normal = { textColor = new Color(1f, 1f, 1f, 0.7f) },
            };
            var margin = unit / 20f;
            var body = error == null ? text : $"{error}\n{text}";
            GUI.Label(new Rect(margin, 0, Screen.width - margin * 2, Screen.height - margin), body, style);
        }
    }
}
