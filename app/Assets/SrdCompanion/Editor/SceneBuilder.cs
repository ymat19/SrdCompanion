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
        const string LipSyncProfilePath = "Packages/com.hecomi.ulipsync/Assets/Profiles/uLipSync-Profile-Sample-Female.asset";
        const string SrdManagerPrefabPath = "Packages/jp.co.sony.srd/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        const string SkyboxPath = "Assets/FarlandSkies/Skyboxes/CloudyCrown_04_Sunset/CloudyCrown_Sunset.mat";
        // ELF-MN1 の中の部屋の壁紙。CI が素材リポジトリの room/wallpaper/ から 1 枚だけ写す（assets.txt）。
        const string WallpaperDirectory = "Assets/Room/Wallpaper";
        // 奥の壁の幅に並べる壁紙の枚数。品質ゲートの合格の条件 5（水玉の直径が頭の幅の 1/4〜1/3、1 面に横 6〜8 個）に
        // 合わせ、横に 7 個にする。いまの壁紙は 1 枚の横に水玉が 6 個ある。実在の壁紙のリピート（水玉で約 23cm）に
        // 合わせると、ELF-MN1 の小さなパネルでは柄が細かすぎて見えない。壁紙を替えたら、その柄の 1 枚の個数で数え直す。
        const float WallpaperTilesAcross = 7f / 6f;
        // Poly Haven の Laminate Floor 02（CC0、https://polyhaven.com/a/laminate_floor_02）。実寸は Poly Haven の API の
        // dimensions の 1700 mm。
        const string FloorTexturePath = "Assets/SrdCompanion/Room/laminate_floor_02_diff_1k.jpg";
        const float FloorTextureSize = 1.7f;
        const string RoomLayer = "Room";
        const string RoomFloorLayer = "RoomFloor";
        // 品質ゲートのレビュー（room-gate1）が示した範囲から、REALITY のルームの壁と見比べて選んだ値。
        // Spot Angle と強さは、room-gate2 の指定（Intensity 0.6〜0.8、環境光 #C8C0C4 前後、Angle 90）では奥の壁が上から
        // 下まで白く飛んだ（画素の値 255）。見る人の位置からは奥の壁の上端と下端までの距離が 1.1 倍しか違わず、距離の
        // 減衰では上下の差が付かないので、円の縁の減衰が壁の下端にかかる 30 度にし、白く飛ばない強さを測って選んだ。
        const float SpotAngle = 30f;
        const float SpotIntensity = 0.3f;
        const float SunShadowStrength = 0.4f;
        const int AnisoLevel = 16;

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
            var listener = avatar.AddComponent<SpeechAnalyzerListener>();
            var (screen, userWindow, characterWindow) = AddScreen(settings, camera, aiAvatar, listener);
            Set(avatar.AddComponent<ReportingSpeechSynthesizer>(),
                ("EndpointUrl", settings.BackendUrl + "/synthesize"),
                ("ApiKey", settings.AppToken),
                ("Language", "ja-JP"),
                ("screen", screen));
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

            // 合図の言葉なしで、1 文字でも聞き取れたら会話を始める。アバターが話している間は認識を止める
            // （話している最中の割り込みはフェーズ 5-2）。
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
                ("room", AddRoom(srdManager)),
                ("wallpaperTilesAcross", WallpaperTilesAcross),
                ("floorTextureSize", FloorTextureSize));
            return (srdManager, srdSwitch, fit);
        }

        // ELF-MN1 の中の部屋。View Space の箱の奥と左右の壁と床を、Unity の Quad で、マネージャーの Presence の子に置く
        // （大きさと位置は SrdViewSpaceFit が箱から決める）。マネージャーはつないでいる間だけ有効なので、部屋も ELF-MN1 の
        // 側にだけ出る。
        // 光は、シーンの既定の Directional Light が奥から手前へ当たるので、壁はそのままでは影の側になり暗く沈む。
        // 壁だけを Room のレイヤーに置き、既定のライトを Y 軸で 180 度回した複製（見る人の側から当たる。既定のシーンの
        // カメラとライトの関係と同じ）を、そのレイヤーにだけ当てる。床は既定のライトのままで、アバターの足元の影を受ける。
        // アバター（MToon）にはどちらも当て方を変えない。
        static Transform AddRoom(SRD.Core.PortraitSRDManager srdManager)
        {
            var wallLayer = RequireLayer(RoomLayer);
            var floorLayer = RequireLayer(RoomFloorLayer);
            var wallpaperGuids = AssetDatabase.FindAssets("t:Texture2D", new[] { WallpaperDirectory });
            if (wallpaperGuids.Length != 1) throw new InvalidOperationException($"{WallpaperDirectory} の壁紙が 1 枚ではない（{wallpaperGuids.Length} 枚）");
            var wallpaperPath = AssetDatabase.GUIDToAssetPath(wallpaperGuids[0]);
            // 壁紙は素材リポジトリから .meta なしで写すので、取り込みの設定をここで当てる。浅い角度で見る左右の壁の
            // 水玉がモアレになるので、ミップマップとトライリニアと異方性フィルタリングを効かせる（品質ゲートの R4）。
            var importer = (TextureImporter)AssetImporter.GetAtPath(wallpaperPath);
            importer.mipmapEnabled = true;
            importer.filterMode = FilterMode.Trilinear;
            importer.anisoLevel = AnisoLevel;
            importer.SaveAndReimport();
            var wall = RoomMaterial(AssetDatabase.LoadAssetAtPath<Texture2D>(wallpaperPath));
            AssetDatabase.CreateAsset(wall, GeneratedDirectory + "/RoomWall.mat");
            var floor = RoomMaterial(AssetDatabase.LoadAssetAtPath<Texture2D>(FloorTexturePath)
                ?? throw new InvalidOperationException($"床のテクスチャ {FloorTexturePath} を読めない"));
            AssetDatabase.CreateAsset(floor, GeneratedDirectory + "/RoomFloor.mat");

            var room = new GameObject("Room").transform;
            // Presence は接続のときに作られる（SRDManagerBase の初期化が、マネージャーの子の Presence を探し、無ければ作る）ので、
            // ビルドのときは Presence のプロパティが空で、プレハブの子の Presence を名前で取る。
            room.SetParent(srdManager.transform.Find("Presence") ?? throw new InvalidOperationException("SRD のプレハブに Presence がない"), false);
            foreach (var (name, material, faceLayer) in new[] { ("Back", wall, wallLayer), ("Left", wall, wallLayer), ("Right", wall, wallLayer), ("Floor", floor, floorLayer) })
            {
                var face = GameObject.CreatePrimitive(PrimitiveType.Quad);
                UnityEngine.Object.DestroyImmediate(face.GetComponent<Collider>());
                face.name = name;
                face.layer = faceLayer;
                face.transform.SetParent(room, false);
                var renderer = face.GetComponent<Renderer>();
                renderer.sharedMaterial = material;
                // 環境光は既定の Skybox の青で、白地が青灰に沈む（R3）。シーンの環境光を変えるとアバター（MToon）の
                // 見え方も変わるので、部屋の面だけに、Renderer の CustomProvided の光のプローブで暖かい白を渡す。
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
            }

            // 部屋の光は、アバターに当てない（アバター（MToon）の見え方を変えない）。シーンの既定のライト（sun）は奥の低い
            // 角度から当たり、壁は影の側で暗く沈むので、壁から外す。見る人の側からの平行光は、左右の壁にはほとんど
            // 当たらず、奥の壁だけが白く飛んだ。壁の明るさは環境光（SrdViewSpaceFit）で決め、上下の差だけをスポットで付ける。
            var sun = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None).Single(l => l.type == LightType.Directional);
            sun.cullingMask &= ~(1 << wallLayer);
            // 床の影を淡くする（R1。レビューの範囲 0.3〜0.45 から）。仰角は変えない（アバターの MToon の陰の向きが変わる）。
            // Strength はアバターが受ける影も薄くするが、トゥーンの陰は変わらないことを、前後の比較で確認した。
            sun.shadowStrength = SunShadowStrength;
            // 床は sun のまま照らし、アバターの足元の影を受ける。影を落とすライトは、Built-in では Culling Mask に影を
            // 落とす側（アバター）も入れる必要があり、仰角を上げた影だけのライトを足すとアバターが白く飛んだ（R1）。
            // 壁と床: 見る人の位置から奥の壁へ向けたスポットで、壁の上を明るく下を少し暗く、床の手前を明るくする（R2）。
            // 位置と届く距離は SrdViewSpaceFit が箱から決める。
            var spot = new GameObject("Spot").AddComponent<Light>();
            spot.transform.SetParent(room, false);
            spot.type = LightType.Spot;
            spot.spotAngle = SpotAngle;
            spot.color = sun.color;
            spot.intensity = SpotIntensity;
            spot.shadows = LightShadows.None;
            spot.renderMode = LightRenderMode.ForcePixel;
            spot.cullingMask = (1 << wallLayer) | (1 << floorLayer);
            return room;
        }

        static int RequireLayer(string name)
        {
            var layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : throw new InvalidOperationException($"レイヤー {name} が ProjectSettings/TagManager.asset にない");
        }

        // 鏡面の照り返しが白く乗って柄の彩度が落ちるので、Smoothness を 0 にする（R3）。
        static Material RoomMaterial(Texture2D texture)
        {
            var material = new Material(Shader.Find("Standard")) { mainTexture = texture };
            material.SetFloat("_Glossiness", 0f);
            material.SetFloat("_Metallic", 0f);
            return material;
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
        static (CompanionScreen, ScreenMessageWindow, ScreenMessageWindow) AddScreen(Settings settings, Camera camera, AIAvatar aiAvatar, SpeechAnalyzerListener listener)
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
                ("listener", listener),
                ("avatarDisplayName", settings.AvatarName),
                ("buildInfo", settings.BuildInfo));
            var userWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(userWindow, ("screen", screen), ("isUser", true));
            var characterWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(characterWindow, ("screen", screen), ("isUser", false));
            return (screen, userWindow, characterWindow);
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
                    default:
                        throw new InvalidOperationException($"{name} の型 {value?.GetType().Name} は扱えない");
                }
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
