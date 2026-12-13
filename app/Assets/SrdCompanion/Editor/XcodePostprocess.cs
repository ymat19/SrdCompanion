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
                File.Copy(ProjectConfig.IconPath, Path.Combine(iconSet, name), true);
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
            pbx = pbx.Replace(release, "IL2CPP_CONFIG=\\\"Debug\\\"");
            Debug.Log("[BuildIOS] IL2CPP を Debug 構成でビルドするようにした");

            // IL2CPP の C++ は DerivedData を残しても毎回すべて作り直される（実測 288 項目）。
            // CI が ccache を挟んだツールチェーンを IL2CPP_TOOLCHAIN_OVERRIDE で渡せるようにし、
            // 生成された C++ が変わらないファイルはコンパイルを省く。未設定なら従来どおり。
            const string toolchain = "--tool-chain-path=\\\"$UNITY_TOOLCHAIN_DIR\\\"";
            if (!pbx.Contains(toolchain))
            {
                Debug.LogError("[BuildIOS] Xcode の実行スクリプトに --tool-chain-path が見つからない");
                EditorApplication.Exit(1);
            }
            pbx = pbx.Replace(toolchain, "--tool-chain-path=\\\"${IL2CPP_TOOLCHAIN_OVERRIDE:-$UNITY_TOOLCHAIN_DIR}\\\"");
            File.WriteAllText(pbxPath, pbx);
            Debug.Log("[BuildIOS] IL2CPP のツールチェーンを差し替えられるようにした");

            // Swift のプラグイン（SrdSpeech.swift）は UnityFramework で組まれるので、その言語の版を決める。
            var project = new UnityEditor.iOS.Xcode.PBXProject();
            project.ReadFromFile(pbxPath);
            project.SetBuildProperty(project.GetUnityFrameworkTargetGuid(), "SWIFT_VERSION", "5.0");
            project.WriteToFile(pbxPath);
        }
    }
}
#endif
