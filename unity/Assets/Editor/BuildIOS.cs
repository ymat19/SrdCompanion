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
        const string AvatarPath = "Assets/Avatar/avatar.vrm";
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
        /// アバターの VRM（CI が非公開リポジトリから Assets/Avatar に置く）を、UniVRM のエディタ用インポーターで URP の素材として取り込む。
        /// アプリはこれをシーンから参照して置くので、素材・シェーダー・テクスチャは普通のアセットとしてビルドに入る。
        /// </summary>
        static GameObject EnsureAvatar()
        {
            var importer = AssetImporter.GetAtPath(AvatarPath) as UniVRM10.VrmScriptedImporter;
            if (importer == null) throw new BuildFailedException($"アバターの VRM が無い: {AvatarPath}");
            if (!importer.MigrateToVrm1 || importer.RenderPipeline != UniGLTF.ImporterRenderPipelineTypes.UniversalRenderPipeline)
            {
                importer.MigrateToVrm1 = true;
                importer.RenderPipeline = UniGLTF.ImporterRenderPipelineTypes.UniversalRenderPipeline;
                importer.SaveAndReimport();
            }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPath);
            if (prefab == null || prefab.GetComponent<UniVRM10.Vrm10Instance>() == null)
                throw new BuildFailedException($"アバターを VRM として取り込めない: {AvatarPath}");
            Debug.Log($"avatar: {AvatarPath} -> {prefab.name}");
            return prefab;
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
            var avatar = EnsureAvatar(); // URP を設定した後に取り込む
            EnsureSrdSettings();
            EnsureScene(avatar);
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

        static void EnsureScene(GameObject avatar)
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
            // アバターはシーンから参照する（素材・シェーダー・テクスチャがビルドの依存として入る）
            var opened = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var companion = opened.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<CompanionApp>(true)).FirstOrDefault();
            if (companion == null) throw new BuildFailedException($"{ScenePath} に CompanionApp が無い");
            companion.avatarPrefab = avatar;
            EditorUtility.SetDirty(companion);
            EditorSceneManager.SaveScene(opened);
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
