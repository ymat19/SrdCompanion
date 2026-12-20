#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEngine;

namespace SrdCompanion.Editor
{
    public static class XcodePostprocess
    {
        // 輸出規制の質問に答えないと、内部テスターにも配られないまま止まる。
        [PostProcessBuild(1)]
        public static void OnPostprocessBuild(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new UnityEditor.iOS.Xcode.PlistDocument();
            plist.ReadFromFile(plistPath);
            plist.root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
            plist.root.SetString("NSLocalNetworkUsageDescription", "自宅のネットワークにあるサーバーと会話のやり取りをします。");
            // http は自宅の LAN のバックエンドにだけ使うので、Unity が書いた ATS の設定を、ローカルネットワーク
            // だけを許す形に置き換える。
            var before = plist.root.values.TryGetValue("NSAppTransportSecurity", out var existing) && existing is UnityEditor.iOS.Xcode.PlistElementDict unityAts
                ? string.Join(", ", unityAts.values.Keys)
                : "none";
            var ats = plist.root.CreateDict("NSAppTransportSecurity");
            ats.SetBoolean("NSAllowsLocalNetworking", true);
            Debug.Log($"[XcodePostprocess] NSAppTransportSecurity: Unity が書いた鍵 [{before}] を NSAllowsLocalNetworking だけにした");
            plist.WriteToFile(plistPath);

            // Unity が縮小して書き出す 1024 のアイコンは透過チャンネルを持つことがあり、
            // App Store の審査に通らないので、透過なしの原本で置き換える。
            var iconSet = Path.Combine(path, "Unity-iPhone", "Images.xcassets", "AppIcon.appiconset");
            var contents = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(iconSet, "Contents.json")));
            var replaced = 0;
            foreach (var image in contents["images"])
            {
                var name = (string)image["filename"];
                if ((string)image["idiom"] != "ios-marketing" || string.IsNullOrEmpty(name)) continue;
                File.Copy(ProjectConfig.IconPath, Path.Combine(iconSet, name), true);
                Debug.Log($"[XcodePostprocess] {name} を透過なしのアイコンで置き換えた");
                replaced++;
            }
            Debug.Log($"[XcodePostprocess] ios-marketing のアイコン {replaced} 個を置き換えた");

            // IL2CPP の C++ は Xcode の Release 構成だと最適化つきでビルドされ、時間がかかる。MVP の間は実行速度より
            // デプロイの速さを取り、Debug 構成（-O0）でビルドする。
            // 構成は Xcode の実行スクリプトが $CONFIGURATION から決めるので、その行を書き換える。
            var pbxPath = Path.Combine(path, "Unity-iPhone.xcodeproj", "project.pbxproj");
            var pbx = File.ReadAllText(pbxPath);
            const string release = "IL2CPP_CONFIG=\\\"Release\\\"";
            if (!pbx.Contains(release))
            {
                Debug.LogError("[XcodePostprocess] Xcode の実行スクリプトに IL2CPP_CONFIG=\"Release\" が見つからない");
                EditorApplication.Exit(1);
            }
            pbx = pbx.Replace(release, "IL2CPP_CONFIG=\\\"Debug\\\"");
            Debug.Log("[XcodePostprocess] IL2CPP を Debug 構成でビルドするようにした");

            // IL2CPP の C++ は DerivedData を残しても毎回すべてリビルドされる。CI が ccache を挟んだツールチェーンを
            // IL2CPP_TOOLCHAIN_OVERRIDE で渡せるようにし、生成された C++ が変わらないファイルはコンパイルを省く。
            // 渡されなければ Unity のツールチェーンを使う。
            const string toolchain = "--tool-chain-path=\\\"$UNITY_TOOLCHAIN_DIR\\\"";
            if (!pbx.Contains(toolchain))
            {
                Debug.LogError("[XcodePostprocess] Xcode の実行スクリプトに --tool-chain-path が見つからない");
                EditorApplication.Exit(1);
            }
            pbx = pbx.Replace(toolchain, "--tool-chain-path=\\\"${IL2CPP_TOOLCHAIN_OVERRIDE:-$UNITY_TOOLCHAIN_DIR}\\\"");
            File.WriteAllText(pbxPath, pbx);
            Debug.Log("[XcodePostprocess] IL2CPP のツールチェーンを差し替えられるようにした");

            // Swift のプラグイン（SrdSpeech.swift）は UnityFramework で組まれるので、Swift のバージョン（SWIFT_VERSION）を決める。
            var project = new UnityEditor.iOS.Xcode.PBXProject();
            project.ReadFromFile(pbxPath);
            project.SetBuildProperty(project.GetUnityFrameworkTargetGuid(), "SWIFT_VERSION", "5.0");
            // SrdSpeech.swift が import するので、メインのアプリではなく UnityFramework にリンクする。
            var sherpaOnnx = project.AddRemotePackageReferenceAtVersion("https://github.com/k2-fsa/sherpa-onnx.git", "2.0.4");
            project.AddRemotePackageFrameworkToProject(project.GetUnityFrameworkTargetGuid(), "sherpa-onnx", sherpaOnnx, false);
            Debug.Log("[XcodePostprocess] UnityFramework に Swift Package の sherpa-onnx（2.0.4）をリンクした");
            // Item 36: SrdApm.mm が使う webrtc-audio-processing（AEC3）の xcframework。Unity のエクスポートは Linux で行い、xcframework は
            // macOS の ship ジョブがビルドして、エクスポートした Xcode プロジェクトの SrdApm/ に置く（.github/scripts/ios/webrtc-apm.sh）。
            // SPM の候補（yjking10/webrtc-audio-processing-xcframework）は、ビルドの手順が無く、upstream のソースから作られたかを
            // 検証できないので使わない。ヘッダーの検索パスは、Xcode が xcframework から足す分に頼らず、同じ場所を明示する。
            const string apmPath = "SrdApm/webrtc-audio-processing.xcframework";
            var unityFramework = project.GetUnityFrameworkTargetGuid();
            var apmFile = project.AddFile(apmPath, apmPath, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
            project.AddFileToBuildSection(unityFramework, project.GetFrameworksBuildPhaseByTarget(unityFramework), apmFile);
            project.AddBuildProperty(unityFramework, "HEADER_SEARCH_PATHS", "$(SRCROOT)/" + apmPath + "/ios-arm64/Headers");
            Debug.Log("[XcodePostprocess] UnityFramework に webrtc-audio-processing の xcframework（" + apmPath + "）をリンクした");
            project.WriteToFile(pbxPath);
        }
    }
}
#endif
