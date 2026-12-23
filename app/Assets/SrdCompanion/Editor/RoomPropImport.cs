using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // tools/modeling が Blender で作った部屋の小物（FBX とテクスチャ）に、インポートの設定、マテリアル、プレハブを用意する。
    // モデルを作り直したら、メニューか -executeMethod SrdCompanion.Editor.RoomPropImport.Run で実行し、変わったファイルをコミットする。
    public static class RoomPropImport
    {
        public const string Directory = "Assets/SrdCompanion/Room/Props";

        [MenuItem("SrdCompanion/部屋の小物をインポートし直す")]
        public static void Run()
        {
            AssetDatabase.Refresh();
            foreach (var directory in AssetDatabase.GetSubFolders(Directory)) Import(directory);
            AssetDatabase.SaveAssets();
        }

        // 読書で持つ本の表紙（色ごとのアルベドと、共通の法線）。
        const string BookCover = "BookCover";

        static void Import(string directory)
        {
            var name = Path.GetFileName(directory);
            var path = $"{directory}/{name}";
            Texture2D Texture(string suffix, TextureImporterType type, bool srgb)
            {
                var importer = (TextureImporter)AssetImporter.GetAtPath($"{path}_{suffix}.png")
                    ?? throw new InvalidOperationException($"{path}_{suffix}.png がない");
                (importer.textureType, importer.sRGBTexture, importer.maxTextureSize, importer.anisoLevel) = (type, srgb, 1024, 4);
                importer.SaveAndReimport();
                return AssetDatabase.LoadAssetAtPath<Texture2D>(importer.assetPath);
            }
            if (name == BookCover)
            {
                foreach (var file in System.IO.Directory.GetFiles(directory, "*_Albedo.png"))
                {
                    var color = Path.GetFileName(file).Replace("_Albedo.png", "").Substring(name.Length + 1);
                    ImportCover($"{path}_{color}.mat", Texture($"{color}_Albedo", TextureImporterType.Default, true), Texture("Normal", TextureImporterType.NormalMap, false));
                }
                return;
            }
            var albedo = Texture("Albedo", TextureImporterType.Default, true);
            var normal = Texture("Normal", TextureImporterType.NormalMap, false);
            var metallic = Texture("MetallicSmoothness", TextureImporterType.Default, false);

            // 寝室の家具（FurnishedCabin）と同じ Standard シェーダーにして、光と影の当たり方をそろえる。
            var material = AssetDatabase.LoadAssetAtPath<Material>($"{path}.mat");
            if (material == null)
            {
                material = new Material(Shader.Find("Standard"));
                AssetDatabase.CreateAsset(material, $"{path}.mat");
            }
            material.SetTexture("_MainTex", albedo);
            material.SetTexture("_BumpMap", normal);
            material.SetTexture("_MetallicGlossMap", metallic);
            material.EnableKeyword("_NORMALMAP");
            material.EnableKeyword("_METALLICGLOSSMAP");
            // 光る面があるもの（ゲーム機の画面）だけ、発光のテクスチャがある。
            if (File.Exists($"{path}_Emission.png"))
            {
                material.SetTexture("_EmissionMap", Texture("Emission", TextureImporterType.Default, true));
                material.SetColor("_EmissionColor", Color.white);
                material.EnableKeyword("_EMISSION");
                material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
            }
            EditorUtility.SetDirty(material);
            // 布（Linen）は、既製のメッシュに貼るマテリアルだけで、FBX が無い。
            if (!File.Exists($"{path}.fbx")) return;

            var model = (ModelImporter)AssetImporter.GetAtPath($"{path}.fbx") ?? throw new InvalidOperationException($"{path}.fbx がない");
            (model.materialImportMode, model.animationType, model.importAnimation, model.isReadable) = (ModelImporterMaterialImportMode.None, ModelImporterAnimationType.None, false, true);
            (model.importNormals, model.importTangents) = (ModelImporterNormals.Import, ModelImporterTangents.CalculateMikk);
            model.SaveAndReimport();

            var instance = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>($"{path}.fbx"));
            try
            {
                instance.name = name;
                foreach (var renderer in instance.GetComponentsInChildren<Renderer>()) renderer.sharedMaterial = material;
                if (File.Exists($"{path}{HaloSuffix}.fbx")) AddHalo(instance.transform, path, Texture("Halo", TextureImporterType.Default, true));
                PrefabUtility.SaveAsPrefabAsset(instance, $"{path}.prefab");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
            Debug.Log($"[RoomPropImport] {name} のマテリアルとプレハブを用意した");
        }

        public const string HaloSuffix = "_Halo";

        // 電球のまわりのにじむ光。Bloom（Post Processing）は、画面全体を何度も描き直すので使わず、光る物が決まっているので、
        // 電球ごとの半透明の板で描く。シェーダーは、透明度を _Color で変えられる Unity の Sprites/Default。
        static void AddHalo(Transform parent, string path, Texture2D texture)
        {
            var file = $"{path}{HaloSuffix}";
            var material = AssetDatabase.LoadAssetAtPath<Material>($"{file}.mat");
            if (material == null)
            {
                material = new Material(Shader.Find("Sprites/Default"));
                AssetDatabase.CreateAsset(material, $"{file}.mat");
            }
            material.mainTexture = texture;
            EditorUtility.SetDirty(material);
            var model = (ModelImporter)AssetImporter.GetAtPath($"{file}.fbx");
            (model.materialImportMode, model.animationType, model.importAnimation) = (ModelImporterMaterialImportMode.None, ModelImporterAnimationType.None, false);
            model.SaveAndReimport();
            var halo = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>($"{file}.fbx"), parent, false);
            halo.name = Path.GetFileName(file);
            foreach (var renderer in halo.GetComponentsInChildren<Renderer>())
            {
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
        }

        // Standard シェーダーは裏面を描かないので、めくるページが裏から見えなくなる。本の元のマテリアルと同じ lilToon で、両面を描く。
        static void ImportCover(string path, Texture2D albedo, Texture2D normal)
        {
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("lilToon") ?? throw new InvalidOperationException("lilToon のシェーダーを読めない（Packages/manifest.json の jp.lilxyzw.liltoon）"));
                AssetDatabase.CreateAsset(material, path);
            }
            material.SetTexture("_MainTex", albedo);
            material.SetTexture("_BumpMap", normal);
            material.SetFloat("_UseBumpMap", 1f);
            material.SetFloat("_UseShadow", 1f);
            material.SetFloat("_Cull", 0f);
            // lilToon の既定の影の色は紫で、生成りの表紙が薄紫になる。
            material.SetColor("_ShadowColor", new Color(0.80f, 0.77f, 0.73f));
            material.SetColor("_Shadow2ndColor", new Color(0.66f, 0.63f, 0.60f));
            EditorUtility.SetDirty(material);
        }
    }
}
