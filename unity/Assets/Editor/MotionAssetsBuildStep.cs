// 体の動きに使う非公開アセット（CI が非公開リポジトリから入れる）をビルドに結びつける。
// - Final IK は ci/import-motion-assets.sh が Assets/csc.rsp で SRDC_FINALIK を定義する → Assets/MotionFinalIK が有効になる。
//   Final IK があるのに有効になっていなければビルドを止める
// - Anime Girl Idle Animations の FBX と Assets/Motions の .vrma（UniVRM のインポーターで取り込む）から
//   MotionLibrary を Assets/Resources/SrdcMotionLibrary.asset に作る
// どちらも無ければ何もしない（アプリは簡易の視線と手続き的な動きで動く）。
using System;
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
    public class MotionAssetsBuildStep : IPreprocessBuildWithReport
    {
        const string FinalIKDir = "Assets/Plugins/RootMotion/FinalIK";
        const string IdleDir = "Assets/AnimeGirlIdleAnimations/Animations";
        const string GestureDir = "Assets/Motions";
        const string LibraryPath = "Assets/Resources/" + MotionLibrary.ResourceName + ".asset";

        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            CheckFinalIK();
            BuildLibrary();
        }

        static void CheckFinalIK()
        {
            if (!Directory.Exists(FinalIKDir))
            {
                Debug.Log("MotionAssets: Final IK が無いので視線は簡易版");
                return;
            }
            var solver = Type.GetType("SrdCompanion.MotionFinalIK.FinalIKGazeSolver, Assembly-CSharp");
            if (solver == null)
                throw new BuildFailedException("MotionAssets: Final IK はあるが FinalIKGazeSolver がコンパイルされていない（Assets/csc.rsp の -define:SRDC_FINALIK を確認）");
            Debug.Log("MotionAssets: Final IK の視線を使う");
        }

        [MenuItem("SrdCompanion/Build Motion Library")]
        public static void BuildLibrary()
        {
            var entries = new List<MotionLibrary.Entry>();
            if (Directory.Exists(IdleDir))
            {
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
                if (entries.Count == 0)
                    throw new BuildFailedException($"MotionAssets: {IdleDir} はあるがクリップが取れない");
            }
            // 身振りの .vrma は UniVRM の .vrma インポーターがプレハブにしている
            var gestures = new List<MotionLibrary.Gesture>();
            if (Directory.Exists(GestureDir))
            {
                foreach (var path in Directory.GetFiles(GestureDir, "*.vrma"))
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path.Replace('\\', '/'));
                    if (prefab == null) throw new BuildFailedException($"MotionAssets: {path} を .vrma として取り込めない");
                    gestures.Add(new MotionLibrary.Gesture { name = Path.GetFileNameWithoutExtension(path), vrma = prefab });
                }
            }
            if (entries.Count == 0 && gestures.Count == 0)
            {
                if (File.Exists(LibraryPath)) AssetDatabase.DeleteAsset(LibraryPath);
                Debug.Log("MotionAssets: 体の動きの素材が無いので MotionLibrary は作らない");
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath));
            var lib = AssetDatabase.LoadAssetAtPath<MotionLibrary>(LibraryPath);
            if (lib == null)
            {
                lib = ScriptableObject.CreateInstance<MotionLibrary>();
                AssetDatabase.CreateAsset(lib, LibraryPath);
            }
            lib.entries = entries.OrderBy(e => e.key).ToArray();
            lib.gestures = gestures.OrderBy(g => g.name).ToArray();
            EditorUtility.SetDirty(lib);
            AssetDatabase.SaveAssets();
            Debug.Log($"MotionAssets: MotionLibrary {entries.Count} clips, {gestures.Count} gestures: {string.Join(", ", gestures.Select(g => g.name))}");
        }
    }
}
