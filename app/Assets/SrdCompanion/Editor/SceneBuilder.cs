using System;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.Extension.VRM;
using ChatdollKit.LLM;
using ChatdollKit.LLM.AIAvatarKit;
using ChatdollKit.Model;
using ChatdollKit.SpeechListener;
using ChatdollKit.SpeechSynthesizer;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using UniGLTF;
using VRM;
using uLipSync;

namespace SrdCompanion.Editor
{
    // アプリのシーンをビルドのたびに組み立てる。シーンはコミットしない。
    // ChatdollKit のコンポーネント（AIAvatar、ModelController など）は、シーン上の 1 つの GameObject に並べ、
    // 非公開の SerializeField で設定する前提で書かれている。Inspector では設定しないので、ここで SerializedObject を使う。
    public static class SceneBuilder
    {
        // CI がビルドのたびに作る物の置き場所。app/.gitignore で外す。
        public const string GeneratedDirectory = "Assets/Generated";
        const string ScenePath = GeneratedDirectory + "/Main.unity";
        const string JapaneseFontPath = "Assets/SrdCompanion/Fonts/NotoSansJP-Regular.otf";
        const string LipSyncProfilePath = "Packages/com.hecomi.ulipsync/Assets/Profiles/uLipSync-Profile-Sample-Female.asset";
        const string SrdManagerPrefabPath = "Packages/jp.co.sony.srd/Runtime/Prefabs/PortraitSRDisplayManager.prefab";

        public sealed class Settings
        {
            public string AvatarName;
            public TextAsset Profile;
            public RuntimeAnimatorController Controller;
            public string BuildInfo;
            public string BackendUrl;
            public string AppToken;
        }

        public static string Build(Settings settings)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var camera = Camera.main;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.08f, 0.10f, 0.16f);
            var framing = camera.gameObject.AddComponent<CameraFraming>();

            var label = new GameObject(nameof(BuildInfoLabel)).AddComponent<BuildInfoLabel>();
            Set(label, ("text", settings.BuildInfo));
            var font = AssetDatabase.LoadAssetAtPath<Font>(JapaneseFontPath)
                ?? throw new InvalidOperationException($"日本語のフォント {JapaneseFontPath} を読めない");
            var transcription = new GameObject(nameof(TranscriptionView)).AddComponent<TranscriptionView>();
            Set(new GameObject(nameof(StartupLog)).AddComponent<StartupLog>(), ("buildInfo", settings.BuildInfo));
            new GameObject(nameof(SentryFlushOnPause)).AddComponent<SentryFlushOnPause>();

            var canvas = new GameObject("Canvas", typeof(Canvas), typeof(CanvasScaler));
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            var userWindow = MessageWindow(canvas.transform, "UserMessageWindow", font, new Vector2(0.05f, 0.28f), new Vector2(0.95f, 0.37f));
            var characterWindow = MessageWindow(canvas.transform, "CharacterMessageWindow", font, new Vector2(0.05f, 0.13f), new Vector2(0.95f, 0.27f));
            // SimpleMessageWindow は autoHide のとき、文字を出し終えて PostGap 待つと、声の長さに関係なく自分で消える
            // （ビルド 325 では読み上げの途中で消えた）。返答の吹き出しは、AIAvatar が文ごとの声の終わり（OnSayEnd）で消す。
            Set(characterWindow, ("autoHide", false));

            // 並びは、本家 eb5ad8f の Extension/VRM/AIAvatarVRM.prefab（この repo には写していない）と同じく、AIAvatar、
            // ModelController、FaceController、SpeechController、DialogProcessor、LLMContentProcessor、マイク、AudioSource、
            // uLipSync、VRM の表情とまばたきの順にする。ただし Awake の順は並びでは決まらないので、
            // ModelControllerWiring がほかより先に ModelController の参照を入れる。
            var avatar = new GameObject("AIAvatar");
            avatar.AddComponent<ModelControllerWiring>();
            var aiAvatar = avatar.AddComponent<AIAvatar>();
            var modelController = avatar.AddComponent<ModelController>();
            avatar.AddComponent<FaceController>();
            var speechController = avatar.AddComponent<SpeechController>();
            var dialogProcessor = avatar.AddComponent<DialogProcessor>();
            var contentProcessor = avatar.AddComponent<LLMContentProcessor>();
            // マイクは Swift 側の AVAudioEngine が持つ。AIAvatar は IMicrophoneManager がないと Awake で落ちるので、
            // 何もしない DummyMicrophoneManager を置く。
            avatar.AddComponent<DummyMicrophoneManager>();
            var audioSource = avatar.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            Set(speechController, ("AudioSource", audioSource));
            AddLipSync(avatar);
            avatar.AddComponent<VRMFaceExpressionProxy>();
            avatar.AddComponent<VRMBlink>();

            Set(avatar.AddComponent<AIAvatarKitService>(),
                ("_IsEnabled", true),
                ("BaseUrl", settings.BackendUrl),
                ("ApiKey", settings.AppToken),
                ("User", "owner"));
            Set(avatar.AddComponent<AIAvatarKitSpeechSynthesizer>(),
                ("EndpointUrl", settings.BackendUrl + "/synthesize"),
                ("ApiKey", settings.AppToken),
                ("Language", "ja-JP"));
            var listener = avatar.AddComponent<SpeechAnalyzerListener>();
            Set(transcription, ("font", font), ("listener", listener));
            var bootstrap = avatar.AddComponent<AvatarBootstrap>();
            Set(bootstrap,
                ("avatarName", settings.AvatarName),
                ("profile", settings.Profile),
                ("modelController", modelController),
                ("animatorController", settings.Controller),
                ("buildInfo", label));
            var (srdManager, fit) = AddSpatialRealityDisplay(camera, settings);
            var lookAt = AddLookAt(camera, srdManager);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, framing.Frame);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, lookAt.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, fit.Fit);

            // 合図の言葉なしで、1 文字でも聞き取れたら会話を始める。アバターが話している間は認識を止める
            // （話している最中の割り込みは段 5-2）。
            Set(aiAvatar,
                ("ModelController", modelController),
                ("DialogProcessor", dialogProcessor),
                ("LLMContentProcessor", contentProcessor),
                ("UserMessageWindow", userWindow),
                ("CharacterMessageWindow", characterWindow),
                ("WakeLength", 1),
                ("MicrophoneMuteBy", (int)AIAvatar.MicrophoneMuteStrategy.StopListener));

            if (!EditorSceneManager.SaveScene(scene, ScenePath))
            {
                throw new InvalidOperationException($"シーンを {ScenePath} に保存できない");
            }
            return ScenePath;
        }

        // ELF-MN1 の表示は Sony の SRD プラグインの PortraitSRDisplayManager に任せる（同梱の Quickstart のとおり、プレハブを
        // そのまま置く）。接続はサンプルと同じく手で行うので IsAutoConnectEnabled を切り、つながるまでは無効にしておく
        // （SrdDisplaySwitch）。アバターの大きさと位置は、読み込まれたときに SrdViewSpaceFit が View Space に合わせる。
        static (SRD.Core.PortraitSRDManager, SrdViewSpaceFit) AddSpatialRealityDisplay(Camera camera, Settings settings)
        {
            var srdPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefabPath)
                ?? throw new InvalidOperationException($"SRD プラグインのプレハブ {SrdManagerPrefabPath} を読めない");
            var srdManager = ((GameObject)PrefabUtility.InstantiatePrefab(srdPrefab)).GetComponent<SRD.Core.PortraitSRDManager>();
            Set(srdManager, ("IsAutoConnectEnabled", false));
            srdManager.gameObject.SetActive(false);
            Set(new GameObject(nameof(SrdDisplaySwitch)).AddComponent<SrdDisplaySwitch>(),
                ("manager", srdManager),
                ("screenCamera", camera));
            var fit = new GameObject(nameof(SrdViewSpaceFit)).AddComponent<SrdViewSpaceFit>();
            Set(fit, ("manager", srdManager), ("extent", MeasureAvatar(settings)));
            return (srdManager, fit);
        }

        // ELF-MN1 に合わせるアバターの範囲を、ビルドのたびに、そのビルドの VRM で数える。実行時と同じく UniVRM の
        // VrmUtility で読み、アバターごとの設定（ツノと羽を隠す）を当ててから、SrdViewSpaceFit.MeasureAnimation で数える。
        static Bounds MeasureAvatar(Settings settings)
        {
            var path = $"Assets/StreamingAssets/Avatars/{settings.AvatarName}.vrm";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var bytes = System.IO.File.ReadAllBytes(path);
            // ImmediateCaller では、読み込みは待たずに終わる。
            var instance = VrmUtility.LoadBytesAsync(path, bytes, new ImmediateCaller()).GetAwaiter().GetResult();
            try
            {
                instance.GetComponent<Animator>().runtimeAnimatorController = settings.Controller;
                instance.ShowMeshes();
                AvatarProfile.Parse(settings.Profile.text).Apply(instance.gameObject);
                var extent = SrdViewSpaceFit.MeasureAnimation(instance.gameObject);
                Debug.Log($"[SRD] アバターの範囲を数えた（ビルド時、{watch.ElapsedMilliseconds} ms）: {settings.AvatarName} {extent.size:F3} m");
                return extent;
            }
            finally
            {
                instance.Dispose();
            }
        }

        // 視線と上半身の向きは AvatarLookAt（Final IK の LookAtIK）が決め、VRMLookAtHead の Target も入れる。
        static AvatarLookAt AddLookAt(Camera camera, SRD.Core.PortraitSRDManager srdManager)
        {
            var lookAt = new GameObject(nameof(AvatarLookAt)).AddComponent<AvatarLookAt>();
            Set(lookAt, ("screenCamera", camera), ("srdManager", srdManager));
            return lookAt;
        }

        // uLipSyncHelper.ConfigureViseme は、実行時には口の形と BlendShape の対応だけを作り、uLipSync 本体と
        // そのイベントのつなぎは Editor でしか作らない（#if UNITY_EDITOR）。同じものをここで作っておく。
        static void AddLipSync(GameObject avatar)
        {
            var profile = AssetDatabase.LoadAssetAtPath<Profile>(LipSyncProfilePath)
                ?? throw new InvalidOperationException($"uLipSync のプロファイル {LipSyncProfilePath} を読めない");
            var lipSync = avatar.AddComponent<uLipSync.uLipSync>();
            lipSync.profile = profile;
            var blendShape = avatar.AddComponent<uLipSyncBlendShape>();
            UnityEventTools.AddPersistentListener(lipSync.onLipSyncUpdate, blendShape.OnLipSyncUpdate);
            avatar.AddComponent<VRMuLipSyncHelper>();
        }

        static SimpleMessageWindow MessageWindow(Transform canvas, string name, Font font, Vector2 anchorMin, Vector2 anchorMax)
        {
            var window = new GameObject(name, typeof(RectTransform), typeof(Image));
            window.transform.SetParent(canvas, false);
            Stretch((RectTransform)window.transform, anchorMin, anchorMax, Vector2.zero);
            window.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.55f);

            var label = new GameObject("Text", typeof(RectTransform), typeof(Text));
            label.transform.SetParent(window.transform, false);
            Stretch((RectTransform)label.transform, Vector2.zero, Vector2.one, new Vector2(32f, 16f));
            var text = label.GetComponent<Text>();
            text.font = font;
            text.fontSize = 44;
            text.color = Color.white;
            text.alignment = TextAnchor.MiddleCenter;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;

            var messageWindow = window.AddComponent<SimpleMessageWindow>();
            Set(messageWindow, ("messageText", text));
            window.SetActive(false);
            return messageWindow;
        }

        static void Stretch(RectTransform rect, Vector2 anchorMin, Vector2 anchorMax, Vector2 padding)
        {
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = padding;
            rect.offsetMax = -padding;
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
                    case bool flag:
                        property.boolValue = flag;
                        break;
                    case int number:
                        property.intValue = number;
                        break;
                    case Bounds bounds:
                        property.boundsValue = bounds;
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
