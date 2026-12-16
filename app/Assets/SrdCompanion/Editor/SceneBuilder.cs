using System;
using System.Linq;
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
using UnityEngine.UIElements;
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
        const string ThemePath = "Assets/SrdCompanion/UI/CompanionTheme.tss";
        const string VoicesPath = "Assets/SrdCompanion/Voices.json";
        const string VoiceSamplesDirectory = "Assets/VoiceSamples";
        const string LipSyncProfilePath = "Packages/com.hecomi.ulipsync/Assets/Profiles/uLipSync-Profile-Sample-Female.asset";
        const string SrdManagerPrefabPath = "Packages/jp.co.sony.srd/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        const string SkyboxPath = "Assets/FarlandSkies/Skyboxes/CloudyCrown_04_Sunset/CloudyCrown_Sunset.mat";
        // ELF-MN1 の中の部屋（奥と左右の壁、床、スポット）。面のレイヤー、マテリアル、スポットと部屋の光の値は Prefab が持つ
        // （値の理由は docs/architecture.md の部屋の行）。
        const string RoomPrefabPath = "Assets/SrdCompanion/Room/Room.prefab";
        const string RoomLayer = "Room";
        const float SunShadowStrength = 0.4f;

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
            // iPhone・iPad の画面のカメラにだけ、Skybox コンポーネントで空を付ける。RenderSettings.skybox に入れると、
            // ELF-MN1 の SRD のカメラ（Clear Flags が Skybox）の後ろまで変わる。
            camera.gameObject.AddComponent<Skybox>().material = Sky();
            camera.clearFlags = CameraClearFlags.Skybox;
            var framing = camera.gameObject.AddComponent<CameraFraming>();

            Set(new GameObject(nameof(StartupLog)).AddComponent<StartupLog>(), ("buildInfo", settings.BuildInfo));
            new GameObject(nameof(SentryFlushOnPause)).AddComponent<SentryFlushOnPause>();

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
            // マイクは Swift 側の AVAudioEngine が録り、SrdMicrophone が IMicrophoneProvider として MicrophoneManager に渡す。
            // サンプルレートは、Swift が変換する値にそろえる（AIAvatarKitStreamSpeechListener が送る 16000Hz）。
            Set(avatar.AddComponent<MicrophoneManager>(), ("SampleRate", SrdMicrophone.SampleRate));
            var microphone = avatar.AddComponent<SrdMicrophone>();
            var audioSource = avatar.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            Set(speechController, ("AudioSource", audioSource));
            AddLipSync(avatar);
            avatar.AddComponent<VRMFaceExpressionProxy>();
            avatar.AddComponent<VRMBlink>();
            avatar.AddComponent<FaceBlendShapeSum>();

            Set(avatar.AddComponent<AIAvatarKitService>(),
                ("_IsEnabled", true),
                ("BaseUrl", settings.BackendUrl),
                ("ApiKey", settings.AppToken),
                ("User", "owner"));
            avatar.AddComponent<ConversationContextStore>();
            // 話の終わりの判断と音声認識は、バックエンドの AIAvatarKit（/ws/stt）が行う。
            var listener = avatar.AddComponent<AIAvatarKitStreamSpeechListener>();
            Set(listener,
                // 接続は ListenerSession が始める。
                ("AutoStart", false),
                ("WebSocketUrl", WebSocketUrl(settings.BackendUrl) + "/ws/stt"),
                ("ApiKey", settings.AppToken));
            Set(avatar.AddComponent<ListenerSession>(),
                ("listener", listener), ("microphone", microphone), ("dialogProcessor", dialogProcessor));
            var (screen, userWindow, characterWindow) = AddScreen(settings, camera, aiAvatar, microphone, listener);
            var synthesizer = avatar.AddComponent<ReportingSpeechSynthesizer>();
            Set(synthesizer,
                ("EndpointUrl", settings.BackendUrl + "/synthesize"),
                ("ApiKey", settings.AppToken),
                ("Language", "ja-JP"),
                ("screen", screen));
            var voices = AssetDatabase.LoadAssetAtPath<TextAsset>(VoicesPath)
                ?? throw new InvalidOperationException($"声の一覧 {VoicesPath} を読めない");
            Set(screen,
                ("synthesizer", synthesizer),
                ("voices", voices),
                ("voiceSamples", VoiceSamples(voices)));
            var bootstrap = avatar.AddComponent<AvatarBootstrap>();
            Set(bootstrap,
                ("avatarName", settings.AvatarName),
                ("profile", settings.Profile),
                ("modelController", modelController),
                ("animatorController", settings.Controller),
                ("screen", screen));
            var (srdManager, srdSwitch, fit) = AddSpatialRealityDisplay(camera, settings);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, screen.OnDisplayConnectionChanged);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, fit.OnDisplayConnectionChanged);
            var lookAt = AddLookAt(camera, srdManager, settings);
            var gestures = avatar.AddComponent<AvatarGestures>();
            Set(gestures, ("profile", settings.Profile), ("modelController", modelController), ("dialogProcessor", dialogProcessor));
            var (lengths, loops) = AnimatorBuilder.Measure(AvatarProfile.Parse(settings.Profile.text));
            var serializedGestures = new SerializedObject(gestures);
            var lengthsProperty = serializedGestures.FindProperty("lengths");
            var loopsProperty = serializedGestures.FindProperty("loops");
            lengthsProperty.arraySize = lengths.Length;
            loopsProperty.arraySize = loops.Length;
            for (var i = 0; i < lengths.Length; i++)
            {
                lengthsProperty.GetArrayElementAtIndex(i).floatValue = lengths[i];
                loopsProperty.GetArrayElementAtIndex(i).boolValue = loops[i];
            }
            serializedGestures.ApplyModifiedPropertiesWithoutUndo();
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, gestures.Register);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, framing.Frame);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, lookAt.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, fit.Fit);

            // 合図の言葉なしで、1 文字でも聞き取れたら会話を始める。アバターが話している間は、AIAvatar には Listener も
            // MicrophoneManager も止めさせず（None）、ListenerSession と SrdMicrophone が音声を渡さない。StopListener に
            // しない理由は ListenerSession に書いた。Mute にしないのは、MicrophoneManager がミュートの間は読む位置を進めず、
            // 解除したときに、ループの AudioClip に残った最大 1 秒の古い音声（返答の末尾）を送るため
            // （MicrophoneManager.GetAmplitudeData）。
            Set(aiAvatar,
                ("ModelController", modelController),
                ("DialogProcessor", dialogProcessor),
                ("LLMContentProcessor", contentProcessor),
                ("UserMessageWindow", userWindow),
                ("CharacterMessageWindow", characterWindow),
                ("WakeLength", 1),
                ("MicrophoneMuteBy", (int)AIAvatar.MicrophoneMuteStrategy.None));

            if (!EditorSceneManager.SaveScene(scene, ScenePath))
            {
                throw new InvalidOperationException($"シーンを {ScenePath} に保存できない");
            }
            return ScenePath;
        }

        // 写したマテリアルはそのままにし、複製の Skybox/6 Sided の Exposure だけを変えて、ビルドのたびに作る物の置き場所に置く。
        // Exposure は、パステル調の cotomo-1 の地の明るさ（中央値 241）に、空のいちばん明るいチャンネル（青、中央値 149）を
        // 合わせる比（App Store の製品ページのスクリーンショットと、Exposure 1 で撮った画面で測った）。
        static Material Sky()
        {
            var source = AssetDatabase.LoadAssetAtPath<Material>(SkyboxPath)
                ?? throw new InvalidOperationException($"Skybox のマテリアル {SkyboxPath} を読めない");
            var sky = new Material(source);
            sky.SetFloat("_Exposure", 241f / 149f);
            AssetDatabase.CreateAsset(sky, GeneratedDirectory + "/Skybox.mat");
            return sky;
        }

        // ELF-MN1 の表示は Sony の SRD プラグインの PortraitSRDisplayManager に任せる（同梱の Quickstart のとおり、プレハブを
        // そのまま置く）。接続はサンプルと同じく手で行うので IsAutoConnectEnabled を切り、つながるまでは無効にしておく
        // （SrdDisplaySwitch）。アバターの大きさと位置は、読み込まれたときに SrdViewSpaceFit が View Space に合わせる。
        static (SRD.Core.PortraitSRDManager, SrdDisplaySwitch, SrdViewSpaceFit) AddSpatialRealityDisplay(Camera camera, Settings settings)
        {
            var srdPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefabPath)
                ?? throw new InvalidOperationException($"SRD プラグインのプレハブ {SrdManagerPrefabPath} を読めない");
            var srdManager = ((GameObject)PrefabUtility.InstantiatePrefab(srdPrefab)).GetComponent<SRD.Core.PortraitSRDManager>();
            // Sony のプレハブの 3 つのカメラには URP の UniversalAdditionalCameraData が付いている。このプロジェクトは
            // Built-in RP で URP を入れていないので、そのスクリプトが欠け、起動のたびに「referenced script is missing」が出た。
            // Built-in では読まれないコンポーネントなので、パッケージの中のプレハブは変えず、置いたインスタンスから外す。
            foreach (var cam in srdManager.GetComponentsInChildren<Camera>(true).Where(c => c.name is "WatcherCamera" or "LeftEyeCamera" or "RightEyeCamera"))
            {
                var removed = GameObjectUtility.RemoveMonoBehavioursWithMissingScript(cam.gameObject);
                Debug.Log($"[SceneBuilder] {cam.name} から欠けたスクリプトを {removed} 個外した");
            }
            Set(srdManager, ("IsAutoConnectEnabled", false));
            srdManager.gameObject.SetActive(false);
            var srdSwitch = new GameObject(nameof(SrdDisplaySwitch)).AddComponent<SrdDisplaySwitch>();
            Set(srdSwitch,
                ("manager", srdManager),
                ("screenCamera", camera));
            var fit = new GameObject(nameof(SrdViewSpaceFit)).AddComponent<SrdViewSpaceFit>();
            Set(fit,
                ("manager", srdManager),
                ("extent", MeasureAvatar(settings)),
                ("room", AddRoom(srdManager)));
            return (srdManager, srdSwitch, fit);
        }

        // ELF-MN1 の中の部屋（Room.prefab）を、マネージャーの Presence の子に置く（大きさと位置は SrdViewSpaceFit が箱から
        // 決める）。マネージャーはつないでいる間だけ有効なので、部屋も ELF-MN1 の側にだけ出る。
        static RoomFaces AddRoom(SRD.Core.PortraitSRDManager srdManager)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(RoomPrefabPath)
                ?? throw new InvalidOperationException($"部屋のプレハブ {RoomPrefabPath} を読めない");
            // Presence は接続のときに作られる（SRDManagerBase の初期化が、マネージャーの子の Presence を探し、無ければ作る）ので、
            // ビルドのときは Presence のプロパティが空で、プレハブの子の Presence を名前で取る。
            var presence = srdManager.transform.Find("Presence") ?? throw new InvalidOperationException("SRD のプレハブに Presence がない");
            var room = ((GameObject)PrefabUtility.InstantiatePrefab(prefab, presence)).GetComponent<RoomFaces>()
                ?? throw new InvalidOperationException($"部屋のプレハブ {RoomPrefabPath} の根に RoomFaces がない");
            // 壁紙は CI が素材リポジトリから .meta ごと写す。.meta が無いか guid が違うと、マテリアルの参照が切れたままビルドが
            // 進むので、ここで止める。
            foreach (var face in room.GetComponentsInChildren<Renderer>(true))
                if (face.sharedMaterial == null || face.sharedMaterial.mainTexture == null)
                    throw new InvalidOperationException($"部屋の面 {face.name} のマテリアル {face.sharedMaterial?.name ?? "（無し）"} にテクスチャが無い（壁紙の .meta が写されていないか、guid が違う）");

            // 部屋の光は、アバターに当てない（アバター（MToon）の見え方を変えない）。シーンの既定のライト（sun）は奥の低い
            // 角度から当たり、壁は影の側で暗く沈むので、壁から外す。見る人の側からの平行光は、左右の壁にはほとんど
            // 当たらず、奥の壁だけが白く飛んだ。壁の明るさは環境光（RoomFaces）で決め、上下の差だけをスポットで付ける。
            var wallLayer = LayerMask.NameToLayer(RoomLayer);
            if (wallLayer < 0) throw new InvalidOperationException($"レイヤー {RoomLayer} が ProjectSettings/TagManager.asset にない");
            var sun = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None).Single(l => l.type == LightType.Directional);
            sun.cullingMask &= ~(1 << wallLayer);
            // 床の影を淡くする（R1。レビューの範囲 0.3〜0.45 から）。仰角は変えない（アバターの MToon の陰の向きが変わる）。
            // Strength はアバターが受ける影も薄くするが、トゥーンの陰は変わらないことを、前後の比較で確認した。
            sun.shadowStrength = SunShadowStrength;
            return room;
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
                var profile = AvatarProfile.Parse(settings.Profile.text);
                profile.Apply(instance.gameObject);
                var extent = SrdViewSpaceFit.MeasureAnimation(instance.gameObject);
                // 返答のタグで出す表情（エモートの記号は頭の横に出る）も、身振りの全部の姿勢で数えに入れる。記号ごとに
                // 別の頂点なので、全部を同時に 100 にして 1 周で数える。
                if (profile.faces.Length > 0)
                {
                    profile.SetFaceMorphs(instance.gameObject, 100f);
                    var withFaces = SrdViewSpaceFit.MeasureAnimation(instance.gameObject, "（表情つき）");
                    Debug.Log($"[SRD] 表情をすべて出したときの範囲: {withFaces.size:F3} m（最小 {withFaces.min:F3}、最大 {withFaces.max:F3}）、出さないとき {extent.size:F3} m（最小 {extent.min:F3}、最大 {extent.max:F3}）");
                    extent.Encapsulate(withFaces);
                }
                Debug.Log($"[SRD] アバターの範囲を数えた（ビルド時、{watch.ElapsedMilliseconds} ms）: {settings.AvatarName} {extent.size:F3} m");
                return extent;
            }
            finally
            {
                instance.Dispose();
            }
        }

        // 視線と上半身の向きは AvatarLookAt（Final IK の LookAtIK）が決め、VRMLookAtHead の Target も入れる。
        static AvatarLookAt AddLookAt(Camera camera, SRD.Core.PortraitSRDManager srdManager, Settings settings)
        {
            var lookAt = new GameObject(nameof(AvatarLookAt)).AddComponent<AvatarLookAt>();
            Set(lookAt, ("screenCamera", camera), ("srdManager", srdManager), ("profile", settings.Profile));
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

        // iPad と iPhone の画面は UI Toolkit の UIDocument に、Unity 公式の App UI で描く。PanelSettings のテーマは
        // App UI の既定（App UI.tss）に同梱の日本語の書体を当てたもの（CompanionTheme.tss）、大きさの扱いは
        // App UI のサンプル（UI Kit）の PanelSettings と同じ値にする（Reference DPI は、App UI が端末の値に直す）。
        static (CompanionScreen, ScreenMessageWindow, ScreenMessageWindow) AddScreen(Settings settings, Camera camera, AIAvatar aiAvatar, SrdMicrophone microphone, AIAvatarKitStreamSpeechListener listener)
        {
            var theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(ThemePath)
                ?? throw new InvalidOperationException($"画面のテーマ {ThemePath} を読めない");
            var panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelSettings.themeStyleSheet = theme;
            panelSettings.scaleMode = PanelScaleMode.ConstantPhysicalSize;
            panelSettings.referenceDpi = 127.5f;
            panelSettings.fallbackDpi = 96f;
            AssetDatabase.CreateAsset(panelSettings, GeneratedDirectory + "/PanelSettings.asset");

            var screenObject = new GameObject(nameof(CompanionScreen));
            var document = screenObject.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            var screen = screenObject.AddComponent<CompanionScreen>();
            Set(screen,
                ("document", document),
                ("screenCamera", camera),
                ("aiAvatar", aiAvatar),
                ("microphone", microphone),
                ("speechListener", listener),
                ("avatarDisplayName", settings.AvatarName),
                ("buildInfo", settings.BuildInfo));
            var userWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(userWindow, ("screen", screen), ("isUser", true));
            var characterWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(characterWindow, ("screen", screen), ("isUser", false));
            return (screen, userWindow, characterWindow);
        }

        [Serializable]
        sealed class VoiceSampleList
        {
            public VoiceSample[] voices;
        }

        [Serializable]
        sealed class VoiceSample
        {
            public string sample;
        }

        // 素材リポジトリから写した試し聞きの音声を、Voices.json の sample の名前で読む。実行時は音声が無い声を合成に落とすので、
        // 写し損ねても動いてしまい気づけない。1 つでも無ければビルドを止める。
        static AudioClip[] VoiceSamples(TextAsset voices)
        {
            var names = JsonUtility.FromJson<VoiceSampleList>(voices.text).voices.Select(v => v.sample).ToArray();
            var clips = names.Select(n => AssetDatabase.LoadAssetAtPath<AudioClip>($"{VoiceSamplesDirectory}/{n}")).ToArray();
            var missing = names.Where((n, i) => clips[i] == null).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"試し聞きの音声 {string.Join("、", missing)} が {VoiceSamplesDirectory} に無い（.github/scripts/ios/assets.txt の行か、素材リポジトリの voices/ のファイルの名前が Voices.json の sample とずれていないかを見る）");
            Debug.Log($"[SceneBuilder] 試し聞きの音声 {clips.Length} 個");
            return clips;
        }

        // BACKEND_URL（http か https）を、同じホストの WebSocket の URL にする。
        static string WebSocketUrl(string backendUrl)
        {
            if (backendUrl.StartsWith("https://")) return "wss://" + backendUrl.Substring("https://".Length);
            if (backendUrl.StartsWith("http://")) return "ws://" + backendUrl.Substring("http://".Length);
            throw new InvalidOperationException($"BACKEND_URL が http か https で始まらない: {backendUrl}");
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
                    case float number:
                        property.floatValue = number;
                        break;
                    case Bounds bounds:
                        property.boundsValue = bounds;
                        break;
                    case UnityEngine.Object reference:
                        property.objectReferenceValue = reference;
                        break;
                    case UnityEngine.Object[] references:
                        property.arraySize = references.Length;
                        for (var i = 0; i < references.Length; i++) property.GetArrayElementAtIndex(i).objectReferenceValue = references[i];
                        break;
                    default:
                        throw new InvalidOperationException($"{name} の型 {value?.GetType().Name} は扱えない");
                }
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
