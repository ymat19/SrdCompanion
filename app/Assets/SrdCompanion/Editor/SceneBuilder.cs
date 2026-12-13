using System;
using ChatdollKit.Extension.VRM;
using ChatdollKit.Model;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // アプリのシーンをビルドのたびに組み立てる。シーンはコミットしない。
    // ChatdollKit のコンポーネント（AIAvatar、ModelController など）は、シーン上の 1 つの GameObject に並べ、
    // 非公開の SerializeField で設定する前提で書かれている。手元に CI と同じ版の Unity がなく Inspector で
    // 設定できないので、ここで SerializedObject を使う。
    public static class SceneBuilder
    {
        // CI がビルドのたびに作る物の置き場所。app/.gitignore で外す。
        public const string GeneratedDirectory = "Assets/Generated";
        const string ScenePath = GeneratedDirectory + "/Main.unity";
        const string JapaneseFontPath = "Assets/SrdCompanion/Fonts/NotoSansJP-Regular.otf";

        public static string Build(string avatarName, TextAsset profile, RuntimeAnimatorController controller, string buildInfo)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var camera = Camera.main;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.08f, 0.10f, 0.16f);
            var framing = camera.gameObject.AddComponent<CameraFraming>();

            var label = new GameObject(nameof(BuildInfoLabel)).AddComponent<BuildInfoLabel>();
            Set(label, ("text", buildInfo));
            var font = AssetDatabase.LoadAssetAtPath<Font>(JapaneseFontPath)
                ?? throw new InvalidOperationException($"日本語のフォント {JapaneseFontPath} を読めない");
            Set(new GameObject(nameof(TranscriptionView)).AddComponent<TranscriptionView>(), ("font", font));
            new GameObject(nameof(SentryFlushOnPause)).AddComponent<SentryFlushOnPause>();

            // ModelController は同じ GameObject にある IBlink・FaceController・IFaceExpressionProxy を Awake で探す。
            var avatar = new GameObject("AIAvatar");
            var modelController = avatar.AddComponent<ModelController>();
            avatar.AddComponent<FaceController>();
            avatar.AddComponent<VRMBlink>();
            avatar.AddComponent<VRMFaceExpressionProxy>();
            Set(avatar.AddComponent<AvatarBootstrap>(),
                ("avatarName", avatarName),
                ("profile", profile),
                ("animatorController", controller),
                ("modelController", modelController),
                ("framing", framing),
                ("buildInfo", label));

            if (!EditorSceneManager.SaveScene(scene, ScenePath))
            {
                throw new InvalidOperationException($"シーンを {ScenePath} に保存できない");
            }
            return ScenePath;
        }

        static void Set(UnityEngine.Object target, params (string name, object value)[] values)
        {
            var serialized = new SerializedObject(target);
            foreach (var (name, value) in values)
            {
                var property = serialized.FindProperty(name)
                    ?? throw new InvalidOperationException($"{target.GetType().Name} に {name} がない");
                switch (value)
                {
                    case string text:
                        property.stringValue = text;
                        break;
                    case UnityEngine.Object reference:
                        property.objectReferenceValue = reference;
                        break;
                    default:
                        throw new InvalidOperationException($"{name} の型 {value?.GetType().Name} は扱えない");
                }
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
