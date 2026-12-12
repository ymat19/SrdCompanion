// CI から呼ぶ iOS ビルド（-executeMethod SrdCompanion.Editor.BuildIOS.Build、e2e 用のシミュレータ版は BuildIOS.BuildSimulator）。
// プロジェクト設定・URP・シーンをここで整えるので、Unity エディタで手作業の設定は要らない。
// 引数: -customBuildPath（Xcode プロジェクトの出力先）、-buildVersion、-buildNumber（CI は渡さず、署名の前に Info.plist に入れる）。接続の既定値はワークフローが Assets/Resources/SrdcDefaults.json に書く
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif

namespace SrdCompanion.Editor
{
    public static class BuildIOS
    {
        public const string BundleId = "com.ymat19.srdcompanion";
        const string ScenePath = "Assets/Scenes/Main.unity";
        const string AvatarPath = "Assets/Avatar/avatar.vrm";
        // アバターごとの設定（任意。CI が unity/Avatars/<id>/profile.json を VRM と一緒に置く。形は AvatarProfile）
        const string AvatarProfilePath = "Assets/Avatar/avatar.json";
        // 表情・身振りの語彙（agent/vocabulary.yaml を CI が JSON にして置く）。アバター設定の意図の名前を照らす
        const string VocabularyPath = "Assets/Avatar/vocabulary.json";
        // 取り込んだアバターに手を加えた Prefab Variant（元の VRM は変えない。Assets/Avatar は gitignore 済みで CI が毎回作る）
        const string AvatarVariantPath = "Assets/Avatar/avatar.prefab";
        // 設定の表情を足した VRM10Object（取り込んだものの複製。Variant の Vrm10Instance はこれを指す）
        const string AvatarVrmObjectPath = "Assets/Avatar/avatar.vrm10.asset";
        // 着せた衣装のメッシュ（ボーンの付け替えでバインドポーズを作り直した複製）とマテリアル
        const string OutfitAssetDir = "Assets/Avatar/Outfits";
        const string UrpAssetPath = "Assets/Settings/URP.asset";
        const string PanelSettingsPath = "Assets/Settings/SrdcPanelSettings.asset";
        const string HudUxmlPath = "Assets/UI/SrdcHud.uxml";
        const string ThemePath = "Assets/UI/SrdcTheme.tss";
        // 背景の部屋（RoomLayout）。椅子は Kenney Furniture Kit（CC0、Assets/Room/chairModernCushion-LICENSE.txt）。生成物は Assets/Room/Generated（gitignore 済み、CI が毎回作る）
        const string ChairPath = "Assets/Room/chairModernCushion.glb";
        const string RoomDir = "Assets/Room/Generated";
        const string RoomPrefabPath = RoomDir + "/room.prefab";
        // Kenney の家具はメートルではない（この椅子は座面 0.24、背もたれの上 0.46）。座面が 0.45 m になる倍率で実寸にする
        const float ChairSeatHeightUnits = 0.24f;
        const float ChairMetersPerUnit = 0.45f / ChairSeatHeightUnits;
        // 椅子の向き。Kenney の椅子は背もたれが glTF の -Z 側にあり、UniGLTF は取り込みで Z を反転するので、Unity では +Z（部屋の奥）が背もたれになる
        const float ChairYaw = 0f;
        // パステルの壁紙（縦縞の2色）、横の壁は少し暗く、床は淡いベージュ。手前と奥の明るさの差を小さくする（Sony のクロストーク対策）
        static readonly Color WallpaperA = new Color(0.97f, 0.86f, 0.89f);
        static readonly Color WallpaperB = new Color(0.99f, 0.92f, 0.94f);
        const float SideWallShade = 0.94f;
        static readonly Color FloorColor = new Color(0.93f, 0.89f, 0.84f);
        static readonly Color ChairFrameColor = new Color(0.90f, 0.91f, 0.94f);
        static readonly Color ChairCushionColor = new Color(0.76f, 0.90f, 0.84f);
        // 奥の壁の幅に入る縦縞の組の数（横の壁は奥行きの比で合わせる）
        const float StripesAcrossBackWall = 6f;
        const string SrdManagerPrefab = "Assets/SRDisplayUnityPlugin/Runtime/Prefabs/PortraitSRDisplayManager.prefab";

        /// <summary>コマンドライン引数（-name 値）。game-ci/unity-builder が -customBuildPath、-buildVersion を渡す</summary>
        static string Arg(string name, string fallback)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "-" + name && !string.IsNullOrEmpty(args[i + 1])) return args[i + 1];
            return fallback;
        }

        /// <summary>
        /// アバターの VRM（CI が Assets/Avatar に置く。どの VRM でもよい）を、UniVRM のエディタ用インポーターで URP の素材として取り込み、
        /// アバター設定（Assets/Avatar/avatar.json、任意）の調整を入れた Prefab Variant を返す。
        /// アプリはこれをシーンから参照して置くので、素材・シェーダー・テクスチャは普通のアセットとしてビルドに入る。
        /// </summary>
        static GameObject EnsureAvatar(out string credit)
        {
            // UniVRM の .vrm インポーター（UniVRM10.VrmScriptedImporter）の設定を、シリアライズされた値として書く
            // （その型は UniVRM のエディタ用アセンブリにあり、自動参照されないため）
            var importer = AssetImporter.GetAtPath(AvatarPath);
            if (importer == null || importer.GetType().Name != "VrmScriptedImporter")
                throw new BuildFailedException($"アバターの VRM が無いか、UniVRM のインポーターで取り込まれていない: {AvatarPath} ({importer?.GetType().Name})");
            const int UniversalRenderPipeline = 2; // UniGLTF.ImporterRenderPipelineTypes.UniversalRenderPipeline
            var so = new SerializedObject(importer);
            var migrate = so.FindProperty("MigrateToVrm1");
            var pipeline = so.FindProperty("RenderPipeline");
            if (!migrate.boolValue || pipeline.intValue != UniversalRenderPipeline)
            {
                // VRM 0.x も 1.0 に移行して取り込む（表情・LookAt・揺れもの・メタが 1.0 の形にそろう）
                migrate.boolValue = true;
                pipeline.intValue = UniversalRenderPipeline;
                so.ApplyModifiedPropertiesWithoutUndo();
                importer.SaveAndReimport();
            }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPath);
            var vrm = prefab != null ? prefab.GetComponent<UniVRM10.Vrm10Instance>() : null;
            if (vrm == null)
                throw new BuildFailedException($"アバターを VRM として取り込めない: {AvatarPath}");
            var profile = AvatarProfile.Load(AvatarProfilePath);
            if (profile.intents.Count > 0 || profile.tail != null)
            {
                if (!File.Exists(VocabularyPath)) throw new BuildFailedException($"語彙が無い: {VocabularyPath}（CI が agent/vocabulary.yaml から作る）");
                profile.CheckNames(Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(VocabularyPath)), AvatarProfilePath);
            }
            credit = string.IsNullOrWhiteSpace(profile.credit) ? AvatarProfile.CreditFromMeta(vrm.Vrm?.Meta) : profile.credit.Trim();
            Debug.Log($"avatar: {AvatarPath} -> {prefab.name}, credit: {credit}");
            return CreateAvatarVariant(prefab, profile);
        }

        /// <summary>
        /// 取り込んだアバターの Prefab Variant を作り、アバター設定を入れる。
        /// 部品と揺れものを外し（Unity 2022.2 からの GameObject の削除のオーバーライド）、見た目の固定値を入れ、
        /// 設定の表情を VRM 1.0 の表情（標準の差し替えとカスタム表情）として足し、意図の対応表（AvatarStyle）としっぽ（TailMotion）を付ける。
        /// Variant には差分だけが入り、外したメッシュはシーンから参照されない。設定に書いた名前が VRM に無ければビルドを止める。
        /// </summary>
        static GameObject CreateAvatarVariant(GameObject imported, AvatarProfile profile)
        {
            AssetDatabase.DeleteAsset(AvatarVariantPath);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(imported);
            try
            {
                foreach (var name in profile.removeObjects)
                {
                    var part = instance.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
                    if (part == null) throw new BuildFailedException($"アバター設定の removeObjects「{name}」が VRM に無い");
                    UnityEngine.Object.DestroyImmediate(part.gameObject);
                }

                var vrm = instance.GetComponent<UniVRM10.Vrm10Instance>();
                int removedSprings = 0, removedJoints = 0;
                foreach (var prefix in profile.removeSpringBoneJointPrefixes)
                {
                    int springs = vrm.SpringBone.Springs.RemoveAll(s => s.Joints.Any(j => j != null && j.name.StartsWith(prefix)));
                    if (springs == 0) throw new BuildFailedException($"アバター設定の removeSpringBoneJointPrefixes「{prefix}」に当たる揺れものが VRM に無い");
                    var joints = instance.GetComponentsInChildren<UniVRM10.VRM10SpringBoneJoint>(true)
                        .Where(j => j.name.StartsWith(prefix)).ToArray();
                    foreach (var joint in joints) UnityEngine.Object.DestroyImmediate(joint);
                    removedSprings += springs;
                    removedJoints += joints.Length;
                }
                if (removedSprings > 0) PrefabUtility.RecordPrefabInstancePropertyModifications(vrm);

                foreach (var bind in profile.staticShapes)
                    foreach (var (renderer, index) in FindShapes(instance, bind))
                    {
                        renderer.SetBlendShapeWeight(index, bind.weight * 100f);
                        PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                    }
                if (profile.expressions.Length > 0)
                {
                    vrm.Vrm = CreateVrmObject(instance, vrm.Vrm, profile);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(vrm);
                }
                CheckExpressions(vrm.Vrm, profile);
                AddStyle(instance, profile);
                AddTail(instance, profile);
                AddOutfits(instance, vrm, profile);

                var variant = PrefabUtility.SaveAsPrefabAsset(instance, AvatarVariantPath, out bool saved);
                if (!saved || variant == null) throw new BuildFailedException($"アバターの Prefab Variant を保存できない: {AvatarVariantPath}");
                Debug.Log($"avatar: {AvatarVariantPath} (removed {profile.removeObjects.Length} object(s), {removedSprings} spring(s), {removedJoints} joint(s); " +
                    $"{profile.expressions.Length} expression(s), {profile.intents.Count} intent(s), tail: {profile.tail?.root ?? "none"})");
                return variant;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        /// <summary>shape を持つメッシュと番号。mesh を省略したらその shape を持つ全メッシュ。1つも無ければビルドを止める</summary>
        static List<(SkinnedMeshRenderer, int)> FindShapes(GameObject root, AvatarProfile.BindDef bind)
        {
            var found = new List<(SkinnedMeshRenderer, int)>();
            foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (r.sharedMesh == null || (!string.IsNullOrEmpty(bind.mesh) && r.name != bind.mesh)) continue;
                int index = r.sharedMesh.GetBlendShapeIndex(bind.shape);
                if (index >= 0) found.Add((r, index));
            }
            if (found.Count == 0) throw new BuildFailedException($"アバター設定の shape「{bind.shape}」{(string.IsNullOrEmpty(bind.mesh) ? "" : $"（{bind.mesh}）")}が VRM に無い");
            return found;
        }

        static string RelativePath(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (; t != null && t != root; t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        /// <summary>
        /// 取り込んだ VRM10Object を複製し、設定の表情を VRM 1.0 の表情として足す（UniVRM の表情の仕組みそのまま。
        /// まばたき・口・視線の override も標準どおり効く）。name が標準の表情名ならその表情を差し替え、それ以外はカスタム表情。
        /// </summary>
        static UniVRM10.VRM10Object CreateVrmObject(GameObject instance, UniVRM10.VRM10Object source, AvatarProfile profile)
        {
            AssetDatabase.DeleteAsset(AvatarVrmObjectPath);
            var obj = UnityEngine.Object.Instantiate(source);
            obj.name = source.name;
            AssetDatabase.CreateAsset(obj, AvatarVrmObjectPath);
            foreach (var def in profile.expressions)
            {
                var clip = ScriptableObject.CreateInstance<UniVRM10.VRM10Expression>();
                clip.name = def.name;
                clip.MorphTargetBindings = def.binds
                    .SelectMany(b => FindShapes(instance, b).Select(f => new UniVRM10.MorphTargetBinding
                    {
                        RelativePath = RelativePath(instance.transform, f.Item1.transform),
                        Index = f.Item2,
                        Weight = Mathf.Clamp01(b.weight),
                    }))
                    .ToArray();
                clip.OverrideBlink = Override(def.overrideBlink);
                clip.OverrideMouth = Override(def.overrideMouth);
                clip.OverrideLookAt = Override(def.overrideLookAt);
                clip.IsBinary = def.isBinary;
                AssetDatabase.AddObjectToAsset(clip, obj);
                if (TryPreset(def.name, out var preset))
                    obj.Expression.AddClip(preset, clip);
                else
                {
                    obj.Expression.CustomClips.RemoveAll(c => c != null && c.name == def.name);
                    obj.Expression.CustomClips.Add(clip);
                }
            }
            EditorUtility.SetDirty(obj);
            AssetDatabase.SaveAssets();
            return obj;
        }

        static UniGLTF.Extensions.VRMC_vrm.ExpressionOverrideType Override(string value) => value switch
        {
            "block" => UniGLTF.Extensions.VRMC_vrm.ExpressionOverrideType.block,
            "blend" => UniGLTF.Extensions.VRMC_vrm.ExpressionOverrideType.blend,
            _ => UniGLTF.Extensions.VRMC_vrm.ExpressionOverrideType.none,
        };

        static bool TryPreset(string name, out UniVRM10.ExpressionPreset preset) =>
            Enum.TryParse(name, true, out preset) && preset != UniVRM10.ExpressionPreset.custom;

        /// <summary>意図が指す表情が VRM（足した表情を含む）に有るか確かめる。無ければビルドを止める</summary>
        static void CheckExpressions(UniVRM10.VRM10Object vrm, AvatarProfile profile)
        {
            var presets = new HashSet<UniVRM10.ExpressionPreset>();
            var customs = new HashSet<string>();
            foreach (var (preset, clip) in vrm.Expression.Clips)
            {
                if (clip == null) continue;
                if (preset == UniVRM10.ExpressionPreset.custom) customs.Add(clip.name);
                else presets.Add(preset);
            }
            foreach (var name in profile.ReferencedExpressions())
            {
                bool ok = TryPreset(name, out var preset) ? presets.Contains(preset) : customs.Contains(name);
                if (!ok) throw new BuildFailedException($"アバター設定の intents が指す表情「{name}」が VRM にも expressions にも無い");
            }
        }

        /// <summary>意図の対応表をアバターに付ける（AvatarExpression が読む）</summary>
        static void AddStyle(GameObject instance, AvatarProfile profile)
        {
            if (profile.intents.Count == 0) return;
            var style = instance.AddComponent<AvatarStyle>();
            style.dozeAfterSeconds = profile.dozeAfterSeconds;
            style.intents = profile.intents.Select(kv => new AvatarStyle.Intent
            {
                key = kv.Key,
                face = kv.Value.face,
                silentMouth = kv.Value.silentMouth,
                effect = kv.Value.effect,
                effectSeconds = kv.Value.effectSeconds,
                seconds = kv.Value.seconds,
                weight = kv.Value.weight,
            }).ToList();
        }

        /// <summary>しっぽ: 根元から子を1本ずつたどって節にし（_end は除く）、振り方を入れる</summary>
        static void AddTail(GameObject instance, AvatarProfile profile)
        {
            if (profile.tail == null) return;
            var root = instance.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == profile.tail.root)
                ?? throw new BuildFailedException($"アバター設定の tail.root「{profile.tail.root}」が VRM に無い");
            var bones = new List<Transform>();
            for (var t = root; t != null && !t.name.EndsWith("_end"); t = t.childCount > 0 ? t.GetChild(0) : null) bones.Add(t);
            var tail = instance.AddComponent<SrdCompanion.Motion.TailMotion>();
            tail.bones = bones.ToArray();
            tail.phaseLag = profile.tail.phaseLag;
            tail.poses = profile.tail.poses.Select(kv => new SrdCompanion.Motion.TailMotion.Pose
            {
                key = kv.Key,
                amplitude = kv.Value.amplitude,
                frequency = kv.Value.frequency,
                lift = kv.Value.lift,
            }).ToList();
        }

        /// <summary>
        /// 服: VRM 本体の服とアバター設定の衣装を同じ Variant に入れ、AvatarOutfit を付ける（実行時に会話で切り替える）。
        /// 衣装のモデル（FBX）はアバターと同名のボーンに付け替えて着せる（AvatarTools や Modular Avatar と同じ同名ボーンへの統合）。
        /// アバターに無い骨（リボンなど）は親の同名ボーンの下へ移す。マテリアルはアバターの MToon10 を複製してテクスチャだけ差し替える。
        /// </summary>
        static void AddOutfits(GameObject instance, UniVRM10.Vrm10Instance vrm, AvatarProfile profile)
        {
            if (profile.outfits.Length == 0) return;
            Directory.CreateDirectory(OutfitAssetDir);
            var component = instance.AddComponent<AvatarOutfit>();
            component.defaultOutfit = profile.defaultOutfit;
            foreach (var def in profile.outfits)
            {
                var outfit = new AvatarOutfit.Outfit { id = def.id, label = def.label };
                if (!string.IsNullOrEmpty(def.model)) outfit.show = DressOutfit(instance, vrm, def);
                outfit.hide = def.hide.Select(name =>
                    (instance.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name)
                        ?? throw new BuildFailedException($"服「{def.id}」の hide「{name}」が VRM に無い")).gameObject).ToArray();
                outfit.shapes = def.shapes.SelectMany(b => FindShapes(instance, b).Select(f =>
                    new AvatarOutfit.Shape { renderer = f.Item1, index = f.Item2, weight = b.weight * 100f })).ToArray();
                outfit.meshes = def.trimCovered.Select(name => TrimCovered(instance, def, outfit, name)).ToArray();
                component.outfits.Add(outfit);
            }
            Debug.Log($"avatar: outfits {string.Join(", ", profile.outfits.Select(o => o.id))} (default {profile.defaultOutfit})");
        }

        static GameObject[] DressOutfit(GameObject instance, UniVRM10.Vrm10Instance vrm, AvatarProfile.OutfitDef def)
        {
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(def.model)
                ?? throw new BuildFailedException($"服「{def.id}」のモデルが無い: {def.model}（CI が {def.package} を展開する）");
            var material = OutfitMaterial(instance, def);
            var bones = new Dictionary<string, Transform>();
            foreach (var t in instance.GetComponentsInChildren<Transform>(true)) bones[t.name] = t;

            var dress = UnityEngine.Object.Instantiate(model);
            dress.transform.SetParent(instance.transform, false);
            try
            {
                // 配布元の Prefab に付いている、このプロジェクトに無いスクリプト（VRChat の PhysBone など）は外す
                foreach (var t in dress.GetComponentsInChildren<Transform>(true))
                    GameObjectUtility.RemoveMonoBehavioursWithMissingScript(t.gameObject);
                // アバターに無い骨は、親の同名ボーンの下へ（ワールドの位置のまま）移す。子は一緒に動く
                var renderers = dress.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                foreach (var t in dress.GetComponentsInChildren<Transform>(true).ToArray())
                {
                    if (t == dress.transform || bones.ContainsKey(t.name) || renderers.Any(r => r.transform == t)) continue;
                    if (t.parent == null || !bones.TryGetValue(t.parent.name, out var parent) || parent.IsChildOf(dress.transform)) continue;
                    t.SetParent(parent, true);
                    foreach (var c in t.GetComponentsInChildren<Transform>(true)) bones[c.name] = c;
                }
                var shown = new List<GameObject>();
                foreach (var r in renderers)
                {
                    var newBones = r.bones.Select(b => b == null ? null : bones.TryGetValue(b.name, out var t) && !t.IsChildOf(dress.transform) ? t
                        : throw new BuildFailedException($"服「{def.id}」のボーン「{b.name}」がアバターに無い")).ToArray();
                    // バインドポーズをアバターのボーンで作り直す（衣装とアバターは同じ休みの姿勢）
                    var mesh = UnityEngine.Object.Instantiate(r.sharedMesh);
                    var toWorld = r.transform.localToWorldMatrix;
                    mesh.bindposes = newBones.Select(b => b == null ? Matrix4x4.identity : b.worldToLocalMatrix * toWorld).ToArray();
                    var meshPath = $"{OutfitAssetDir}/{def.id}_{r.name}.asset";
                    AssetDatabase.DeleteAsset(meshPath);
                    AssetDatabase.CreateAsset(mesh, meshPath);
                    var root = r.rootBone != null && bones.TryGetValue(r.rootBone.name, out var rb) ? rb : vrm.transform;
                    // 描画範囲（rootBone から見た箱）も作り直す
                    var toRoot = root.worldToLocalMatrix * toWorld;
                    var vertices = mesh.vertices;
                    var bounds = new Bounds(toRoot.MultiplyPoint3x4(vertices[0]), Vector3.zero);
                    foreach (var v in vertices) bounds.Encapsulate(toRoot.MultiplyPoint3x4(v));
                    r.sharedMesh = mesh;
                    r.bones = newBones;
                    r.rootBone = root;
                    r.localBounds = bounds;
                    r.sharedMaterials = Enumerable.Repeat(material, r.sharedMaterials.Length).ToArray();
                    r.name = $"Outfit_{def.id}_{r.name}";
                    r.transform.SetParent(instance.transform, true);
                    r.gameObject.SetActive(false);
                    shown.Add(r.gameObject);
                }
                AddOutfitSprings(vrm, bones, def);
                return shown.ToArray();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(dress);
            }
        }

        /// <summary>
        /// 服に隠れる体のポリゴンを消したメッシュを作る（AAO の Remove Mesh By Mask / Box と同じ、服の下の体を消すやり方）。
        /// 休みの姿勢で服のメッシュを MeshCollider にし、体の各頂点から法線の向きと 30° 傾けた4方向へ coverDistance まで光線を飛ばす。
        /// 5本とも服に当たる頂点を「隠れている」とし、3頂点とも隠れている三角形だけを消す。頂点は消さないのでブレンドシェイプはそのまま使える。
        /// </summary>
        static AvatarOutfit.MeshSwap TrimCovered(GameObject instance, AvatarProfile.OutfitDef def, AvatarOutfit.Outfit outfit, string bodyName)
        {
            var all = instance.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var body = all.FirstOrDefault(r => r.name == bodyName)
                ?? throw new BuildFailedException($"服「{def.id}」の trimCovered「{bodyName}」が VRM に無い");
            var covers = outfit.show.SelectMany(g => g.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                .Concat(def.coverMeshes.Select(name => all.FirstOrDefault(r => r.name == name)
                    ?? throw new BuildFailedException($"服「{def.id}」の coverMeshes「{name}」が VRM に無い")))
                .ToArray();
            var scene = EditorSceneManager.NewPreviewScene();
            var hitBackfaces = Physics.queriesHitBackfaces;
            try
            {
                foreach (var r in covers)
                {
                    // 着ていない服（ほかの服のメッシュ）は非表示のままなので、焼くあいだだけ出す
                    var active = r.gameObject.activeSelf;
                    r.gameObject.SetActive(true);
                    var baked = new Mesh();
                    r.BakeMesh(baked, true);
                    r.gameObject.SetActive(active);
                    var go = new GameObject("cover");
                    SceneManager.MoveGameObjectToScene(go, scene);
                    go.transform.SetPositionAndRotation(r.transform.position, r.transform.rotation);
                    go.AddComponent<MeshCollider>().sharedMesh = baked;
                }
                Physics.SyncTransforms();
                Physics.queriesHitBackfaces = true;
                var physics = scene.GetPhysicsScene();

                var bodyBaked = new Mesh();
                body.BakeMesh(bodyBaked, true);
                var toWorld = Matrix4x4.TRS(body.transform.position, body.transform.rotation, Vector3.one);
                var vertices = bodyBaked.vertices;
                var normals = bodyBaked.normals;
                var covered = new bool[vertices.Length];
                for (int i = 0; i < vertices.Length; i++)
                {
                    var p = toWorld.MultiplyPoint3x4(vertices[i]);
                    var n = toWorld.MultiplyVector(normals[i]).normalized;
                    var side = Vector3.Cross(n, Mathf.Abs(n.y) < 0.99f ? Vector3.up : Vector3.right).normalized;
                    covered[i] = true;
                    for (int k = 0; k < 5 && covered[i]; k++)
                    {
                        var dir = k == 0 ? n : Quaternion.AngleAxis(30f, Quaternion.AngleAxis(90f * k, n) * side) * n;
                        covered[i] = physics.Raycast(p + dir * 1e-4f, dir, out _, def.coverDistance);
                    }
                }

                var mesh = UnityEngine.Object.Instantiate(body.sharedMesh);
                mesh.name = $"{body.sharedMesh.name}_{def.id}";
                int removed = 0, total = 0;
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    var tris = mesh.GetTriangles(sub);
                    var kept = new List<int>(tris.Length);
                    for (int t = 0; t < tris.Length; t += 3)
                    {
                        total++;
                        if (covered[tris[t]] && covered[tris[t + 1]] && covered[tris[t + 2]]) { removed++; continue; }
                        kept.Add(tris[t]); kept.Add(tris[t + 1]); kept.Add(tris[t + 2]);
                    }
                    mesh.SetTriangles(kept, sub, false);
                }
                var path = $"{OutfitAssetDir}/{def.id}_{body.name}_trimmed.asset";
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.CreateAsset(mesh, path);
                Debug.Log($"avatar: outfit {def.id}: {body.name} hides {removed}/{total} triangle(s) under {covers.Length} mesh(es)");
                return new AvatarOutfit.MeshSwap { renderer = body, mesh = mesh };
            }
            finally
            {
                Physics.queriesHitBackfaces = hitBackfaces;
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        /// <summary>アバターのメッシュの MToon10 を複製し、衣装のテクスチャ（最大の大きさ、iOS は ASTC 6x6）に差し替える</summary>
        static Material OutfitMaterial(GameObject instance, AvatarProfile.OutfitDef def)
        {
            var like = instance.GetComponentsInChildren<Renderer>(true).FirstOrDefault(r => r.name == def.materialLike)
                ?? throw new BuildFailedException($"服「{def.id}」の materialLike「{def.materialLike}」が VRM に無い");
            var baseTex = OutfitTexture(def.baseTexture, def);
            var shadeTex = string.IsNullOrEmpty(def.shadeTexture) ? baseTex : OutfitTexture(def.shadeTexture, def);
            var material = new Material(like.sharedMaterial) { name = $"Outfit_{def.id}" };
            // MToon10 の基本色とかげ色のテクスチャ（UniVRM の MToon10Properties の名前。色や陰影の設定は複製元のまま）
            material.SetTexture("_MainTex", baseTex);
            material.SetTexture("_ShadeTex", shadeTex);
            var path = $"{OutfitAssetDir}/{def.id}.mat";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(material, path);
            return material;
        }

        static Texture2D OutfitTexture(string path, AvatarProfile.OutfitDef def)
        {
            if (AssetImporter.GetAtPath(path) is not TextureImporter importer) throw new BuildFailedException($"服「{def.id}」のテクスチャが無い: {path}");
            importer.maxTextureSize = def.textureMaxSize;
            importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings
            {
                name = "iPhone",
                overridden = true,
                maxTextureSize = def.textureMaxSize,
                format = TextureImporterFormat.ASTC_6x6,
            });
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        /// <summary>衣装の骨に VRM 1.0 の揺れものを足す。前方一致の骨のうち親が当たらないものを根元に、子を1本ずつたどる</summary>
        static void AddOutfitSprings(UniVRM10.Vrm10Instance vrm, Dictionary<string, Transform> bones, AvatarProfile.OutfitDef def)
        {
            foreach (var sd in def.springs)
            {
                var roots = bones.Values.Distinct().Where(t => t.name.StartsWith(sd.jointPrefix, StringComparison.Ordinal) && (t.parent == null || !t.parent.name.StartsWith(sd.jointPrefix, StringComparison.Ordinal))).ToArray();
                if (roots.Length == 0) throw new BuildFailedException($"服「{def.id}」の揺れもの「{sd.jointPrefix}」に当たる骨が無い");
                var colliders = string.IsNullOrEmpty(sd.collidersLike) ? null
                    : vrm.SpringBone.Springs.FirstOrDefault(s => s.Joints.Any(j => j != null && j.name.StartsWith(sd.collidersLike)))?.ColliderGroups;
                foreach (var root in roots)
                {
                    var spring = new UniVRM10.Vrm10InstanceSpringBone.Spring($"{def.id}_{root.name}");
                    for (var t = root; t != null; t = t.childCount > 0 ? t.GetChild(0) : null)
                    {
                        var joint = t.gameObject.AddComponent<UniVRM10.VRM10SpringBoneJoint>();
                        joint.m_stiffnessForce = sd.stiffness;
                        joint.m_gravityPower = sd.gravityPower;
                        joint.m_dragForce = sd.dragForce;
                        joint.m_jointRadius = sd.radius;
                        spring.Joints.Add(joint);
                    }
                    if (colliders != null) spring.ColliderGroups.AddRange(colliders);
                    vrm.SpringBone.Springs.Add(spring);
                }
            }
            PrefabUtility.RecordPrefabInstancePropertyModifications(vrm);
        }

        [MenuItem("SrdCompanion/Configure Project")]
        public static void Configure()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS)
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);

            PlayerSettings.companyName = "ymat19";
            PlayerSettings.productName = "SrdCompanion";
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, BundleId);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.iOS, ScriptingImplementation.IL2CPP);
            // IL2CPP が出す C++ を減らす（ジェネリクスを共有する）。Mac での C++ コンパイルが CI の大半を占めるので短くなる
            PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.iOS, Il2CppCodeGeneration.OptimizeSize);
            PlayerSettings.bundleVersion = Arg("buildVersion", "0.1.0");
            PlayerSettings.iOS.buildNumber = Arg("buildNumber", "1");
            // SpeechAnalyzer は iOS 26 から
            PlayerSettings.iOS.targetOSVersionString = "26.0";
            PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
            // 署名は CI の fastlane match が用意する配布用証明書とプロファイルで手動署名する（自動署名は実行ごとに証明書を作るので使わない）
            PlayerSettings.iOS.appleEnableAutomaticSigning = false;
            PlayerSettings.iOS.appleDeveloperTeamID = "GQS8X89U4M";
            PlayerSettings.iOS.microphoneUsageDescription = "話しかけた声を聞き取るためにマイクを使います。";
            PlayerSettings.iOS.allowHTTPDownload = true; // LAN 内のバックエンドは http
            // 起動時の Unity ロゴは出さない（Unity 6 は Personal でも消せる）
            PlayerSettings.SplashScreen.show = false;
            PlayerSettings.SplashScreen.showUnityLogo = false;
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.Portrait;
            PlayerSettings.SetGraphicsAPIs(BuildTarget.iOS, new[] { GraphicsDeviceType.Metal });
            PlayerSettings.colorSpace = ColorSpace.Linear;

            EnsureUrp();
            EnsureAvatar(out var avatarCredit); // URP を設定した後に取り込む
            EnsureSrdSettings();
            EnsureSentry();
            EnsurePanelSettings();
            EnsureRoom();
            EnsureScene(avatarCredit);
            AssetDatabase.SaveAssets();
        }

        static void EnsureUrp()
        {
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(UrpAssetPath);
            if (asset == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UrpAssetPath));
                var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(renderer, "Assets/Settings/URP_Renderer.asset");
                asset = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(asset, UrpAssetPath);
            }
            GraphicsSettings.defaultRenderPipeline = asset;
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = asset;
            }
        }

        /// <summary>ELF-MN1 がないときも終了せず、端末の画面で動かす</summary>
        static void EnsureSrdSettings()
        {
            const string path = "Assets/Resources/SRDProjectSettings.asset";
            var settings = AssetDatabase.LoadAssetAtPath<SRD.Utils.SRDProjectSettings>(path);
            if (settings == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                settings = ScriptableObject.CreateInstance<SRD.Utils.SRDProjectSettings>();
                settings.MultiDisplayMode = SRD.Utils.SRDProjectSettings.MultiSRDMode.SingleDisplay;
                settings.NumberOfDisplays = 1;
                settings.PositionChangeTime = 3f;
                AssetDatabase.CreateAsset(settings, path);
            }
            settings.RunWithoutSpatialRealityDisplay = false;
            settings.BehaviorWhenNoSRDisplay = SRD.Utils.SRDProjectSettings.BehaviorOptionWhenNoSRDisplay.RunWithDisabled;
            EditorUtility.SetDirty(settings);
        }

        /// <summary>画面の表示（UI Toolkit）の Panel Settings。アセットとしてビルドに入れる（UI と文字のシェーダーはこれが参照して残す）</summary>
        static void EnsurePanelSettings()
        {
            var panel = AssetDatabase.LoadAssetAtPath<PanelSettings>(PanelSettingsPath);
            if (panel == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PanelSettingsPath));
                panel = ScriptableObject.CreateInstance<PanelSettings>();
                AssetDatabase.CreateAsset(panel, PanelSettingsPath);
            }
            panel.themeStyleSheet = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(ThemePath)
                ?? throw new BuildFailedException($"テーマが無い: {ThemePath}");
            // iOS のポイント（約 1/160 インチ）と USS の 1px を揃える
            panel.scaleMode = PanelScaleMode.ConstantPhysicalSize;
            panel.referenceDpi = 160;
            panel.fallbackDpi = 160;
            EditorUtility.SetDirty(panel);
            // ディスクに書いておく。シーンを開くと使われていないアセットは解放され、手元の参照は消えた物を指す
            // （それをシーンに入れると参照が空で保存され、実行時に UI が出ない）
            AssetDatabase.SaveAssets();
        }

        /// <summary>
        /// Sentry Unity SDK の設定 asset（SDK が Resources から読む）。送り先などは SrdcSentryConfig がコードで決める。
        /// 発話や返答の本文は送らないので、スクリーンショットや画面の階層も付けない。
        /// </summary>
        static void EnsureSentry()
        {
            var path = Sentry.Unity.ScriptableSentryUnityOptions.GetConfigPath();
            var configPath = Sentry.Unity.SentryOptionsConfiguration.GetAssetPath(nameof(SrdcSentryConfig));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var config = AssetDatabase.LoadAssetAtPath<SrdcSentryConfig>(configPath);
            if (config == null)
            {
                config = ScriptableObject.CreateInstance<SrdcSentryConfig>();
                AssetDatabase.CreateAsset(config, configPath);
            }
            var options = AssetDatabase.LoadAssetAtPath<Sentry.Unity.ScriptableSentryUnityOptions>(path);
            if (options == null)
            {
                options = ScriptableObject.CreateInstance<Sentry.Unity.ScriptableSentryUnityOptions>();
                AssetDatabase.CreateAsset(options, path);
            }
            options.Enabled = true;
            // DSN が空だと SDK の iOS 後処理が sentry-cocoa を入れない（ネイティブのクラッシュを拾えない）。既定のホストで入れておき、
            // 実行時に SrdcSentryConfig.Configure が接続先のホストに差し替える（ネイティブも実行時に初期化される）
            options.Dsn = SrdcSentryConfig.DsnFor(SrdcSentryConfig.DefaultHost);
            options.CaptureInEditor = false;
            options.OptionsConfiguration = config;
            options.SendDefaultPii = false;
            options.AttachScreenshot = false;
            options.AttachViewHierarchy = false;
            options.EnableOfflineCaching = true;
            options.IosNativeSupportEnabled = true;
            EditorUtility.SetDirty(options);
        }

        /// <summary>
        /// 背景の部屋の Prefab を作る: 単位箱の床と壁（URP の Unlit。光の向きで奥の壁が暗くならないように、面ごとの色で奥行きを出す）と椅子1脚。
        /// 箱の寸法とアバターとの並びは実行時に RoomLayout が決める
        /// </summary>
        static RoomLayout EnsureRoom()
        {
            var chairModel = AssetDatabase.LoadAssetAtPath<GameObject>(ChairPath)
                ?? throw new BuildFailedException($"椅子のモデルが無いか、glTF として取り込めない: {ChairPath}");
            var unlit = Shader.Find("Universal Render Pipeline/Unlit")
                ?? throw new BuildFailedException("URP の Unlit シェーダーが無い");
            AssetDatabase.DeleteAsset(RoomDir);
            Directory.CreateDirectory(RoomDir);

            var wallpaper = CreateWallpaper(RoomDir + "/wallpaper.png");
            float boxDepthToWidth = Mathf.Tan(25f * Mathf.Deg2Rad) * 2f; // ELF-MN1 の箱の奥行き / 幅（高さ 2:幅 1 のパネルを 25 度傾けたもの）
            var backWall = CreateMaterial(unlit, RoomDir + "/wall-back.mat", Color.white, wallpaper, StripesAcrossBackWall);
            var sideWall = CreateMaterial(unlit, RoomDir + "/wall-side.mat", Color.white * SideWallShade, wallpaper, StripesAcrossBackWall * boxDepthToWidth);
            var floor = CreateMaterial(unlit, RoomDir + "/floor.mat", FloorColor, null, 1);
            var chairFrame = CreateMaterial(unlit, RoomDir + "/chair-frame.mat", ChairFrameColor, null, 1);
            var chairCushion = CreateMaterial(unlit, RoomDir + "/chair-cushion.mat", ChairCushionColor, null, 1);

            var root = new GameObject("Room");
            try
            {
                var layout = root.AddComponent<RoomLayout>();
                var shell = new GameObject("Shell").transform;
                shell.SetParent(root.transform, false);
                // Unity の Quad は -Z 側から見える。単位箱（x -0.5〜0.5、y 0〜1、z 0〜1。手前が z 0）の床・奥・左右に、内側を向けて置く
                AddQuad(shell, "Floor", new Vector3(0, 0, 0.5f), Quaternion.Euler(90, 0, 0), floor);
                AddQuad(shell, "BackWall", new Vector3(0, 0.5f, 1), Quaternion.identity, backWall);
                AddQuad(shell, "LeftWall", new Vector3(-0.5f, 0.5f, 0.5f), Quaternion.Euler(0, -90, 0), sideWall);
                AddQuad(shell, "RightWall", new Vector3(0.5f, 0.5f, 0.5f), Quaternion.Euler(0, 90, 0), sideWall);
                layout.shell = shell;

                // 椅子は足元の中心を原点にし、背もたれを +Z（奥）に向ける
                var chair = new GameObject("Chair").transform;
                chair.SetParent(root.transform, false);
                var model = (GameObject)PrefabUtility.InstantiatePrefab(chairModel);
                model.transform.SetParent(chair, false);
                model.transform.localRotation = Quaternion.Euler(0, ChairYaw, 0);
                var renderers = model.GetComponentsInChildren<Renderer>();
                if (renderers.Length == 0) throw new BuildFailedException($"椅子のモデルにメッシュが無い: {ChairPath}");
                foreach (var r in renderers)
                {
                    r.sharedMaterials = r.sharedMaterials.Select(m =>
                        m != null && m.name.StartsWith("metal") ? chairFrame :
                        m != null && m.name.StartsWith("carpet") ? chairCushion :
                        throw new BuildFailedException($"椅子のマテリアル「{m?.name}」の色が決まっていない")).ToArray();
                    r.shadowCastingMode = ShadowCastingMode.Off;
                }
                var bounds = renderers[0].bounds;
                foreach (var r in renderers) bounds.Encapsulate(r.bounds);
                model.transform.localPosition = -new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
                layout.chair = chair;
                layout.chairSize = bounds.size;
                layout.chairMetersPerUnit = ChairMetersPerUnit;
                layout.seatHeight = ChairSeatHeightUnits;

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, RoomPrefabPath, out bool saved);
                if (!saved || prefab == null) throw new BuildFailedException($"部屋の Prefab を保存できない: {RoomPrefabPath}");
                Debug.Log($"room: {RoomPrefabPath} (chair {bounds.size} units, {ChairMetersPerUnit:F3} m/unit)");
                return prefab.GetComponent<RoomLayout>();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>壁紙: 2色の縦縞を1組にした小さなテクスチャ（横に繰り返して貼る）</summary>
        static Texture2D CreateWallpaper(string path)
        {
            const int width = 32;
            var tex = new Texture2D(width, 4, TextureFormat.RGBA32, false);
            for (int x = 0; x < width; x++)
                for (int y = 0; y < 4; y++)
                    tex.SetPixel(x, y, x < width / 2 ? WallpaperA : WallpaperB);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.wrapMode = TextureWrapMode.Repeat;
            importer.filterMode = FilterMode.Bilinear;
            importer.sRGBTexture = true;
            importer.mipmapEnabled = true;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        static Material CreateMaterial(Shader shader, string path, Color color, Texture2D texture, float tilingX)
        {
            var mat = new Material(shader);
            mat.SetColor("_BaseColor", color);
            if (texture != null)
            {
                mat.SetTexture("_BaseMap", texture);
                mat.SetTextureScale("_BaseMap", new Vector2(tilingX, 1));
            }
            AssetDatabase.CreateAsset(mat, path);
            return mat;
        }

        static void AddQuad(Transform parent, string name, Vector3 position, Quaternion rotation, Material material)
        {
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name;
            UnityEngine.Object.DestroyImmediate(quad.GetComponent<Collider>());
            quad.transform.SetParent(parent, false);
            quad.transform.localPosition = position;
            quad.transform.localRotation = rotation;
            var renderer = quad.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
        }

        static void EnsureScene(string avatarCredit)
        {
            if (!File.Exists(ScenePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefab);
                if (prefab == null) throw new BuildFailedException($"Sony プラグインがない: {SrdManagerPrefab}");
                var manager = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);

                var light = new GameObject("Directional Light").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(30, 160, 0);

                var appObject = new GameObject("CompanionApp");
                var srd = manager.GetComponent<SRD.Core.PortraitSRDManager>();
                // 接続は DisplayModeController が行う。プレハブのインスタンスへの変更は記録しないとシーンに保存されない
                srd.IsAutoConnectEnabled = false;
                PrefabUtility.RecordPrefabInstancePropertyModifications(srd);
                var display = appObject.AddComponent<DisplayModeController>();
                display.srdManager = srd;
                var voice = appObject.AddComponent<VoiceSession>();
                var app = appObject.AddComponent<CompanionApp>();
                app.voice = voice;
                app.srdManager = srd;
                app.displayMode = display;

                EditorSceneManager.SaveScene(scene, ScenePath);
            }
            // アバターはシーンから参照する（素材・シェーダー・テクスチャがビルドの依存として入る）
            var opened = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var companion = opened.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<CompanionApp>(true)).FirstOrDefault();
            if (companion == null) throw new BuildFailedException($"{ScenePath} に CompanionApp が無い");
            // 作った Prefab はシーンを開いた後にパスから読む（開く前に持っていた参照は、シーンを開くときに解放されている。HUD の Panel Settings と同じ）
            companion.avatarPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarVariantPath)
                ?? throw new BuildFailedException($"アバターの Prefab が無い: {AvatarVariantPath}");
            companion.roomPrefab = AssetDatabase.LoadAssetAtPath<RoomLayout>(RoomPrefabPath)
                ?? throw new BuildFailedException($"部屋の Prefab が無い: {RoomPrefabPath}");
            EditorUtility.SetDirty(companion);
            // ELF-MN1 への接続は DisplayModeController が手動接続で行う（Sony の自動接続は切る）
            foreach (var srdInScene in opened.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<SRD.Core.PortraitSRDManager>(true)))
            {
                srdInScene.IsAutoConnectEnabled = false;
                PrefabUtility.RecordPrefabInstancePropertyModifications(srdInScene);
            }
            EnsureHud(companion, avatarCredit);
            EditorSceneManager.SaveScene(opened);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        }

        /// <summary>画面の表示: CompanionApp の子に UIDocument を置き、CompanionHud につなぐ</summary>
        static void EnsureHud(CompanionApp companion, string avatarCredit)
        {
            // シーンを開いた後にパスから読む（開く前に持っていた参照は解放されている）
            var panel = AssetDatabase.LoadAssetAtPath<PanelSettings>(PanelSettingsPath)
                ?? throw new BuildFailedException($"Panel Settings が無い: {PanelSettingsPath}");
            var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(HudUxmlPath)
                ?? throw new BuildFailedException($"画面の表示が無い: {HudUxmlPath}");
            var hud = companion.GetComponent<CompanionHud>();
            if (hud == null) hud = companion.gameObject.AddComponent<CompanionHud>();
            if (hud.document == null)
            {
                var go = new GameObject("Hud");
                go.transform.SetParent(companion.transform, false);
                hud.document = go.AddComponent<UIDocument>();
            }
            hud.document.panelSettings = panel;
            hud.document.visualTreeAsset = tree;
            hud.avatarCredit = avatarCredit;
            EditorUtility.SetDirty(hud.document);
            EditorUtility.SetDirty(hud);
        }

        /// <summary>書き出し先: -customBuildPath（game-ci/unity-builder が渡す）、無ければ Build/iOS</summary>
        static string Output() => Arg("customBuildPath", "Build/iOS");

        static bool Report(string label, BuildReport report)
        {
            var s = report.summary;
            Debug.Log($"{label} build {s.result}: {s.totalErrors} errors, {s.totalSize} bytes, {s.totalTime}");
            if (s.result == BuildResult.Succeeded) return true;
            foreach (var m in report.steps.SelectMany(st => st.messages).Where(m => m.type == LogType.Error || m.type == LogType.Exception))
                Debug.LogError(m.content);
            return false;
        }

        static BuildReport BuildDevice() => BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = Output(),
            target = BuildTarget.iOS,
            options = BuildOptions.None,
        });

        /// <summary>CI の入口: 実機用の Xcode プロジェクトだけ</summary>
        public static void Build()
        {
            Configure();
            EditorApplication.Exit(Report("Device", BuildDevice()) ? 0 : 1);
        }

        /// <summary>CI の入口: e2e テスト用のシミュレータ版だけ（実機用とは別のジョブで書き出す）</summary>
        public static void BuildSimulator()
        {
            Configure();
            EditorApplication.Exit(Report("Simulator", BuildSimulatorPlayer()) ? 0 : 1);
        }

        /// <summary>
        /// 同じ設定・同じシーンで iOS シミュレータ用の Xcode プロジェクトを書き出す（e2e テスト用）。
        /// e2e 用のフック（スクリプト定義 SRDC_E2E）はこのビルドにだけ入る。
        /// Sony プラグインのネイティブライブラリは実機用なので、このビルドでは外し、その関数を何もしない関数で埋める
        /// （シミュレータには ELF-MN1 がつながらない）。終わったら元に戻す。
        /// </summary>
        static BuildReport BuildSimulatorPlayer()
        {
            var excluded = new System.Collections.Generic.List<PluginImporter>();
            const string stubPath = "Assets/Plugins/iOS/SrdcSimulatorStubs.c";
            try
            {
                foreach (var importer in PluginImporter.GetAllImporters())
                {
                    if (!importer.assetPath.StartsWith("Assets/SRDisplayUnityPlugin/") || !importer.isNativePlugin) continue;
                    if (!importer.GetCompatibleWithPlatform(BuildTarget.iOS)) continue;
                    importer.SetCompatibleWithPlatform(BuildTarget.iOS, false);
                    importer.SaveAndReimport();
                    excluded.Add(importer);
                    Debug.Log($"simulator: excluded {importer.assetPath}");
                }
                File.WriteAllText(stubPath, SonyStubs());
                AssetDatabase.ImportAsset(stubPath);

                PlayerSettings.iOS.sdkVersion = iOSSdkVersion.SimulatorSDK;
                PlayerSettings.iOS.simulatorSdkArchitecture = AppleMobileArchitectureSimulator.ARM64;
                return BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { ScenePath },
                    locationPathName = Output(),
                    target = BuildTarget.iOS,
                    options = BuildOptions.None,
                    extraScriptingDefines = new[] { "SRDC_E2E" },
                });
            }
            finally
            {
                PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
                foreach (var importer in excluded)
                {
                    importer.SetCompatibleWithPlatform(BuildTarget.iOS, true);
                    importer.SaveAndReimport();
                }
                AssetDatabase.DeleteAsset(stubPath);
            }
        }

        /// <summary>Sony プラグインの C# が DllImport で呼ぶ関数を、0 を返すだけの C 関数にする（シミュレータ用）</summary>
        static string SonyStubs()
        {
            var names = new System.Collections.Generic.SortedDictionary<string, string>();
            var decl = new System.Text.RegularExpressions.Regex(
                @"\[DllImport\((?<args>[^\]]*)\)\]\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|internal|protected|static|extern|unsafe|new)\s+)+(?<ret>[\w\.]+(?:\[\])?\*?)\s+(?<name>\w+)\s*\(");
            var entry = new System.Text.RegularExpressions.Regex(@"EntryPoint\s*=\s*""(?<e>[^""]+)""");
            foreach (var file in Directory.GetFiles("Assets/SRDisplayUnityPlugin", "*.cs", SearchOption.AllDirectories))
            {
                foreach (System.Text.RegularExpressions.Match m in decl.Matches(File.ReadAllText(file)))
                {
                    var e = entry.Match(m.Groups["args"].Value);
                    var name = e.Success ? e.Groups["e"].Value : m.Groups["name"].Value;
                    var ret = m.Groups["ret"].Value;
                    names[name] = ret == "void" ? "void" : ret == "float" || ret == "Single" ? "float" : ret == "double" || ret == "Double" ? "double" : "long";
                }
            }
            var sb = new System.Text.StringBuilder("// シミュレータ用の Sony プラグインの代わり（BuildIOS.BuildSimulator が作り、ビルド後に消す）\n");
            foreach (var kv in names)
                sb.Append(kv.Value == "void" ? $"void {kv.Key}(void) {{}}\n" : $"{kv.Value} {kv.Key}(void) {{ return 0; }}\n");
            Debug.Log($"simulator: {names.Count} Sony native functions stubbed");
            return sb.ToString();
        }

#if UNITY_IOS
        [PostProcessBuild(2000)]
        public static void PostProcess(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            var root = plist.root;
            root.SetString("NSSpeechRecognitionUsageDescription", "話しかけた声を端末の中で文字にするために音声認識を使います。");
            root.SetString("NSLocalNetworkUsageDescription", "同じネットワークにあるバックエンドに接続します。");
            root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
            var ats = root.values.ContainsKey("NSAppTransportSecurity") ? root["NSAppTransportSecurity"].AsDict() : root.CreateDict("NSAppTransportSecurity");
            ats.SetBoolean("NSAllowsLocalNetworking", true);
            // ELF-MN1 との通信（External accessory communication）
            var modes = root.values.ContainsKey("UIBackgroundModes") ? root["UIBackgroundModes"].AsArray() : root.CreateArray("UIBackgroundModes");
            if (!modes.values.Any(v => v.AsString() == "external-accessory")) modes.AddString("external-accessory");
            plist.WriteToFile(plistPath);

            // Swift プラグインのため
            var projPath = PBXProject.GetPBXProjectPath(path);
            var proj = new PBXProject();
            proj.ReadFromFile(projPath);
            var framework = proj.GetUnityFrameworkTargetGuid();
            proj.SetBuildProperty(framework, "SWIFT_VERSION", "5.0");
            proj.AddFrameworkToProject(framework, "Speech.framework", false);
            proj.AddFrameworkToProject(framework, "AVFAudio.framework", false);
            var main = proj.GetUnityMainTargetGuid();
            proj.SetBuildProperty(main, "ALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES", "YES");
            // 手動署名。プロファイルはアプリ本体だけに付ける（UnityFramework には付けない）。名前は fastlane match の既定。
            // シミュレータ版（e2e）は署名しないので付けない
            if (PlayerSettings.iOS.sdkVersion == iOSSdkVersion.DeviceSDK)
            {
                foreach (var t in new[] { main, framework })
                {
                    proj.SetBuildProperty(t, "CODE_SIGN_STYLE", "Manual");
                    proj.SetBuildProperty(t, "CODE_SIGN_IDENTITY", "Apple Distribution");
                    proj.SetBuildProperty(t, "CODE_SIGN_IDENTITY[sdk=iphoneos*]", "Apple Distribution");
                }
                proj.SetBuildProperty(main, "PROVISIONING_PROFILE_SPECIFIER", "match AppStore " + BundleId);
            }
            proj.WriteToFile(projPath);
        }
#endif
    }
}
