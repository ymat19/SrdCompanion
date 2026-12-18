using System.IO;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.modular_avatar.core.editor;
using nadena.dev.ndmf;
using nadena.dev.ndmf.platform;
using nadena.dev.ndmf.runtime.components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SrdCompanion.OutfitTools
{
    // Item 60: IMERIS の VRM にメイド服を着せ、2 着を含む VRM 0.x を作るための、既製品の呼び出しをつなぐ処理。
    // 結合は Modular Avatar の Setup Outfit（Merge Armature）、適用は NDMF の Manual bake（Generic Avatar）、
    // マテリアルの変換は lilToon の「MToon(VRM)に変換」、エクスポートは UniVRM の VRMEditorExporter が行う。
    // lilToon の変換は Inspector のボタンでしか実行できないので、Xvfb の中で開いたエディタのボタンを xdotool で押す
    // （手順は docs/development.md の「服装の変換」）。
    public static class OutfitConvert
    {
        public const string VrmPath = "Assets/Local/IMERIS.vrm";
        public const string AvatarPrefabPath = "Assets/Local/IMERIS.prefab";
        public const string MaidPrefabPath = "Assets/IMERIS_maid/Prefab/IMERIS_maid.prefab";
        public const string LilToonMaterialPath = "Assets/IMERIS_maid/Materials_lilToon/Imeris_maid.mat";
        public const string ScenePath = "Assets/Local/Outfit.unity";

        // Item 81: あいかわらぼのルームウェア。プレハブは gray を参照する。white と black は色違いで、Build が gray のメッシュを複製して付ける。
        const string RoomwearPrefabPath = "Assets/あいかわらぼ/relax_RoomWear/Avatar/IMERIS/relax_RoomWear_IMERIS.prefab";
        const string RoomwearMaterialDir = "Assets/あいかわらぼ/relax_RoomWear/Material/";
        public static readonly string[] LilToonMaterialPaths =
        {
            LilToonMaterialPath,
            RoomwearMaterialDir + "gray.mat", RoomwearMaterialDir + "white.mat", RoomwearMaterialDir + "black.mat", RoomwearMaterialDir + "_glass.mat",
        };
        // lilToon の「MToon(VRM)に変換」が、既定で保存する先（元の名前 + "_mtoon"）。
        public static string MToonPathOf(string lilToonPath) => lilToonPath.Replace(".mat", "_mtoon.mat");

        // lilToon の CreateMToonMaterial は、AssetDatabase.CreateAsset のあとでテクスチャと色を設定する。変換が終わった（設定が済んだ）かを、
        // テクスチャがある物は _MainTex で、_glass のようにテクスチャが無い物は _Color が元と同じになったことで判断する。
        public static bool IsConverted(string lilToonPath)
        {
            var source = AssetDatabase.LoadAssetAtPath<Material>(lilToonPath);
            var mtoon = AssetDatabase.LoadAssetAtPath<Material>(MToonPathOf(lilToonPath));
            if (source == null || mtoon == null) return false;
            if (source.GetTexture("_MainTex") != null) return mtoon.GetTexture("_MainTex") != null;
            return mtoon.GetColor("_Color") == source.GetColor("_Color");
        }

        // バッチモードで実行する。VRM のプレハブ（vrmAssetPostprocessor が作る）と、メイド服のパッケージ（-importPackage で
        // 別の実行でインポートする）があることを前提に、2 着を並べたシーンを作り、Setup Outfit をかけて保存する。
        // Manual bake を試し、結合できるかをログに出す（設計書「実装の順序」の 1）。
        public static void Prepare()
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath) != null)
            {
                PrepareScene();
                return;
            }
            // UniVRM は、テクスチャを取り出したあと、プレハブを EditorApplication.delayCall で作る
            // （vrmAssetPostprocessor.ImportVrmAndCreatePrefab の onCompleted）。プレハブができるまで待ってから続ける。
            VRM.vrmAssetPostprocessor.ImportVrmAndCreatePrefab(Path.GetFullPath(VrmPath), UniGLTF.UnityPath.FromUnityPath(AvatarPrefabPath));
            var startedAt = EditorApplication.timeSinceStartup;
            void Wait()
            {
                if (AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath) != null)
                {
                    EditorApplication.update -= Wait;
                    Debug.Log($"[Outfit] VRM のプレハブができた（{EditorApplication.timeSinceStartup - startedAt:F1} 秒）");
                    PrepareScene();
                }
                else if (EditorApplication.timeSinceStartup - startedAt > 90)
                {
                    EditorApplication.update -= Wait;
                    Debug.LogError("[Outfit] 90 秒待っても VRM のプレハブができなかった");
                    EditorApplication.Exit(1);
                }
            }
            EditorApplication.update += Wait;
        }

        static void PrepareScene()
        {
            var avatarPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath);
            var maidPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(MaidPrefabPath);
            Debug.Log($"[Outfit] avatar {(avatarPrefab != null ? "あり" : "無し")}、maid {(maidPrefab != null ? "あり" : "無し")}");
            if (avatarPrefab == null || maidPrefab == null)
            {
                EditorApplication.Exit(1);
                return;
            }

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var avatar = (GameObject)PrefabUtility.InstantiatePrefab(avatarPrefab);
            PrefabUtility.UnpackPrefabInstance(avatar, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            if (avatar.GetComponent<NDMFAvatarRoot>() == null) avatar.AddComponent<NDMFAvatarRoot>();

            var maid = (GameObject)PrefabUtility.InstantiatePrefab(maidPrefab, avatar.transform);
            PrefabUtility.UnpackPrefabInstance(maid, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            // VRChat の PhysBone（VRChat SDK のスクリプト）は、このプロジェクトに無いので Missing Script になる。揺れものは、
            // エクスポートの前に UniVRM の VRMSpringBone で付ける（設計書「2.」の表）。
            var removed = maid.GetComponentsInChildren<Transform>(true).Sum(t => GameObjectUtility.RemoveMonoBehavioursWithMissingScript(t.gameObject));
            Debug.Log($"[Outfit] メイド服から欠けたスクリプトを {removed} 個外した");

            SetupOutfit.SetupOutfitUI(maid);
            var merge = maid.GetComponentInChildren<ModularAvatarMergeArmature>(true);
            Debug.Log($"[Outfit] Setup Outfit: MergeArmature {(merge != null ? $"あり（{merge.gameObject.name}、対象 {merge.mergeTarget?.referencePath}）" : "無し")}");

            var roomwearPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(RoomwearPrefabPath);
            if (roomwearPrefab == null)
            {
                Debug.LogError($"[Outfit] ルームウェアのプレハブが無い: {RoomwearPrefabPath}");
                EditorApplication.Exit(1);
                return;
            }
            var roomwear = (GameObject)PrefabUtility.InstantiatePrefab(roomwearPrefab, avatar.transform);
            PrefabUtility.UnpackPrefabInstance(roomwear, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var removedRoomwear = roomwear.GetComponentsInChildren<Transform>(true).Sum(t => GameObjectUtility.RemoveMonoBehavioursWithMissingScript(t.gameObject));
            Debug.Log($"[Outfit] ルームウェアから欠けたスクリプトを {removedRoomwear} 個外した");
            DumpRoomwear(roomwear);
            DumpPantsConstraints(roomwear);
            SetupOutfit.SetupOutfitUI(roomwear);
            var roomwearMerge = roomwear.GetComponentInChildren<ModularAvatarMergeArmature>(true);
            Debug.Log($"[Outfit] Setup Outfit（ルームウェア）: MergeArmature {(roomwearMerge != null ? $"あり（{roomwearMerge.gameObject.name}、対象 {roomwearMerge.mergeTarget?.referencePath}）" : "無し")}");

            EditorSceneManager.SaveScene(scene, ScenePath);
            Debug.Log($"[Outfit] シーンを保存した: {ScenePath}");

            // Manual bake を試す。結果のオブジェクトは確認のあとに消す（マテリアルを MToon にしてから、もう一度 bake する）。
            StripRoomwear(roomwear);
            var baked = nadena.dev.ndmf.AvatarProcessor.ManualProcessAvatar(avatar, GenericPlatform.Instance);
            var bakedHips = baked.GetComponentsInChildren<Transform>(true).Where(t => t.name == "Hips").ToList();
            foreach (var n in new[] { "PantsL01", "PantsL06", "ONAKA_PB01", "PantiesL_PB02" })
            {
                var found = baked.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == n);
                Debug.Log($"[Outfit] bake 後の {n}: {(found != null ? string.Join("/", found.GetComponentsInParent<Transform>(true).Reverse().Select(x => x.name)) : "無し")}");
            }
            Debug.Log($"[Outfit] bake 後の SkinnedMeshRenderer: {string.Join(", ", baked.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.name))}");
            var maidRenderers = baked.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.name.StartsWith("M_")).ToList();
            var outsideAvatarBones = maidRenderers.Sum(r => r.bones.Count(b => b != null && !b.IsChildOf(bakedHips.First().parent)));
            Debug.Log($"[Outfit] Manual bake: Hips の数 {bakedHips.Count}、メイド服のメッシュ {maidRenderers.Count} 個、"
                + $"素体の Armature の外にあるボーン {outsideAvatarBones} 本、"
                + $"メイド服のメッシュ [{string.Join(", ", maidRenderers.Select(r => $"{r.name}:{r.bones.Length}"))}]");
            Object.DestroyImmediate(baked);
            EditorApplication.Exit(0);
        }

        // ルームウェアのプレハブの、Transform 以外のコンポーネントを持つオブジェクトと、直下の子を、ログに出す。
        static void DumpRoomwear(GameObject root)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                var comps = t.GetComponents<Component>().Where(c => c != null && !(c is Transform)).Select(c => c.GetType().Name).ToList();
                if (comps.Count == 0 && t.parent != root.transform) continue;
                var path = string.Join("/", t.GetComponentsInParent<Transform>(true).Reverse().Skip(1).Select(x => x.name));
                Debug.Log($"[Outfit] ルームウェア {path}{(t.gameObject.activeSelf ? "" : "（非アクティブ）")}: {string.Join(", ", comps)}");
            }
            foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                Debug.Log($"[Outfit] ルームウェアのメッシュ {r.name}: enabled {r.enabled}、マテリアル [{string.Join(", ", r.sharedMaterials.Select(m => m != null ? m.name : "null"))}]、"
                    + $"ブレンドシェイプ [{(r.sharedMesh == null ? "" : string.Join(", ", Enumerable.Range(0, r.sharedMesh.blendShapeCount).Select(i => $"{r.sharedMesh.GetBlendShapeName(i)}={r.GetBlendShapeWeight(i)}")))}]");
        }

        // 掴むギミック（OutfitGrabs。Item 81 の設計書 5.3）が使う、Group の下の空の Transform。MA Bone Proxy が bake で骨の子に移し、
        // アプリが名前で探す。PantsL01〜06 と PantsR01〜06 は短パンおろしの ParentConstraint の source、PB01 と PB02 は掴む点と先である。
        static readonly string[] GrabNodes =
        {
            "PantsL01", "PantsL02", "PantsL03", "PantsL04", "PantsL05", "PantsL06",
            "PantsR01", "PantsR02", "PantsR03", "PantsR04", "PantsR05", "PantsR06",
            "PantiesL_PB01", "PantiesL_PB02", "PantiesR_PB01", "PantiesR_PB02", "ONAKA_PB01", "ONAKA_PB02",
        };
        // Group の下で、肩紐とニーハイ（OutfitGimmicks が時間とアクティビティで動かす）と、短パンの Constraint 用の物。アプリは使わない。
        static readonly string[] DroppedGroupNodes =
        {
            "Constraint", "Constraint01", "Constraint02", "PantsPB01", "PantsPB02", "ShoulderstrapPB01", "ShoulderstrapPB02", "SocksPB01", "SocksPB02",
        };
        // 短パンおろし用のインスタンス（Pants_IMERIS.fbx）のノード名。アバターの Armature と、ルームウェアの pants と重ならないよう替える。
        static readonly (string from, string to)[] PantsDownNames =
        {
            ("Pants", "PantsDown"), ("Armature", "PantsDown_Armature"), ("RootBone", "PantsDown_RootBone"),
            ("Bone.L", "PantsDown_Bone.L"), ("Bone.R", "PantsDown_Bone.R"), ("pants", "pants_down"),
        };

        // Pants_IMERIS のインスタンスの ParentConstraint の source と Offset を、ログに出す。UniVRM は ParentConstraint をエクスポートしないので、
        // この値を IMERIS.json の grabs に書き、アプリが付け直す。
        static void DumpPantsConstraints(GameObject roomwear)
        {
            foreach (var c in roomwear.GetComponentsInChildren<UnityEngine.Animations.ParentConstraint>(true))
            {
                var path = string.Join("/", c.transform.GetComponentsInParent<Transform>(true).Reverse().Skip(1).Select(x => x.name));
                var sources = Enumerable.Range(0, c.sourceCount).Select(i =>
                {
                    var source = c.GetSource(i);
                    var t = c.GetTranslationOffset(i);
                    var r = c.GetRotationOffset(i);
                    return $"{source.sourceTransform?.name}（weight {source.weight:F3}、位置 ({t.x:F6}, {t.y:F6}, {t.z:F6})、回転 ({r.x:F4}, {r.y:F4}, {r.z:F4})）";
                });
                Debug.Log($"[Outfit] ParentConstraint {path}: weight {c.weight}、locked {c.locked}、active {c.constraintActive}、source [{string.Join("、", sources)}]");
            }
            foreach (var proxy in roomwear.GetComponentsInChildren<ModularAvatarBoneProxy>(true))
                Debug.Log($"[Outfit] BoneProxy {proxy.name}: target {(proxy.target != null ? string.Join("/", proxy.target.GetComponentsInParent<Transform>(true).Reverse().Select(x => x.name)) : "無し")}、attachmentMode {proxy.attachmentMode}、tag {proxy.tag}");
            var group = roomwear.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "Group");
            if (group != null)
                Debug.Log($"[Outfit] Group の階層: {string.Join(", ", group.GetComponentsInChildren<Transform>(true).Select(t => string.Join("/", t.GetComponentsInParent<Transform>(true).Reverse().SkipWhile(x => x != group).Select(x => x.name))))}");
        }

        // VRChat の FX と Expressions 用で、VRM では使わないものを、bake の前に消す（設計書「2.」と 5.3）。
        // Group の下の物のうち掴む点と Pants の Transform は残し、Constraint、短パンおろしの Constraint 用の物、スマートフォン、AudioSource、
        // Modular Avatar のメニューとアニメーターを消す。短パンおろし用のインスタンスは、名前を替えて残し、非表示を解く。
        static void StripRoomwear(GameObject roomwear)
        {
            var transforms = roomwear.GetComponentsInChildren<Transform>(true);
            foreach (var t in transforms.Where(t => DroppedGroupNodes.Contains(t.name) && t.GetComponentInParent<Transform>() != null).ToList())
            {
                if (t == null) continue;
                var kept = t.GetComponentsInChildren<Transform>(true).Where(c => GrabNodes.Contains(c.name)).Select(c => c.name).ToList();
                if (kept.Count > 0) throw new System.InvalidOperationException($"{t.name} の子孫に、残す Transform（{string.Join(", ", kept)}）がある");
                Debug.Log($"[Outfit] Group の下から消す: {t.name}");
                Object.DestroyImmediate(t.gameObject);
            }
            // 掴む点の Transform は、コンポーネントが無く、ボーンでもないので、bake の Modular Avatar の GC GameObjects が消す。MA は、名前が
            // "end" で終わる Transform を、VRM の spring bone が使うとして残す（MA の issue 332）。コンポーネントを付けると VRM に余計な物が
            // 出るので、名前の末尾に End を付けて残す。アプリは、末尾に End の付いた名前で探す。
            foreach (var t in roomwear.GetComponentsInChildren<Transform>(true).Where(t => GrabNodes.Contains(t.name)).ToList()) t.name += "End";
            foreach (var pants in roomwear.transform.Cast<Transform>().Where(t => t.name == "Pants").ToList())
            {
                foreach (var node in pants.GetComponentsInChildren<Transform>(true).ToList())
                {
                    var rename = PantsDownNames.FirstOrDefault(n => n.from == node.name);
                    if (rename.from != null) node.name = rename.to;
                }
                foreach (var r in pants.GetComponentsInChildren<SkinnedMeshRenderer>(true)) r.enabled = true;
                Debug.Log($"[Outfit] 短パンおろし用のインスタンスを残す: {string.Join(", ", pants.GetComponentsInChildren<Transform>(true).Select(t => t.name))}");
            }
            foreach (var c in roomwear.GetComponentsInChildren<UnityEngine.Animations.IConstraint>(true).Cast<Component>().ToList()) Object.DestroyImmediate(c);
            foreach (var c in roomwear.GetComponentsInChildren<AudioSource>(true)) Object.DestroyImmediate(c);
            foreach (var r in roomwear.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.name == "smartphone").ToList())
            {
                Debug.Log($"[Outfit] メッシュを消す: {r.name}");
                Object.DestroyImmediate(r.gameObject);
            }
            var keep = new[] { typeof(ModularAvatarMergeArmature), typeof(ModularAvatarMeshSettings), typeof(ModularAvatarBoneProxy) };
            foreach (var c in roomwear.GetComponentsInChildren<AvatarTagComponent>(true).ToList())
            {
                if (keep.Contains(c.GetType())) continue;
                Debug.Log($"[Outfit] Modular Avatar の {c.GetType().Name} を消す（{c.gameObject.name}）");
                Object.DestroyImmediate(c);
            }
        }

        // バッチモードで実行する。Prepare が保存したシーンと、lilToon の「MToon(VRM)に変換」で作ったマテリアルを使い、
        // Manual bake した 2 着入りのアバターを、VRM 0.x で OutputPath にエクスポートする。
        public static void Build()
        {
            var output = System.Environment.GetCommandLineArgs().SkipWhile(a => a != "-outfitOutput").Skip(1).FirstOrDefault();
            var pairs = LilToonMaterialPaths.Select(path => (lilToon: AssetDatabase.LoadAssetAtPath<Material>(path), mtoon: AssetDatabase.LoadAssetAtPath<Material>(MToonPathOf(path)), path)).ToList();
            var missingMaterials = pairs.Where(x => !IsConverted(x.path)).Select(x => x.path).ToList();
            if (string.IsNullOrEmpty(output) || missingMaterials.Count > 0)
            {
                Debug.LogError($"[Outfit] -outfitOutput {output ?? "無し"}、MToon のマテリアルが無い（または _MainTex が無い）: {string.Join(", ", missingMaterials)}");
                EditorApplication.Exit(1);
                return;
            }

            // lilToon の「MToon(VRM)に変換」は、マットキャップの _MatCapBlendMask（当てる場所のマスク）を持ち越せない（MToon の _SphereAdd には
            // マスクが無い）ので、服全体が金属のように光った。ルームウェアのマスクが白いのは、VRM に入れないスマートフォンの領域だけなので、
            // マスクのある材質は _SphereAdd を外す。
            foreach (var x in pairs.Where(x => x.lilToon.HasProperty("_MatCapBlendMask") && x.lilToon.GetTexture("_MatCapBlendMask") != null && x.mtoon.GetTexture("_SphereAdd") != null))
            {
                x.mtoon.SetTexture("_SphereAdd", null);
                Debug.Log($"[Outfit] {x.mtoon.name} の _SphereAdd を外した（元の _MatCapBlendMask {x.lilToon.GetTexture("_MatCapBlendMask").name}）");
            }

            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var avatar = Object.FindObjectsByType<NDMFAvatarRoot>(FindObjectsSortMode.None).Single().gameObject;
            var roomwear = avatar.GetComponentsInChildren<Transform>(true).Single(t => t.name == "relax_RoomWear_IMERIS").gameObject;
            StripRoomwear(roomwear);
            AddColorVariants(roomwear, pairs);
            var replaced = 0;
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
            {
                var materials = r.sharedMaterials;
                for (var i = 0; i < materials.Length; i++)
                {
                    var pair = pairs.FirstOrDefault(x => x.lilToon == materials[i]);
                    if (pair.lilToon == null) continue;
                    materials[i] = pair.mtoon;
                    replaced++;
                }
                r.sharedMaterials = materials;
            }
            Debug.Log($"[Outfit] lilToon のマテリアルを MToon に置き換えた: {replaced} 枠");

            // bake の前に付ける。MaidribbonB_C は、PhysBone のコライダーを外すとコンポーネントも頂点のウェイトも無いので、
            // bake のあとでは残っていない。シーンは保存しないので、Prepare が保存したシーンは変わらない。
            AddRibbonSpringBones(avatar);
            AddRoomwearSpringBones(avatar);
            var baked = nadena.dev.ndmf.AvatarProcessor.ManualProcessAvatar(avatar, GenericPlatform.Instance);
            avatar.SetActive(false);
            var bakedNames = baked.GetComponentsInChildren<Transform>(true).ToLookup(t => t.name);
            Debug.Log($"[Outfit] 掴む点の Transform: {string.Join("、", GrabNodes.Select(n => n + "End").Select(n => $"{n} {(bakedNames[n].Any() ? string.Join("/", bakedNames[n].First().GetComponentsInParent<Transform>(true).Reverse().Select(x => x.name)) : "無し")}"))}");

            foreach (var r in baked.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null && r.sharedMesh.blendShapeCount > 0))
            {
                var weights = Enumerable.Range(0, r.sharedMesh.blendShapeCount).Where(i => r.GetBlendShapeWeight(i) != 0)
                    .Select(i => $"{r.sharedMesh.GetBlendShapeName(i)} {r.GetBlendShapeWeight(i)}").ToList();
                if (weights.Count > 0) Debug.Log($"[Outfit] {r.name} のブレンドシェイプの重み: {string.Join("、", weights)}");
            }

            // VRMExporterWizard.ExportPath と同じ呼び出し（ルートの VRMMeta の Meta と、VRMExportSettings）。
            var settings = ScriptableObject.CreateInstance<VRM.VRMExportSettings>();
            // 既定の false では、PoseFreeze がブレンドシェイプの重みを 0 にしてメッシュを固定するので、メイド服のプレハブが
            // M_main などに設定した重み（作者の体型に合わせる形）が失われ、胸が服を突き抜けた。UniVRM のエクスポートの
            // ウィンドウにある同じ項目を true にして、作者の重みのまま固定する。素体と表情の重みは、読み込んだときの 0 のまま。
            settings.FreezeMeshUseCurrentBlendShapeWeight = true;
            var bytes = VRM.VRMEditorExporter.Export(baked, baked.GetComponent<VRM.VRMMeta>().Meta, settings);
            File.WriteAllBytes(output, bytes);
            var renderers = baked.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            Debug.Log($"[Outfit] VRM 0.x をエクスポートした: {output}（{bytes.Length} バイト、SkinnedMeshRenderer {renderers.Length} 個 "
                + $"[{string.Join(", ", renderers.Select(r => $"{r.name}{(r.enabled && r.gameObject.activeInHierarchy ? "" : "（非表示）")}"))}]）");
            EditorApplication.Exit(0);
        }

        // ルームウェアの色違い（white、black）。gray を使うメッシュを、マテリアルだけ変えて複製する（名前は _white、_black を付ける）。
        // VRM はマテリアルをメッシュの primitive でしか持てないので、色ごとにメッシュが要る。複製は、元と同じボーンとブレンドシェイプを持つ。
        static void AddColorVariants(GameObject roomwear, System.Collections.Generic.List<(Material lilToon, Material mtoon, string path)> pairs)
        {
            var gray = pairs.Single(x => x.path.EndsWith("/gray.mat")).lilToon;
            foreach (var color in new[] { "white", "black" })
            {
                var colorMaterial = pairs.Single(x => x.path.EndsWith($"/{color}.mat")).lilToon;
                foreach (var r in roomwear.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMaterials.Contains(gray) && !r.name.EndsWith("_white") && !r.name.EndsWith("_black")).ToList())
                {
                    var copy = Object.Instantiate(r.gameObject, r.transform.parent);
                    copy.name = $"{r.name}_{color}";
                    var copyRenderer = copy.GetComponent<SkinnedMeshRenderer>();
                    copyRenderer.sharedMaterials = r.sharedMaterials.Select(m => m == gray ? colorMaterial : m).ToArray();
                }
            }
            Debug.Log($"[Outfit] 色違いを足した: {string.Join(", ", roomwear.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.name))}");
        }

        // ルームウェアの PhysBone 3 個（bone_ribbon1、cardigan_root1、necklace1。rootTransform は自身）を、UniVRM の VRMSpringBone の既定値で付ける。
        // PhysBone は、rootTransform 自身を動かさず、子孫を揺らす。VRMSpringBone は RootBones 自身も揺らすので、RootBones は、各 PhysBone の直下の子にする。
        static void AddRoomwearSpringBones(GameObject root)
        {
            var secondary = root.GetComponentInChildren<VRM.VRMSpringBone>(true).gameObject;
            foreach (var name in new[] { "bone_ribbon1", "cardigan_root1", "necklace1" })
            {
                var pivot = root.GetComponentsInChildren<Transform>(true).Single(t => t.name == name);
                var spring = secondary.AddComponent<VRM.VRMSpringBone>();
                spring.m_comment = $"Roomwear_{name}";
                spring.RootBones = pivot.Cast<Transform>().ToList();
                spring.ColliderGroups = new VRM.VRMSpringBoneColliderGroup[0];
                Debug.Log($"[Outfit] VRMSpringBone: {spring.m_comment} [{string.Join(", ", spring.RootBones.Select(b => b.name))}] 子孫 {pivot.GetComponentsInChildren<Transform>(true).Length - 1} 個、重力 {spring.m_gravityPower}");
            }
        }

        // メイド服のプレハブの PhysBone 8 個（リボンの Maidribbon_B1〜B2、S1〜S2 の左右）を、UniVRM の VRMSpringBone の既定値で付ける。
        // PhysBone と同じく、大きいリボン（B）だけが MaidribbonB_C のコライダー（radius 0.23、position (0, -0.21, 0)）を使う。
        // 腰から垂れる帯（B2）だけは、別の VRMSpringBone にして m_gravityPower を 1.0 にする。PhysBone も UniVRM の既定値も重力 0 で、
        // 帯は腰に対する向きを保つので、寝ると斜め上へ突き出た（Item 75。重力を足すことはオーナーが e2685 で了承した）。1.0 は、
        // ローカルの Unity で重力を 0〜1.0 に変えて測り、寝ている間に帯が突き出なかった最小の値である（0.5 では帯の先が腰から出た）。
        // 首元のリボン（S）と腰の結び目（B1）にも重力を足すと、首元のリボンの羽が下がって形状が変わったので、B2 だけにする。
        static void AddRibbonSpringBones(GameObject root)
        {
            var bones = root.GetComponentsInChildren<Transform>(true);
            Debug.Log($"[Outfit] bake したリボンのボーン: {string.Join(", ", bones.Where(t => t.name.Contains("ribbon")).Select(t => $"{t.parent.name}/{t.name}"))}");
            Transform Find(string name) => bones.Single(t => t.name == name);
            var colliderBone = Find("MaidribbonB_C");
            var colliderGroup = colliderBone.gameObject.AddComponent<VRM.VRMSpringBoneColliderGroup>();
            colliderGroup.Colliders = new[] { new VRM.VRMSpringBoneColliderGroup.SphereCollider { Offset = new Vector3(0, -0.21f, 0), Radius = 0.23f } };

            var secondary = root.GetComponentInChildren<VRM.VRMSpringBone>(true).gameObject;
            var big = secondary.AddComponent<VRM.VRMSpringBone>();
            big.m_comment = "Maidribbon_big";
            big.RootBones = new[] { "Maidribbon_B1_L", "Maidribbon_B1_R" }.Select(Find).ToList();
            big.ColliderGroups = new[] { colliderGroup };
            var tail = secondary.AddComponent<VRM.VRMSpringBone>();
            tail.m_comment = "Maidribbon_tail";
            tail.RootBones = new[] { "Maidribbon_B2_L", "Maidribbon_B2_R" }.Select(Find).ToList();
            tail.ColliderGroups = new[] { colliderGroup };
            tail.m_gravityPower = 1.0f;
            var small = secondary.AddComponent<VRM.VRMSpringBone>();
            small.m_comment = "Maidribbon_small";
            small.RootBones = new[] { "Maidribbon_S1_L", "Maidribbon_S1_R", "Maidribbon_S2_L", "Maidribbon_S2_R" }.Select(Find).ToList();
            small.ColliderGroups = new VRM.VRMSpringBoneColliderGroup[0];
            Debug.Log($"[Outfit] VRMSpringBone を {secondary.name} に 3 個足した（"
                + string.Join("、", new[] { big, tail, small }.Select(s => $"{s.m_comment} [{string.Join(", ", s.RootBones.Select(b => b.name))}] 重力 {s.m_gravityPower}"))
                + $"。コライダーは {colliderBone.parent.name}/{colliderBone.name}）");
        }

        public const string FbxPath = "Assets/Local/IMERIS.fbx";

        // 設計書「1.」の注: VRM の Imeris_body に、ブレンドシェイプの値（Shrink_Shoulder など）が焼き込まれているかを調べる。
        // 作者の FBX と VRM を、それぞれの既定の姿勢で同じ位置に置いて頂点を比べ、差を FBX のブレンドシェイプの
        // 重みの組み合わせで最小二乗に当てはめる。頂点の数か順序が違えば、比べられないことをログに出して終える。
        public static void CheckBakedBlendShapes()
        {
            var fbx = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(FbxPath));
            var vrm = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath));
            var fbxBody = fbx.GetComponentsInChildren<SkinnedMeshRenderer>(true).First(r => r.name == "Imeris_body");
            var vrmBody = vrm.GetComponentsInChildren<SkinnedMeshRenderer>(true).First(r => r.name == "Imeris_body");
            var fbxMesh = fbxBody.sharedMesh;
            var vrmMesh = vrmBody.sharedMesh;
            Debug.Log($"[Outfit] Imeris_body: FBX 頂点 {fbxMesh.vertexCount}、ブレンドシェイプ {fbxMesh.blendShapeCount}。"
                + $"VRM 頂点 {vrmMesh.vertexCount}、ブレンドシェイプ {vrmMesh.blendShapeCount}");
            if (fbxMesh.vertexCount != vrmMesh.vertexCount)
            {
                // 頂点を 1 対 1 で比べられないので、候補の重みを FBX に当て、VRM の各頂点から最も近い FBX の頂点までの
                // 距離の RMS を比べる。最も小さい候補が、焼き込まれた値に近い。
                var fbxNames = Enumerable.Range(0, fbxMesh.blendShapeCount).Select(s => fbxMesh.GetBlendShapeName(s)).ToList();
                Debug.Log($"[Outfit] FBX のブレンドシェイプ: {string.Join("、", fbxNames)}");
                for (var i = 0; i < vrmMesh.blendShapeCount; i++) vrmBody.SetBlendShapeWeight(i, 0);
                var vrmPoints = BakeWorld(vrmBody);
                var candidates = new (string label, (string name, float weight)[] weights)[]
                {
                    ("すべて 0", new (string, float)[0]),
                    ("Breast_big 100", new[] { ("Breast_big", 100f) }),
                    ("Breast_big 100、Shrink_Shoulder 50", new[] { ("Breast_big", 100f), ("Shrink_Shoulder", 50f) }),
                    ("Breast_big 100、Foot_hill 50", new[] { ("Breast_big", 100f), ("Foot_hill", 50f) }),
                    ("Breast_big 100、Shrink_Shoulder 50、Foot_hill 50", new[] { ("Breast_big", 100f), ("Shrink_Shoulder", 50f), ("Foot_hill", 50f) }),
                };
                foreach (var (label, weights) in candidates)
                {
                    for (var i = 0; i < fbxMesh.blendShapeCount; i++) fbxBody.SetBlendShapeWeight(i, 0);
                    var missing = weights.Where(x => fbxNames.IndexOf(x.name) < 0).Select(x => x.name).ToList();
                    foreach (var (name, weight) in weights.Where(x => fbxNames.IndexOf(x.name) >= 0))
                        fbxBody.SetBlendShapeWeight(fbxNames.IndexOf(name), weight);
                    var fbxPoints = BakeWorld(fbxBody);
                    Debug.Log($"[Outfit] 候補「{label}」: 最も近い頂点までの距離の RMS {NearestRms(vrmPoints, fbxPoints) * 1000:F3} mm"
                        + (missing.Count > 0 ? $"（FBX に無い: {string.Join("、", missing)}）" : ""));
                }
                EditorApplication.Exit(0);
                return;
            }
            var n = fbxMesh.vertexCount;
            Vector3[] Bake(SkinnedMeshRenderer r)
            {
                var m = new Mesh();
                r.BakeMesh(m, true);
                var v = m.vertices;
                var mat = r.transform.localToWorldMatrix;
                for (var i = 0; i < v.Length; i++) v[i] = mat.MultiplyPoint3x4(v[i]);
                Object.DestroyImmediate(m);
                return v;
            }
            for (var i = 0; i < vrmMesh.blendShapeCount; i++) vrmBody.SetBlendShapeWeight(i, 0);
            for (var i = 0; i < fbxMesh.blendShapeCount; i++) fbxBody.SetBlendShapeWeight(i, 0);
            var target = Bake(vrmBody);
            var baseFbx = Bake(fbxBody);
            var shapes = fbxMesh.blendShapeCount;
            var deltas = new Vector3[shapes][];
            for (var s = 0; s < shapes; s++)
            {
                fbxBody.SetBlendShapeWeight(s, 100);
                var b = Bake(fbxBody);
                fbxBody.SetBlendShapeWeight(s, 0);
                deltas[s] = new Vector3[n];
                for (var i = 0; i < n; i++) deltas[s][i] = b[i] - baseFbx[i];
            }
            // 正規方程式 A w = b（A = D^T D、b = D^T r）。r は VRM と FBX の差。
            var r0 = new Vector3[n];
            for (var i = 0; i < n; i++) r0[i] = target[i] - baseFbx[i];
            var a = new double[shapes, shapes + 1];
            for (var p = 0; p < shapes; p++)
            {
                for (var q = p; q < shapes; q++)
                {
                    double sum = 0;
                    for (var i = 0; i < n; i++) sum += Vector3.Dot(deltas[p][i], deltas[q][i]);
                    a[p, q] = sum;
                    a[q, p] = sum;
                }
                double rhs = 0;
                for (var i = 0; i < n; i++) rhs += Vector3.Dot(deltas[p][i], r0[i]);
                a[p, shapes] = rhs;
            }
            var w = Solve(a, shapes);
            double before = 0, after = 0;
            for (var i = 0; i < n; i++)
            {
                var fit = Vector3.zero;
                for (var s = 0; s < shapes; s++) fit += deltas[s][i] * (float)w[s];
                before += r0[i].sqrMagnitude;
                after += (r0[i] - fit).sqrMagnitude;
            }
            Debug.Log($"[Outfit] 頂点の差の RMS: 当てはめる前 {System.Math.Sqrt(before / n) * 1000:F3} mm、"
                + $"当てはめたあと {System.Math.Sqrt(after / n) * 1000:F3} mm");
            var names = Enumerable.Range(0, shapes).Select(s => fbxMesh.GetBlendShapeName(s)).ToArray();
            var significant = Enumerable.Range(0, shapes).Where(s => System.Math.Abs(w[s]) > 0.02)
                .Select(s => $"{names[s]} {w[s] * 100:F1}");
            Debug.Log($"[Outfit] 当てはめた重み（2 以上）: {string.Join("、", significant)}");
            EditorApplication.Exit(0);
        }

        static Vector3[] BakeWorld(SkinnedMeshRenderer r)
        {
            var m = new Mesh();
            r.BakeMesh(m, true);
            var v = m.vertices;
            var mat = r.transform.localToWorldMatrix;
            for (var i = 0; i < v.Length; i++) v[i] = mat.MultiplyPoint3x4(v[i]);
            Object.DestroyImmediate(m);
            return v;
        }

        // 5 mm の格子で近くの頂点だけを探す。
        static double NearestRms(Vector3[] from, Vector3[] to)
        {
            const float cell = 0.005f;
            var grid = new System.Collections.Generic.Dictionary<Vector3Int, System.Collections.Generic.List<Vector3>>();
            Vector3Int Key(Vector3 p) => new Vector3Int(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));
            foreach (var p in to)
            {
                var k = Key(p);
                if (!grid.TryGetValue(k, out var list)) grid[k] = list = new System.Collections.Generic.List<Vector3>();
                list.Add(p);
            }
            double sum = 0;
            foreach (var p in from)
            {
                var k = Key(p);
                var best = float.MaxValue;
                for (var radius = 1; radius <= 8 && best == float.MaxValue; radius *= 2)
                {
                    for (var x = -radius; x <= radius; x++)
                    for (var y = -radius; y <= radius; y++)
                    for (var z = -radius; z <= radius; z++)
                    {
                        if (!grid.TryGetValue(k + new Vector3Int(x, y, z), out var list)) continue;
                        foreach (var q in list) best = Mathf.Min(best, (p - q).sqrMagnitude);
                    }
                }
                sum += best == float.MaxValue ? (8 * cell) * (8 * cell) : best;
            }
            return System.Math.Sqrt(sum / from.Length);
        }

        static double[] Solve(double[,] a, int n)
        {
            // 重みが決まらない（使われないブレンドシェイプ）行を安定させるため、対角に小さい値を足す。
            for (var i = 0; i < n; i++) a[i, i] += 1e-9;
            for (var col = 0; col < n; col++)
            {
                var pivot = Enumerable.Range(col, n - col).OrderByDescending(r => System.Math.Abs(a[r, col])).First();
                for (var k = 0; k <= n; k++) (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
                var d = a[col, col];
                if (System.Math.Abs(d) < 1e-15) continue;
                for (var k = col; k <= n; k++) a[col, k] /= d;
                for (var r = 0; r < n; r++)
                {
                    if (r == col) continue;
                    var f = a[r, col];
                    if (f == 0) continue;
                    for (var k = col; k <= n; k++) a[r, k] -= f * a[col, k];
                }
            }
            var w = new double[n];
            for (var i = 0; i < n; i++) w[i] = a[i, n];
            return w;
        }

        // Xvfb の中の画面ありのエディタで実行する（-executeMethod）。lilToon のマテリアルの Inspector（lilToon の ShaderGUI）だけを、
        // 画面いっぱいのウィンドウに描く。Xvfb にはウィンドウマネージャーが無く、ドックされた Inspector が小さく、ほかのウィンドウと
        // 重なるためである。「MToon(VRM)に変換」のボタンは、lilToon が描くボタンを、Xvfb の中の xdotool で押す。
        public static void OpenLilToonInspector()
        {
            var window = EditorWindow.GetWindow<LilToonInspectorWindow>(true, "Outfit lilToon");
            window.materialPath = System.Environment.GetCommandLineArgs().SkipWhile(a => a != "-outfitMaterial").Skip(1).FirstOrDefault() ?? OutfitConvert.LilToonMaterialPath;
            window.position = new Rect(0, 0, 1600, 1200);
            window.ShowUtility();
            window.Focus();
            Debug.Log("[Outfit] lilToon の Inspector のウィンドウを開いた");
        }
    }

    public sealed class LilToonInspectorWindow : EditorWindow
    {
        public string materialPath;
        MaterialEditor editor;
        bool logged;
        bool loggedPending;

        void OnGUI()
        {
            if (editor == null)
            {
                var material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                // MaterialEditor は、Inspector で開いた状態（isVisible）でないと、プロパティを描かない。
                UnityEditorInternal.InternalEditorUtility.SetIsInspectorExpanded(material, true);
                editor = (MaterialEditor)Editor.CreateEditor(material);
            }
            var isRepaint = Event.current.type == EventType.Repaint;
            EditorGUILayout.LabelField($"Outfit lilToon: {materialPath}");
            // スクロールビューは使わない（Xvfb のソフトウェア描画で、中身が表示されなかった）。
            var start = EditorGUILayout.GetControlRect(false, 1);
            editor.PropertiesGUI();
            var end = EditorGUILayout.GetControlRect(false, 1);

            if (!logged && isRepaint)
            {
                logged = true;
                Debug.Log($"[Outfit] lilToon の Inspector を描いた（isVisible {editor.isVisible}、高さ {end.y - start.y:F0}、ウィンドウ {position}、シェーダー {((Material)editor.target).shader.name}、ShaderGUI {editor.customShaderGUI?.GetType().FullName ?? "無し"}）");
            }
        }

        // 描き直しは、既定ではマウスの移動では起きない。lilToon の GUI は最初の描画で準備だけを行うので、定期的に描き直す。
        void OnInspectorUpdate()
        {
            Repaint();
            // lilToon の CreateMToonMaterial は、AssetDatabase.CreateAsset のあとでテクスチャと色を設定するので、ディスクの .mat は
            // 既定値のままになる。Unity の File > Save Project と同じ AssetDatabase.SaveAssets を、変換が終わってから呼ぶ。
            if (!OutfitConvert.IsConverted(materialPath))
            {
                var pending = AssetDatabase.LoadAssetAtPath<Material>(OutfitConvert.MToonPathOf(materialPath));
                if (pending != null && !loggedPending)
                {
                    loggedPending = true;
                    Debug.Log($"[Outfit] 変換の完了を待っている: _MainTex {pending.GetTexture("_MainTex")?.name ?? "無し"}、_Color {pending.GetColor("_Color")}");
                }
                return;
            }
            var mtoon = AssetDatabase.LoadAssetAtPath<Material>(OutfitConvert.MToonPathOf(materialPath));
            AssetDatabase.SaveAssets();
            Debug.Log($"[Outfit] MToon のマテリアルを保存した: {OutfitConvert.MToonPathOf(materialPath)}（シェーダー {mtoon.shader.name}、"
                + $"_MainTex {mtoon.GetTexture("_MainTex")?.name}、_ShadeTexture {mtoon.GetTexture("_ShadeTexture")?.name}、"
                + $"_BumpMap {mtoon.GetTexture("_BumpMap")?.name}、キーワード {string.Join(",", mtoon.shaderKeywords)}、renderQueue {mtoon.renderQueue}）");
            EditorApplication.Exit(0);
        }

        void OnDestroy()
        {
            if (editor != null) DestroyImmediate(editor);
        }
    }
}
