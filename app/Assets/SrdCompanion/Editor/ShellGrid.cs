using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 寝室の壁と床と同じ材質の、同じアトラスの領域を同じ実寸で貼った、四角形の格子のメッシュ。寝室を外へ続けるのと、キッチンの壁と床に使う。
    // サブメッシュは寝室と同じ並び（0: BuildingA の床、1: BuildingB の壁）。
    sealed class ShellGrid
    {
        // アトラスの領域（UV）と、それが表す実寸（m）。寝室の三角形の UV と頂点から求めた値。
        // 寝室の壁は、v が上へ行くほど減り、x = 2.546 の柱の左右で、アトラスの領域を貼りなおしている（右は v が 0.006 ずれる）。
        static readonly Rect WallUv = new Rect(0.608f, 0.992f, 0.347f, -0.346f);
        static readonly Rect WallUvRight = new Rect(0.608f, 0.986f, 0.347f, -0.346f);
        static readonly Vector2 WallTile = new Vector2(0.347f / 0.1183f, 0.346f / 0.1183f);
        static readonly Vector2 WallOrigin = new Vector2(-0.39f, 0.115f);
        public static readonly Vector2 WallOriginRight = new Vector2(2.546f, 0.115f);
        static readonly Rect FloorUv = new Rect(0.439f, 0.640f, 0.248f, 0.298f);
        static readonly Vector2 FloorTile = new Vector2(5.44f, 6.51f);

        readonly List<Vector3> positions = new();
        readonly List<Vector3> normals = new();
        readonly List<Vector2> uvs = new();

        public int Count => positions.Count / 4;

        // x と z の範囲。
        public void Floor(float x0, float x1, float z0, float z1, float y, List<int> triangles) =>
            Add(x0, x1, z0, z1, FloorTile, FloorUv, Vector2.zero, false, (x, z) => new Vector3(x, y, z), Vector3.up, triangles, true);

        // x と y の範囲。表は +z。
        public void Wall(float x0, float x1, float y0, float y1, float z, bool right, List<int> triangles) =>
            Add(x0, x1, y0, y1, WallTile, right ? WallUvRight : WallUv, right ? WallOriginRight : WallOrigin, true, (x, y) => new Vector3(x, y, z), Vector3.forward, triangles, false);

        void Add(float u0, float u1, float w0, float w1, Vector2 tile, Rect uvRect, Vector2 origin, bool mirror, Func<float, float, Vector3> at, Vector3 normal, List<int> triangles, bool horizontal)
        {
            for (var column = Mathf.FloorToInt((u0 - origin.x) / tile.x); origin.x + column * tile.x < u1; column++)
                for (var row = Mathf.FloorToInt((w0 - origin.y) / tile.y); origin.y + row * tile.y < w1; row++)
                {
                    var (gu, gw) = (origin.x + column * tile.x, origin.y + row * tile.y);
                    var (a0, a1) = (Mathf.Max(u0, gu), Mathf.Min(u1, gu + tile.x));
                    var (b0, b1) = (Mathf.Max(w0, gw), Mathf.Min(w1, gw + tile.y));
                    if (a1 - a0 < 1e-4f || b1 - b0 < 1e-4f) continue;
                    // 壁のアトラスの領域は、端どうしの明るさがつながらない。同じ向きに繰り返すと継ぎ目が縦線になるので、1 枚ごとに折り返す。
                    float Fold(float t, int cell) => mirror && (cell & 1) != 0 ? 1f - t : t;
                    Vector2 Uv(float p, float q) => new Vector2(uvRect.x + Fold((p - gu) / tile.x, column) * uvRect.width, uvRect.y + Fold((q - gw) / tile.y, row) * uvRect.height);
                    var i = positions.Count;
                    foreach (var (p, q) in new[] { (a0, b0), (a1, b0), (a1, b1), (a0, b1) })
                    {
                        positions.Add(at(p, q));
                        normals.Add(normal);
                        uvs.Add(Uv(p, q));
                    }
                    // 表の向き: 床と蓋は +y、壁は +z を向く三角形の巻き方にする。
                    if (horizontal) triangles.AddRange(new[] { i, i + 2, i + 1, i, i + 3, i + 2 });
                    else triangles.AddRange(new[] { i, i + 1, i + 2, i, i + 2, i + 3 });
                }
        }

        public Mesh Build(string name, List<int> floor, List<int> wall, string path)
        {
            var mesh = new Mesh { name = name, indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(floor, 0);
            mesh.SetTriangles(wall, 1);
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }
    }
}
