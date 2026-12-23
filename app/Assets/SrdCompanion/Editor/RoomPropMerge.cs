using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // いつも一緒に動き、一緒にフェードする小物を、1 つのメッシュと 1 つのマテリアルにまとめる。ELF-MN1 では、部屋をカメラ 4 台が描き、
    // さらに光と影のパスが加わるので、小物 1 つが 1 フレームに 8〜12 回の描画になる。
    // Unity の Static Batching は、マテリアルが同じ物しかまとめず、ベッドを出すときに動かす家具には使えないので採らない。
    public static class RoomPropMerge
    {
        static int count;

        // renderers の先頭に、残りをまとめる。マテリアルが違うときは、Standard シェーダーのテクスチャを 1 枚に並べる。
        public static void Merge(string directory, string name, Renderer[] renderers)
        {
            var target = renderers[0];
            var filters = renderers.Select(r => r.GetComponent<MeshFilter>()).ToArray();
            var materials = renderers.Select(r => r.sharedMaterials.Single()).ToArray();
            var regions = Enumerable.Repeat(new Rect(0f, 0f, 1f, 1f), renderers.Length).ToArray();
            if (materials.Distinct().Count() > 1)
            {
                var material = new Material(materials[0]);
                regions = Pack(material, materials, $"{directory}/{name}");
                AssetDatabase.CreateAsset(material, $"{directory}/{name}{count}.mat");
                target.sharedMaterial = material;
            }
            var parts = filters.Select((filter, i) =>
            {
                var part = UnityEngine.Object.Instantiate(ReadableMesh(filter.sharedMesh));
                if (regions[i].size != Vector2.one)
                {
                    if (part.uv.Any(uv => uv.x < 0f || uv.x > 1f || uv.y < 0f || uv.y > 1f)) throw new InvalidOperationException($"{renderers[i].name} の UV が 0〜1 の外にあり、テクスチャを並べられない");
                    part.uv = part.uv.Select(uv => regions[i].min + Vector2.Scale(uv, regions[i].size)).ToArray();
                }
                return new CombineInstance { mesh = part, transform = target.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix };
            }).ToArray();
            var mesh = new Mesh { name = name, indexFormat = parts.Sum(p => p.mesh.vertexCount) > 65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16 };
            mesh.CombineMeshes(parts);
            foreach (var part in parts) UnityEngine.Object.DestroyImmediate(part.mesh);
            AssetDatabase.CreateAsset(mesh, $"{directory}/{name}{count++}.asset");
            filters[0].sharedMesh = mesh;
            for (var i = 1; i < renderers.Length; i++)
            {
                UnityEngine.Object.DestroyImmediate(renderers[i]);
                UnityEngine.Object.DestroyImmediate(filters[i]);
            }
        }

        // FBX のメッシュは、Read/Write が切れていると、頂点を読めない。
        public static Mesh ReadableMesh(Mesh source)
        {
            var path = AssetDatabase.GetAssetPath(source);
            if (source.isReadable || AssetImporter.GetAtPath(path) is not ModelImporter importer) return source;
            var name = source.name;
            importer.isReadable = true;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().First(m => m.name == name);
        }

        static Rect[] Pack(Material material, Material[] sources, string path)
        {
            var cell = sources.Max(m => m.mainTexture.width);
            var columns = Mathf.CeilToInt(Mathf.Sqrt(sources.Length));
            var size = cell * columns;
            var regions = sources.Select((m, i) => new Rect(new Vector2(i % columns, i / columns) / columns, Vector2.one * m.mainTexture.width / size)).ToArray();
            void Texture(string property, string suffix, Color32 empty, TextureImporterType type, bool srgb)
            {
                if (sources.All(m => m.GetTexture(property) == null)) return;
                var sheet = new Texture2D(size, size, TextureFormat.RGBA32, false);
                sheet.SetPixels32(Enumerable.Repeat(empty, size * size).ToArray());
                for (var i = 0; i < sources.Length; i++)
                {
                    var source = sources[i].GetTexture(property);
                    if (source == null) continue;
                    var texture = new Texture2D(2, 2);
                    texture.LoadImage(File.ReadAllBytes(AssetDatabase.GetAssetPath(source)));
                    if (texture.width != sources[i].mainTexture.width || texture.height != texture.width) throw new InvalidOperationException($"{source.name} の大きさが、アルベドと違うか、正方形でない");
                    sheet.SetPixels32(i % columns * cell, i / columns * cell, texture.width, texture.height, texture.GetPixels32());
                    UnityEngine.Object.DestroyImmediate(texture);
                }
                var file = $"{path}_{suffix}.png";
                File.WriteAllBytes(file, sheet.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(sheet);
                AssetDatabase.ImportAsset(file);
                var importer = (TextureImporter)AssetImporter.GetAtPath(file);
                (importer.textureType, importer.sRGBTexture, importer.maxTextureSize, importer.anisoLevel) = (type, srgb, size, 4);
                importer.SaveAndReimport();
                material.SetTexture(property, AssetDatabase.LoadAssetAtPath<Texture2D>(file));
            }
            Texture("_MainTex", "Albedo", Color.black, TextureImporterType.Default, true);
            Texture("_BumpMap", "Normal", new Color32(128, 128, 255, 255), TextureImporterType.NormalMap, false);
            Texture("_MetallicGlossMap", "MetallicSmoothness", Color.clear, TextureImporterType.Default, false);
            Texture("_EmissionMap", "Emission", Color.black, TextureImporterType.Default, true);
            return regions;
        }
    }
}
