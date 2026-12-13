using UnityEngine;

namespace SrdCompanion
{
    // どのビルドが動いているかを実機で見分けるため、画面の下に小さく版とビルド番号を出す。
    // アバターを読めなかったときは、その理由もここに出す。
    public sealed class BuildInfoLabel : MonoBehaviour
    {
        static BuildInfoLabel instance;
        string text;
        string error;
        GUIStyle style;

        // シーンに置かずに出すのは、シーンを CI が生成していて手で編集しないため。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject(nameof(BuildInfoLabel));
            DontDestroyOnLoad(go);
            instance = go.AddComponent<BuildInfoLabel>();
        }

        public static void ShowError(string message)
        {
            if (instance != null)
            {
                instance.error = message;
            }
        }

        void Awake()
        {
            var info = Resources.Load<TextAsset>("BuildInfo");
            var detail = info != null ? info.text.Trim().Replace("\n", "  ") : $"Version {Application.version}";
            text = $"{Application.productName}  {detail}";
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
