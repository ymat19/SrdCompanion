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
    // lilToon の変換は Inspector のボタンでしか実行できないので、そこだけオーナーが押す（設計書「2.」）。
    public static class OutfitConvert
    {
        public const string VrmPath = "Assets/Local/IMERIS.vrm";
        public const string AvatarPrefabPath = "Assets/Local/IMERIS.prefab";
        public const string MaidPrefabPath = "Assets/IMERIS_maid/Prefab/IMERIS_maid.prefab";
        public const string LilToonMaterialPath = "Assets/IMERIS_maid/Materials_lilToon/Imeris_maid.mat";
        public const string ScenePath = "Assets/Local/Outfit.unity";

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

            EditorSceneManager.SaveScene(scene, ScenePath);
            Debug.Log($"[Outfit] シーンを保存した: {ScenePath}");

            // Manual bake を試す。結果のオブジェクトは確認のあとに消す（マテリアルを MToon にしてから、もう一度 bake する）。
            var baked = nadena.dev.ndmf.AvatarProcessor.ManualProcessAvatar(avatar, GenericPlatform.Instance);
            var bakedHips = baked.GetComponentsInChildren<Transform>(true).Where(t => t.name == "Hips").ToList();
            var maidRenderers = baked.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.name.StartsWith("M_")).ToList();
            var outsideAvatarBones = maidRenderers.Sum(r => r.bones.Count(b => b != null && !b.IsChildOf(bakedHips.First().parent)));
            Debug.Log($"[Outfit] Manual bake: Hips の数 {bakedHips.Count}、メイド服のメッシュ {maidRenderers.Count} 個、"
                + $"素体の Armature の外にあるボーン {outsideAvatarBones} 本、"
                + $"メイド服のメッシュ [{string.Join(", ", maidRenderers.Select(r => $"{r.name}:{r.bones.Length}"))}]");
            Object.DestroyImmediate(baked);
            EditorApplication.Exit(0);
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

        // オーナーが GUI のエディタで実行する（-executeMethod）。lilToon のマテリアルを選び、Inspector に出す。
        public static void SelectLilToonMaterial()
        {
            var material = AssetDatabase.LoadAssetAtPath<Material>(LilToonMaterialPath);
            Selection.activeObject = material;
            EditorGUIUtility.PingObject(material);
            Debug.Log($"[Outfit] lilToon のマテリアルを選んだ: {LilToonMaterialPath}");
        }
    }
}
