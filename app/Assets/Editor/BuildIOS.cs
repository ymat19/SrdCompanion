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

        public static void Build()
        {
            var buildNumber = Require("BUILD_NUMBER");
            var teamId = Require("IOS_TEAM_ID");
            var profileUuid = Require("IOS_PROFILE_UUID");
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
            PlayerSettings.iOS.appleDeveloperTeamID = teamId;
            PlayerSettings.iOS.iOSManualProvisioningProfileID = profileUuid;
            PlayerSettings.iOS.iOSManualProvisioningProfileType = ProvisioningProfileType.Distribution;
            // UniVRM 0.x と ChatdollKit が URP に対応していないため Built-in のまま固定する。
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;

            EnsureScene();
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
        }
#endif
    }
}
