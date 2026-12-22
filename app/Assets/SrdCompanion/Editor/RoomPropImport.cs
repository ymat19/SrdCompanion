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
                PrefabUtility.SaveAsPrefabAsset(instance, $"{path}.prefab");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
            Debug.Log($"[RoomPropImport] {name} のマテリアルとプレハブを用意した");
        }
    }
}
