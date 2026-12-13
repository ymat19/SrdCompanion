using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion.Editor
{
    // CI から -executeMethod SrdCompanion.Editor.BuildIOS.Build で呼ぶ。
    public static class BuildIOS
    {
        const string BundleId = "com.ymat19.srdcompanion";
        const string ProductName = "SrdCompanion";
        const string MarketingVersion = "0.1.0";
        const string MinimumIOS = "26.0";
        const string ScenePath = "Assets/Scenes/Main.unity";
        const string IconPath = "Assets/Icons/AppIcon.png";
        const string TeamId = "GQS8X89U4M";

        public static void Build()
        {
            var buildNumber = Require("BUILD_NUMBER");
            var outputDir = Require("XCODE_PROJECT_DIR");
            var commit = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local";

            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);

            PlayerSettings.companyName = "ymat19";
            PlayerSettings.productName = ProductName;
            PlayerSettings.bundleVersion = MarketingVersion;
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, BundleId);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.iOS, ScriptingImplementation.IL2CPP);
            PlayerSettings.iOS.buildNumber = buildNumber;
            PlayerSettings.iOS.targetOSVersionString = MinimumIOS;
            PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
            PlayerSettings.iOS.appleEnableAutomaticSigning = false;
            // 書き出しは署名の素材がない Linux で行うので、プロファイルは macOS 側の fastlane が
            // update_code_signing_settings で当てる。ここではチームと種類だけを決めておく。
            PlayerSettings.iOS.appleDeveloperTeamID = TeamId;
            PlayerSettings.iOS.iOSManualProvisioningProfileType = ProvisioningProfileType.Distribution;
            // MVP の間は実行速度より配布の速さを優先し、IL2CPP の C++ を減らす。
            PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.iOS, Il2CppCodeGeneration.OptimizeSize);
            // UniVRM 0.x と ChatdollKit が URP に対応していないため Built-in のまま固定する。
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;

            EnsureScene();
            SetIcon();
            WriteBuildInfo($"Version {MarketingVersion} ({buildNumber})\n{(commit.Length > 7 ? commit.Substring(0, 7) : commit)}");
            AssetDatabase.SaveAssets();

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = outputDir,
                target = BuildTarget.iOS,
                options = BuildOptions.None,
            });
            Debug.Log($"[BuildIOS] result={report.summary.result} size={report.summary.totalSize} errors={report.summary.totalErrors}");
            if (report.summary.result != BuildResult.Succeeded)
            {
                EditorApplication.Exit(1);
            }
        }

        static void EnsureScene()
        {
            if (!File.Exists(ScenePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ScenePath)!);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                var camera = Camera.main;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(0.08f, 0.10f, 0.16f);
                EditorSceneManager.SaveScene(scene, ScenePath);
            }
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        }

        static void SetIcon()
        {
            var icon = AssetDatabase.LoadAssetAtPath<Texture2D>(IconPath);
            if (icon == null)
            {
                Debug.LogError($"[BuildIOS] アイコン {IconPath} を読めない");
                EditorApplication.Exit(1);
            }
            PlayerSettings.SetIcons(NamedBuildTarget.Unknown, new[] { icon }, IconKind.Any);
            // 既定のアイコンだけでは App Store 用の 1024 の枠が埋まらず、TestFlight への送信が
            // "Missing app icon" で弾かれたので、iOS の全種類の枠に明示的に入れる。
            foreach (var kind in PlayerSettings.GetSupportedIconKinds(NamedBuildTarget.iOS))
            {
                var icons = PlayerSettings.GetPlatformIcons(NamedBuildTarget.iOS, kind);
                foreach (var slot in icons)
                {
                    slot.SetTexture(icon);
                }
                PlayerSettings.SetPlatformIcons(NamedBuildTarget.iOS, kind, icons);
                Debug.Log($"[BuildIOS] アイコンの枠 {kind}: {icons.Length} 個");
            }
        }

        static void WriteBuildInfo(string text)
        {
            Directory.CreateDirectory("Assets/Resources");
            File.WriteAllText("Assets/Resources/BuildInfo.txt", text + "\n");
            AssetDatabase.ImportAsset("Assets/Resources/BuildInfo.txt", ImportAssetOptions.ForceUpdate);
        }

        static string Require(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(value))
            {
                Debug.LogError($"[BuildIOS] 環境変数 {name} が空");
                EditorApplication.Exit(1);
            }
            return value;
        }

#if UNITY_IOS
        // 輸出規制の質問に答えないと、内部テスターにも配られないまま止まる。
        [PostProcessBuild(1)]
        public static void OnPostprocessBuild(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new UnityEditor.iOS.Xcode.PlistDocument();
            plist.ReadFromFile(plistPath);
            plist.root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
            plist.WriteToFile(plistPath);

            // Unity が縮小して書き出す 1024 のアイコンは透過チャンネルを持つことがあり、
            // App Store の審査に通らないので、透過なしの原本で置き換える。
            var iconSet = Path.Combine(path, "Unity-iPhone", "Images.xcassets", "AppIcon.appiconset");
            var contents = File.ReadAllText(Path.Combine(iconSet, "Contents.json"));
            var replaced = 0;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         contents, "\"filename\"\\s*:\\s*\"([^\"]+)\"[^}]*\"idiom\"\\s*:\\s*\"ios-marketing\"|\"idiom\"\\s*:\\s*\"ios-marketing\"[^}]*\"filename\"\\s*:\\s*\"([^\"]+)\""))
            {
                var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                File.Copy(IconPath, Path.Combine(iconSet, name), true);
                Debug.Log($"[BuildIOS] {name} を透過なしのアイコンで置き換えた");
                replaced++;
            }
            Debug.Log($"[BuildIOS] ios-marketing のアイコン {replaced} 個を置き換えた");

            // IL2CPP の C++ は Xcode の Release 構成だと最適化つきでビルドされ、実測 88 秒かかる。
            // Debug 構成（-O0）なら 51 秒で済むので、MVP の間は実行速度より配布の速さを取る。
            // 構成は Xcode の実行スクリプトが $CONFIGURATION から決めるので、その行を書き換える。
            var pbxPath = Path.Combine(path, "Unity-iPhone.xcodeproj", "project.pbxproj");
            var pbx = File.ReadAllText(pbxPath);
            const string release = "IL2CPP_CONFIG=\\\"Release\\\"";
            if (!pbx.Contains(release))
            {
                Debug.LogError("[BuildIOS] Xcode の実行スクリプトに IL2CPP_CONFIG=\"Release\" が見つからない");
                EditorApplication.Exit(1);
            }
            File.WriteAllText(pbxPath, pbx.Replace(release, "IL2CPP_CONFIG=\\\"Debug\\\""));
            Debug.Log("[BuildIOS] IL2CPP を Debug 構成でビルドするようにした");
        }
#endif
    }
}
