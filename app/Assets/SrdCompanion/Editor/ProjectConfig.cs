using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion.Editor
{
    // Player Settings をコードで当てる。ローカルに CI と同じバージョンの Unity がなく、Inspector では設定しないため。
    public static class ProjectConfig
    {
        public const string IconPath = "Assets/SrdCompanion/Icons/AppIcon.png";
        const string MarketingVersion = "0.1.0";
        const string MinimumIOS = "26.0";

        public static void Apply(string buildNumber, string bundleId, string teamId)
        {
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);

            PlayerSettings.companyName = "ymat19";
            PlayerSettings.productName = "SrdCompanion";
            PlayerSettings.bundleVersion = MarketingVersion;
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, bundleId);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.iOS, ScriptingImplementation.IL2CPP);
            PlayerSettings.iOS.buildNumber = buildNumber;
            PlayerSettings.iOS.targetOSVersionString = MinimumIOS;
            PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
            PlayerSettings.iOS.appleEnableAutomaticSigning = false;
            // エクスポートは署名の素材がない Linux で行うので、プロファイルは macOS 側の fastlane が
            // update_code_signing_settings で当てる。ここではチームと種類だけを決めておく。
            PlayerSettings.iOS.appleDeveloperTeamID = teamId;
            PlayerSettings.iOS.iOSManualProvisioningProfileType = ProvisioningProfileType.Distribution;
            // MVP の間は実行速度よりデプロイの速さを優先し、IL2CPP の C++ を減らす。
            PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.iOS, Il2CppCodeGeneration.OptimizeSize);
            // UniVRM 0.x と ChatdollKit が URP に対応していないため Built-in のまま固定する。
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;
            PlayerSettings.SplashScreen.show = false;
            // オフだと、リリースのビルドで FrameTimingManager の値が 0 になる（FrameRateLog）。
            PlayerSettings.enableFrameTimingStats = true;
            // ChatdollKit がマイクとカメラの API を参照しているので、用途の文言がないと審査で弾かれる。
            PlayerSettings.iOS.microphoneUsageDescription = "話しかけた声を文字にして、会話に使います。";
            PlayerSettings.iOS.cameraUsageDescription = "カメラに映ったものを会話に使います。";
            // 自宅の LAN のバックエンドへ http でつなぐ。Unity のこの設定は全ての宛先に http を許すが、
            // iOS の ATS で .local などのローカルネットワークだけに絞る（XcodePostprocess）。
            PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
            Debug.Log($"[ProjectConfig] insecureHttpOption={PlayerSettings.insecureHttpOption}");

            SetIcon();
            PrepareForRecording();
            IncludeVrmShaders();
            ConfigureSpatialRealityDisplay();
        }

        // Sony の SRD プラグインの設定の資産は、Sony の Setup の手順のとおり Project Settings の Spatial Reality Display の
        // 画面で作り、コミットしてある（app/Assets/SRDisplayUnityPlugin/Resources/）。ここでは値を検査するだけにする。
        // ELF-MN1 がつながっていない端末（USB-C を持たない iPhone 14 Plus など）でも、同じビルドが端末の画面だけで
        // 動くよう、「Run with SRDisplayManager disabled」でなければならない（既定はエラーを出して終わる）。
        static void ConfigureSpatialRealityDisplay()
        {
            var found = AssetDatabase.FindAssets("t:" + nameof(SRD.Utils.SRDProjectSettings));
            if (found.Length != 1)
                throw new InvalidOperationException($"SRD プラグインの設定の資産が {found.Length} 個ある（1 個のはず）");
            var path = AssetDatabase.GUIDToAssetPath(found[0]);
            var settings = AssetDatabase.LoadAssetAtPath<SRD.Utils.SRDProjectSettings>(path);
            if (settings.RunWithoutSpatialRealityDisplay
                || settings.BehaviorWhenNoSRDisplay != SRD.Utils.SRDProjectSettings.BehaviorOptionWhenNoSRDisplay.RunWithDisabled)
                throw new InvalidOperationException($"{path} の値が違う: RunWithoutSpatialRealityDisplay={settings.RunWithoutSpatialRealityDisplay} "
                    + $"BehaviorWhenNoSRDisplay={settings.BehaviorWhenNoSRDisplay}");
            Debug.Log($"[ProjectConfig] SRD: {path} BehaviorWhenNoSRDisplay={settings.BehaviorWhenNoSRDisplay}");

            // Sony の ELF-MN1 の Unity の Setup の手順（Custom Background Behaviors で External accessory communication）。
            PlayerSettings.iOS.appInBackgroundBehavior = iOSAppInBackgroundBehavior.Custom;
            PlayerSettings.iOS.backgroundModes |= iOSBackgroundMode.ExternalAccessoryCommunication;
            Debug.Log($"[ProjectConfig] iOS backgroundModes={PlayerSettings.iOS.backgroundModes}");
        }

        static void SetIcon()
        {
            var icon = AssetDatabase.LoadAssetAtPath<Texture2D>(IconPath)
                ?? throw new InvalidOperationException($"アイコン {IconPath} を読めない");
            PlayerSettings.SetIcons(NamedBuildTarget.Unknown, new[] { icon }, IconKind.Any);
            // 既定のアイコンだけでは App Store 用の 1024 の枠が埋まらず、TestFlight へのアップロードが
            // "Missing app icon" で弾かれたので、iOS の全種類の枠に明示的に設定する。
            foreach (var kind in PlayerSettings.GetSupportedIconKinds(NamedBuildTarget.iOS))
            {
                var icons = PlayerSettings.GetPlatformIcons(NamedBuildTarget.iOS, kind);
                foreach (var slot in icons)
                {
                    slot.SetTexture(icon);
                }
                PlayerSettings.SetPlatformIcons(NamedBuildTarget.iOS, kind, icons);
                Debug.Log($"[ProjectConfig] アイコンの枠 {kind}: {icons.Length} 個");
            }
        }

        // 声は Swift の AVAudioEngine が PlayAndRecord で録り（SrdSpeech.swift）、返事は Unity が鳴らす。Unity は
        // 起動時に自分の設定で音声のセッションを決め、既定は再生だけなので、Unity の側も録音つきの前提にそろえ、
        // PlayAndRecord で既定になる受話口ではなく、スピーカーから鳴らす。公開 API がないので SerializedObject で当てる。
        static void PrepareForRecording()
        {
            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
            foreach (var name in new[] { "Prepare IOS For Recording", "Force IOS Speakers When Recording" })
            {
                var property = settings.FindProperty(name)
                    ?? throw new InvalidOperationException($"Player Settings に {name} がない");
                property.boolValue = true;
                Debug.Log($"[ProjectConfig] {name} を有効にした");
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
        }

        // AvatarProfile の nearestLayerNodes、foldedOutline、facingNormals に使う。
        static readonly string[] AvatarShaderPaths = { "Assets/SrdCompanion/Avatars/NearestLayer.shader", "Assets/SrdCompanion/Avatars/FoldedOutline.shader", "Assets/SrdCompanion/Avatars/MToonFacing.shader" };

        // VRM を実行時に読み込むと、UniVRM はシェーダーを Shader.Find で探すので、ビルドに必ず含める。
        static void IncludeVrmShaders()
        {
            var shaders = AssetDatabase.FindAssets("t:Shader", new[] { "Packages/com.vrmc.gltf", "Packages/com.vrmc.univrm" })
                .Select(guid => AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid)))
                .Concat(AvatarShaderPaths.Select(path => AssetDatabase.LoadAssetAtPath<Shader>(path) ?? throw new InvalidOperationException($"{path} が無い")))
                .Where(s => s != null)
                .ToList();
            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset")[0]);
            var list = settings.FindProperty("m_AlwaysIncludedShaders");
            var existing = Enumerable.Range(0, list.arraySize).Select(i => list.GetArrayElementAtIndex(i).objectReferenceValue).ToList();
            foreach (var shader in shaders.Where(s => !existing.Contains(s)))
            {
                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = shader;
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[ProjectConfig] 常に含めるシェーダー: {string.Join(", ", shaders.Select(s => s.name))}");
        }
    }
}
