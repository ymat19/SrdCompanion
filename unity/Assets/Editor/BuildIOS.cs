// CI から呼ぶ iOS ビルド（-executeMethod SrdCompanion.Editor.BuildIOS.Build）。
// プロジェクト設定・URP・シーンをここで整えるので、Unity エディタで手作業の設定は要らない。
// 環境変数: BUILD_OUTPUT（Xcode プロジェクトの出力先）、BUILD_NUMBER、APP_VERSION、APPLE_TEAM_ID
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif

namespace SrdCompanion.Editor
{
    public static class BuildIOS
    {
        public const string BundleId = "com.ymat19.srdcompanion";
        const string ScenePath = "Assets/Scenes/Main.unity";
        const string UrpAssetPath = "Assets/Settings/URP.asset";
        const string SrdManagerPrefab = "Assets/SRDisplayUnityPlugin/Runtime/Prefabs/PortraitSRDisplayManager.prefab";

        static string Env(string name, string fallback) =>
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)) ? fallback : Environment.GetEnvironmentVariable(name);

        [MenuItem("SrdCompanion/Configure Project")]
        /// <summary>
        /// 入力なしで接続するための既定値を Resources/SrdcDefaults.json に書く（CI の環境変数から。リポジトリには入れない）。
        /// SRDC_BACKEND_URLS はカンマ区切りの候補、SRDC_SHARED_TOKEN は共有トークン。
        /// </summary>
        static void WriteConnectionDefaults()
        {
            var urls = Env("SRDC_BACKEND_URLS", "");
            var token = Env("SRDC_SHARED_TOKEN", "");
            const string path = "Assets/Resources/SrdcDefaults.json";
            if (string.IsNullOrEmpty(urls) && string.IsNullOrEmpty(token)) return;
            System.IO.Directory.CreateDirectory("Assets/Resources");
            var list = new System.Collections.Generic.List<string>();
            foreach (var u in urls.Split(','))
                if (!string.IsNullOrWhiteSpace(u)) list.Add("\"" + u.Trim().Replace("\"", "") + "\"");
            var json = "{\"backendUrls\":[" + string.Join(",", list) + "],\"sharedToken\":\"" + token.Replace("\"", "") + "\"}";
            System.IO.File.WriteAllText(path, json);
            AssetDatabase.ImportAsset(path);
            Debug.Log($"connection defaults: {list.Count} url(s), token {(string.IsNullOrEmpty(token) ? "none" : "set")}");
        }

        /// <summary>
        /// VRM は実行時に読み込むので、その素材のシェーダーはビルド時にはどの素材からも参照されず、Unity のストリップで落ちる。
        /// 実行時に使う UniVRM の素材生成器（URP 用）が持つ全インポーターのシェーダーを Always Included Shaders に入れ、
        /// 全バリアントを含める（どの VRM のどのキーワードの組み合わせでも描ける）。名前は書かず、生成器そのものから取る。
        /// </summary>
        static void IncludeRuntimeShaders()
        {
            var generator = UniVRM10.Vrm10MaterialDescriptorGeneratorUtility.GetValidVrm10MaterialDescriptorGenerator();
            var shaders = generator.GetType().GetProperties()
                .Select(p => p.GetValue(generator))
                .Where(importer => importer != null)
                .Select(importer => importer.GetType().GetProperty("Shader")?.GetValue(importer) as Shader)
                .Where(shader => shader != null)
                .Distinct()
                .ToList();
            if (shaders.Count == 0) throw new BuildFailedException("VRM の素材生成器からシェーダーが取れない");
            var settings = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset");
            var so = new SerializedObject(settings);
            var list = so.FindProperty("m_AlwaysIncludedShaders");
            foreach (var shader in shaders)
            {
                bool present = false;
                for (int i = 0; i < list.arraySize; i++)
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue == shader) present = true;
                if (present) continue;
                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = shader;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
            Debug.Log($"runtime VRM shaders ({generator.GetType().Name}): " + string.Join(", ", shaders.Select(s => s.name)));
        }

        public static void Configure()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS)
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);

            PlayerSettings.companyName = "ymat19";
            PlayerSettings.productName = "SrdCompanion";
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, BundleId);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.iOS, ScriptingImplementation.IL2CPP);
            PlayerSettings.bundleVersion = Env("APP_VERSION", "0.1.0");
            PlayerSettings.iOS.buildNumber = Env("BUILD_NUMBER", "1");
            // SpeechAnalyzer は iOS 26 から
            PlayerSettings.iOS.targetOSVersionString = "26.0";
            PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
            PlayerSettings.iOS.appleEnableAutomaticSigning = true;
            PlayerSettings.iOS.appleDeveloperTeamID = Env("APPLE_TEAM_ID", "GQS8X89U4M");
            PlayerSettings.iOS.microphoneUsageDescription = "話しかけた声を聞き取るためにマイクを使います。";
            PlayerSettings.iOS.allowHTTPDownload = true; // LAN 内のバックエンドは http
            // 起動時の Unity ロゴは出さない（Unity 6 は Personal でも消せる）
            PlayerSettings.SplashScreen.show = false;
            PlayerSettings.SplashScreen.showUnityLogo = false;
            WriteConnectionDefaults();
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.Portrait;
            PlayerSettings.SetGraphicsAPIs(BuildTarget.iOS, new[] { GraphicsDeviceType.Metal });
            PlayerSettings.colorSpace = ColorSpace.Linear;

            EnsureUrp();
            IncludeRuntimeShaders(); // URP を設定した後（生成器は今のレンダーパイプラインで決まる）
            EnsureSrdSettings();
            EnsureScene();
            AssetDatabase.SaveAssets();
        }

        static void EnsureUrp()
        {
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(UrpAssetPath);
            if (asset == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UrpAssetPath));
                var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(renderer, "Assets/Settings/URP_Renderer.asset");
                asset = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(asset, UrpAssetPath);
            }
            GraphicsSettings.defaultRenderPipeline = asset;
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = asset;
            }
        }

        /// <summary>ELF-MN1 がないときも終了せず、端末の画面で動かす</summary>
        static void EnsureSrdSettings()
        {
            const string path = "Assets/Resources/SRDProjectSettings.asset";
            var settings = AssetDatabase.LoadAssetAtPath<SRD.Utils.SRDProjectSettings>(path);
            if (settings == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                settings = ScriptableObject.CreateInstance<SRD.Utils.SRDProjectSettings>();
                settings.MultiDisplayMode = SRD.Utils.SRDProjectSettings.MultiSRDMode.SingleDisplay;
                settings.NumberOfDisplays = 1;
                settings.PositionChangeTime = 3f;
                AssetDatabase.CreateAsset(settings, path);
            }
            settings.RunWithoutSpatialRealityDisplay = false;
            settings.BehaviorWhenNoSRDisplay = SRD.Utils.SRDProjectSettings.BehaviorOptionWhenNoSRDisplay.RunWithDisabled;
            EditorUtility.SetDirty(settings);
        }

        static void EnsureScene()
        {
            if (!File.Exists(ScenePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefab);
                if (prefab == null) throw new BuildFailedException($"Sony プラグインがない: {SrdManagerPrefab}");
                var manager = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);

                var light = new GameObject("Directional Light").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(30, 160, 0);

                var appObject = new GameObject("CompanionApp");
                var srd = manager.GetComponent<SRD.Core.PortraitSRDManager>();
                srd.IsAutoConnectEnabled = false;
                var display = appObject.AddComponent<DisplayModeController>();
                display.srdManager = srd;
                var voice = appObject.AddComponent<VoiceSession>();
                var app = appObject.AddComponent<CompanionApp>();
                app.voice = voice;
                app.srdManager = srd;
                app.displayMode = display;

                EditorSceneManager.SaveScene(scene, ScenePath);
            }
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        }

        /// <summary>CI の入口</summary>
        public static void Build()
        {
            Configure();
            var output = Env("BUILD_OUTPUT", "Build/iOS");
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = output,
                target = BuildTarget.iOS,
                options = BuildOptions.None,
            });
            var s = report.summary;
            Debug.Log($"Build {s.result}: {s.totalErrors} errors, {s.totalSize} bytes, {s.totalTime}");
            if (s.result != BuildResult.Succeeded)
            {
                foreach (var m in report.steps.SelectMany(st => st.messages).Where(m => m.type == LogType.Error || m.type == LogType.Exception))
                    Debug.LogError(m.content);
                EditorApplication.Exit(1);
            }
            EditorApplication.Exit(0);
        }

#if UNITY_IOS
        [PostProcessBuild(2000)]
        public static void PostProcess(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            var root = plist.root;
            root.SetString("NSSpeechRecognitionUsageDescription", "話しかけた声を端末の中で文字にするために音声認識を使います。");
            root.SetString("NSLocalNetworkUsageDescription", "同じネットワークにあるバックエンドに接続します。");
            root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
            var ats = root.values.ContainsKey("NSAppTransportSecurity") ? root["NSAppTransportSecurity"].AsDict() : root.CreateDict("NSAppTransportSecurity");
            ats.SetBoolean("NSAllowsLocalNetworking", true);
            // ELF-MN1 との通信（External accessory communication）
            var modes = root.values.ContainsKey("UIBackgroundModes") ? root["UIBackgroundModes"].AsArray() : root.CreateArray("UIBackgroundModes");
            if (!modes.values.Any(v => v.AsString() == "external-accessory")) modes.AddString("external-accessory");
            plist.WriteToFile(plistPath);

            // Swift プラグインのため
            var projPath = PBXProject.GetPBXProjectPath(path);
            var proj = new PBXProject();
            proj.ReadFromFile(projPath);
            var framework = proj.GetUnityFrameworkTargetGuid();
            proj.SetBuildProperty(framework, "SWIFT_VERSION", "5.0");
            proj.AddFrameworkToProject(framework, "Speech.framework", false);
            proj.AddFrameworkToProject(framework, "AVFAudio.framework", false);
            proj.SetBuildProperty(proj.GetUnityMainTargetGuid(), "ALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES", "YES");
            proj.WriteToFile(projPath);
        }
#endif
    }
}
