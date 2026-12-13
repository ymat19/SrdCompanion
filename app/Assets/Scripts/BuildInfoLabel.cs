using UnityEngine;

namespace SrdCompanion
{
    // 起動したことを実機で見分けるための表示。段 1 で VRM のシーンができたら外す。
    public sealed class BuildInfoLabel : MonoBehaviour
    {
        string text;
        GUIStyle style;

        // シーンに置かずに出すのは、段 0 のシーンを CI が生成していて手で編集しないため。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject(nameof(BuildInfoLabel));
            DontDestroyOnLoad(go);
            go.AddComponent<BuildInfoLabel>();
        }

        void Awake()
        {
            var info = Resources.Load<TextAsset>("BuildInfo");
            var detail = info != null ? info.text.Trim() : $"Version {Application.version}";
            text = $"{Application.productName}\n{detail}";
        }

        void OnGUI()
        {
            style ??= new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = Mathf.Max(24, Mathf.Min(Screen.width, Screen.height) / 14),
                wordWrap = true,
                normal = { textColor = Color.white },
            };
            GUI.Label(new Rect(0, 0, Screen.width, Screen.height), text, style);
        }
    }
}
