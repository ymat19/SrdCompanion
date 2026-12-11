// 体の動きに使う非公開アセット（CI が非公開リポジトリから入れる）をビルドに結びつける。
// - Final IK（Assets/Plugins/RootMotion/FinalIK）があれば SRDC_FINALIK を定義する → Assets/MotionFinalIK が有効になる
// - Anime Girl Idle Animations の FBX から MotionLibrary を Assets/Resources/SrdcMotionLibrary.asset に作る
// どちらも無ければ何もしない（アプリは簡易の視線と手続き的な動きで動く）。
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SrdCompanion.Motion;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace SrdCompanion.Editor
{
    [InitializeOnLoad]
    public class MotionAssetsBuildStep : IPreprocessBuildWithReport
    {
        const string FinalIKDir = "Assets/Plugins/RootMotion/FinalIK";
        const string IdleDir = "Assets/AnimeGirlIdleAnimations/Animations";
        const string LibraryPath = "Assets/Resources/" + MotionLibrary.ResourceName + ".asset";
        const string Define = "SRDC_FINALIK";

        public int callbackOrder => -100;

        static MotionAssetsBuildStep() => SyncDefine();

        public void OnPreprocessBuild(BuildReport report)
        {
            SyncDefine();
            BuildLibrary();
        }

        static void SyncDefine()
        {
            bool want = Directory.Exists(FinalIKDir);
            foreach (var target in new[] { NamedBuildTarget.iOS, NamedBuildTarget.Standalone })
            {
                var defines = PlayerSettings.GetScriptingDefineSymbols(target).Split(';').Where(d => d.Length > 0).ToList();
                bool has = defines.Contains(Define);
                if (want == has) continue;
                if (want) defines.Add(Define); else defines.Remove(Define);
                PlayerSettings.SetScriptingDefineSymbols(target, string.Join(";", defines));
                Debug.Log($"MotionAssets: {(want ? "added" : "removed")} {Define} for {target.TargetName}");
            }
        }

        [MenuItem("SrdCompanion/Build Motion Library")]
        public static void BuildLibrary()
        {
            if (!Directory.Exists(IdleDir))
            {
                if (File.Exists(LibraryPath)) AssetDatabase.DeleteAsset(LibraryPath);
                Debug.Log("MotionAssets: Anime Girl Idle Animations が無いので MotionLibrary は作らない");
                return;
            }
            var entries = new List<MotionLibrary.Entry>();
            foreach (var guid in AssetDatabase.FindAssets("t:Model", new[] { IdleDir }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var importer = AssetImporter.GetAtPath(path) as ModelImporter;
                if (importer == null) continue;
                if (importer.animationType != ModelImporterAnimationType.Human)
                    Debug.LogWarning($"MotionAssets: {path} が Humanoid ではない（{importer.animationType}）");
                var clip = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>()
                    .FirstOrDefault(c => !c.name.StartsWith("__preview__"));
                if (clip != null) entries.Add(new MotionLibrary.Entry { key = Path.GetFileNameWithoutExtension(path), clip = clip });
            }
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath));
            var lib = AssetDatabase.LoadAssetAtPath<MotionLibrary>(LibraryPath);
            if (lib == null)
            {
                lib = ScriptableObject.CreateInstance<MotionLibrary>();
                AssetDatabase.CreateAsset(lib, LibraryPath);
            }
            lib.entries = entries.OrderBy(e => e.key).ToArray();
            EditorUtility.SetDirty(lib);
            AssetDatabase.SaveAssets();
            Debug.Log($"MotionAssets: MotionLibrary {entries.Count} clips: {string.Join(", ", entries.Select(e => e.key))}");
        }
    }
}
