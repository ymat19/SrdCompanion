// 体の動きに使う非公開アセット（CI が非公開リポジトリから入れる）をビルドに結びつける。
// - Final IK は ci/import-motion-assets.sh が Assets/csc.rsp で SRDC_FINALIK を定義する → Assets/MotionFinalIK が有効になる。
//   Final IK があるのに有効になっていなければビルドを止める
// - Anime Girl Idle Animations の FBX と Assets/Motions の .vrma（UniVRM のインポーターで取り込む）から
//   MotionLibrary を Assets/Resources/SrdcMotionLibrary.asset に作る
// - 座った脚のクリップ: Assets/Motions/Sit に買った Humanoid クリップがあればそれ、無ければアバター（Assets/Avatar/avatar.prefab）の
//   太ももを前へ 90 度、ひざを 90 度曲げた姿勢から Humanoid の筋肉の値を取り、脚だけの一定のクリップを作る（Assets/Avatar/sit-legs.anim）
// どれも無ければ何もしない（アプリは簡易の視線と手続き的な動きで動く）。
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
        const string SitDir = "Assets/Motions/Sit";
        const string AvatarPrefabPath = "Assets/Avatar/avatar.prefab";
        const string GeneratedSitPath = "Assets/Avatar/sit-legs.anim";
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
            lib.sit = PurchasedSitClip() ?? GenerateSitClip();
            (lib.forwardFromHips, lib.forwardFromHipsSource) = MeasureForwardFromHips(lib);
            EditorUtility.SetDirty(lib);
            AssetDatabase.SaveAssets();
            Debug.Log($"MotionAssets: MotionLibrary {entries.Count} clips, {gestures.Count} gestures: {string.Join(", ", gestures.Select(g => g.name))}, sit: {(lib.sit != null ? AssetDatabase.GetAssetPath(lib.sit) : "none")}, " +
                      $"forward from hips {lib.forwardFromHips:F3} m ({lib.forwardFromHipsSource}), idle {lib.idleForwardFromHips:F3} m, " +
                      $"gestures {string.Join(", ", lib.gestures.Select(g => $"{g.name} {g.reach:F2}"))}");
        }

        /// <summary>Assets/Motions/Sit に置いた座りのクリップ（Humanoid の FBX か .anim）。差し替えはここにクリップを置くだけ</summary>
        static AnimationClip PurchasedSitClip()
        {
            if (!Directory.Exists(SitDir)) return null;
            foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { SitDir }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var clip = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().FirstOrDefault(c => !c.name.StartsWith("__preview__"));
                if (clip != null && clip.isHumanMotion) return clip;
            }
            throw new BuildFailedException($"MotionAssets: {SitDir} に Humanoid のクリップが無い");
        }

        /// <summary>
        /// アバターの T ポーズ（正面 +Z、右 +X）で、太ももを前へ 90 度（X 軸まわりに -90 度）、ひざを後ろへ 90 度曲げた姿勢を作り、
        /// HumanPoseHandler で Humanoid の筋肉の値にして、脚の筋肉だけの一定のループクリップにする
        /// </summary>
        static AnimationClip GenerateSitClip()
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath);
            if (prefab == null)
            {
                Debug.Log($"MotionAssets: {AvatarPrefabPath} が無いので座りのクリップは作らない");
                return null;
            }
            var instance = (GameObject)UnityEngine.Object.Instantiate(prefab);
            try
            {
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                var animator = instance.GetComponent<Animator>();
                if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
                    throw new BuildFailedException("MotionAssets: アバターに Humanoid の Animator が無い");
                foreach (var (upper, lower) in new[] { (HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg), (HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg) })
                {
                    var thigh = animator.GetBoneTransform(upper);
                    var knee = animator.GetBoneTransform(lower);
                    thigh.rotation = Quaternion.AngleAxis(-90f, Vector3.right) * thigh.rotation; // 脚を前へ（下向き → +Z）
                    knee.rotation = Quaternion.AngleAxis(90f, Vector3.right) * knee.rotation;    // すねを下へ（+Z → 下向き）
                }
                var handler = new HumanPoseHandler(animator.avatar, instance.transform);
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                handler.Dispose();

                var clip = new AnimationClip { name = "sit-legs" };
                for (int i = 0; i < HumanTrait.MuscleCount; i++)
                {
                    var name = HumanTrait.MuscleName[i];
                    if (!(name.Contains("Leg") || name.Contains("Foot") || name.Contains("Toes"))) continue;
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), name), AnimationCurve.Constant(0f, 1f, pose.muscles[i]));
                }
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
                AssetDatabase.DeleteAsset(GeneratedSitPath);
                AssetDatabase.CreateAsset(clip, GeneratedSitPath);
                return clip;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        const float SampleStep = 1f / 30f;

        /// <summary>
        /// アバター（Assets/Avatar/avatar.prefab）でアイドルのクリップと .vrma の身振りを全部 1/30 秒刻みで再生し、
        /// 指先（両手の中指の先）か顔の前端が腰（Hips）から前へ最も出た距離（m）を測る。前はアバターのルートの前方向（+Z）で、
        /// 座ると傾く Hips の向きではない。腰から測るので、座っても立っても同じ値が使える（座って変わるのは脚と腰の位置だけ）。
        /// 身振りは実行時と同じく座った状態で重ねる（GesturePose.Blend: 脚と腰の移動は使わない）
        /// </summary>
        static (float, string) MeasureForwardFromHips(MotionLibrary lib)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath);
            if (prefab == null) return (0f, "");
            var avatar = (GameObject)UnityEngine.Object.Instantiate(prefab);
            var vrmas = new List<GameObject>();
            try
            {
                avatar.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                var animator = avatar.GetComponent<Animator>();
                if (animator == null || animator.avatar == null || !animator.avatar.isHuman) return (0f, "");
                var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                var head = animator.GetBoneTransform(HumanBodyBones.Head);
                var tips = new List<(Transform bone, Transform parent)>();
                foreach (var (distal, inter) in new[] { (HumanBodyBones.LeftMiddleDistal, HumanBodyBones.LeftMiddleIntermediate), (HumanBodyBones.RightMiddleDistal, HumanBodyBones.RightMiddleIntermediate),
                                                         (HumanBodyBones.LeftHand, HumanBodyBones.LeftLowerArm), (HumanBodyBones.RightHand, HumanBodyBones.RightLowerArm) })
                {
                    var b = animator.GetBoneTransform(distal);
                    var p = animator.GetBoneTransform(inter);
                    if (b != null && p != null) tips.Add((b, p));
                }
                // 顔の前端: T ポーズで頭のボーンから、頭の高さにある Renderer の前端まで（腕は横に伸びているので体の前端は頭か胸）
                var bounds = new Bounds(avatar.transform.position, Vector3.zero);
                foreach (var r in avatar.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
                float faceFront = head != null ? Mathf.Max(0f, bounds.max.z - head.position.z) : 0f;

                float best = 0f;
                string source = "";
                float Measure(string what, float t)
                {
                    // 前はその時点のルートの前方向（SampleAnimation がルートを動かしても軸がずれない）
                    var forward = avatar.transform.forward;
                    var origin = hips.position;
                    float f = head != null ? Vector3.Dot(head.position - origin, forward) + faceFront : 0f;
                    foreach (var (bone, parent) in tips)
                    {
                        // 中指の末節（または手首）の先は、その手前の節と同じ向きに半分の長さだけ伸ばした所
                        var tip = bone.position + (bone.position - parent.position) * 0.5f;
                        f = Mathf.Max(f, Vector3.Dot(tip - origin, forward));
                    }
                    if (f > best) { best = f; source = $"{what} {t:F2}s"; }
                    return f;
                }

                using var handler = new HumanPoseHandler(animator.avatar, avatar.transform);
                var basePose = new HumanPose();
                handler.GetHumanPose(ref basePose);
                Measure("T-pose", 0f);
                // クリップごとの最大も残す（立っているときに収まらない身振りを止めるため）
                float idle = 0f;
                for (int i = 0; i < lib.entries.Length; i++)
                {
                    var e = lib.entries[i];
                    if (e.clip == null) continue;
                    float clipMax = 0f;
                    for (float t = 0f; t <= e.clip.length; t += SampleStep)
                    {
                        e.clip.SampleAnimation(avatar, t);
                        clipMax = Mathf.Max(clipMax, Measure(e.key, t));
                        avatar.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity); // 次のサンプルに残さない
                    }
                    lib.entries[i].reach = clipMax;
                    idle = Mathf.Max(idle, clipMax);
                }
                lib.idleForwardFromHips = idle;
                // 身振り: アイドルの代わりに T ポーズの上半身に重みいっぱいで重ねる（実行時の最大の効き方）
                var pose = new HumanPose();
                var gesture = new HumanPose();
                for (int i = 0; i < lib.gestures.Length; i++)
                {
                    var g = lib.gestures[i];
                    if (g.vrma == null) continue;
                    var instance = (GameObject)UnityEngine.Object.Instantiate(g.vrma);
                    vrmas.Add(instance);
                    var animation = instance.GetComponent<Animation>();
                    var gAnimator = instance.GetComponent<Animator>();
                    if (animation == null || animation.clip == null || gAnimator == null || gAnimator.avatar == null || !gAnimator.avatar.isHuman) continue;
                    using var gHandler = new HumanPoseHandler(gAnimator.avatar, instance.transform);
                    Vector3? bodyOrigin = null;
                    float clipMax = 0f;
                    for (float t = 0f; t <= animation.clip.length; t += SampleStep)
                    {
                        animation.clip.SampleAnimation(instance, t);
                        gHandler.GetHumanPose(ref gesture);
                        bodyOrigin ??= gesture.bodyPosition;
                        pose.bodyPosition = basePose.bodyPosition;
                        pose.bodyRotation = basePose.bodyRotation;
                        pose.muscles = (float[])basePose.muscles.Clone();
                        GesturePose.Blend(ref pose, ref gesture, bodyOrigin.Value, 1f, 1f);
                        avatar.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                        handler.SetHumanPose(ref pose);
                        clipMax = Mathf.Max(clipMax, Measure(g.name, t));
                    }
                    lib.gestures[i].reach = clipMax;
                }
                return (best, source);
            }
            finally
            {
                foreach (var v in vrmas) UnityEngine.Object.DestroyImmediate(v);
                UnityEngine.Object.DestroyImmediate(avatar);
            }
        }
    }
}
