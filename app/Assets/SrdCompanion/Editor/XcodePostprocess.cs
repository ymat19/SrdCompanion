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
            // 配布の速さを取り、Debug 構成（-O0）でビルドする。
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

            // IL2CPP の C++ は DerivedData を残しても毎回すべて作り直される。CI が ccache を挟んだツールチェーンを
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

            // Swift のプラグイン（SrdSpeech.swift）は UnityFramework で組まれるので、その言語の版を決める。
            var project = new UnityEditor.iOS.Xcode.PBXProject();
            project.ReadFromFile(pbxPath);
            project.SetBuildProperty(project.GetUnityFrameworkTargetGuid(), "SWIFT_VERSION", "5.0");
            project.WriteToFile(pbxPath);
        }

        // 切り分けのためだけの処理（ビルド 329 が App Store Connect の処理で止まった件）。External Accessory の宣言を
        // 外したビルドが処理を通るかを見る。SRD プラグインは PostProcessBuild(1000) で無条件に宣言を足し、足さない設定を
        // 持たないので、その後で消す。切り分けが済んだら、このコミットごと戻す。
        [PostProcessBuild(1001)]
        public static void RemoveExternalAccessoryProtocols(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new UnityEditor.iOS.Xcode.PlistDocument();
            plist.ReadFromFile(plistPath);
            var removed = plist.root.values.Remove("UISupportedExternalAccessoryProtocols");
            plist.WriteToFile(plistPath);
            Debug.Log($"[XcodePostprocess] UISupportedExternalAccessoryProtocols を消した: {removed}");
        }
    }
}
#endif
