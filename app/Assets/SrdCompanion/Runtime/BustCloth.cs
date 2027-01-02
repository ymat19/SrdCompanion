using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // ルームウェアのインナーのメッシュを、布と、肩紐、編み上げの紐などの部分に分けたもの。素材では、全部が 1 つのメッシュと 1 つのマテリアルに
    // なっているので、面のつながりで分ける。布は、三角形が最も多い部分である。
    sealed class BustCloth
    {
        // ブレンドシェイプ clothMorph を当てた位置。UV の境目で分かれた頂点を別々に扱うと裂けるので、同じ位置（0.01 mm 単位）の頂点は 1 つの点にする。
        public readonly List<Vector3> Positions = new();
        // 頂点ごとの、点の番号。
        public readonly int[] Point;
        // 点ごとの、部分の番号。
        public readonly int[] Parts;
        // 布の部分の番号。三角形が無いメッシュでは -1。
        public readonly int Cloth = -1;
        // 布の三角形。
        public readonly (Vector3 a, Vector3 b, Vector3 c)[] Faces = System.Array.Empty<(Vector3, Vector3, Vector3)>();

        public BustCloth(Mesh mesh, int morph)
        {
            var vertices = mesh.vertices;
            var deltas = new Vector3[vertices.Length];
            mesh.GetBlendShapeFrameVertices(morph, mesh.GetBlendShapeFrameCount(morph) - 1, deltas, null, null);
            var index = new Dictionary<Vector3Int, int>();
            Point = new int[vertices.Length];
            for (var i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i] + deltas[i];
                var key = Vector3Int.RoundToInt(p * 1e5f);
                if (!index.TryGetValue(key, out Point[i]))
                {
                    index[key] = Point[i] = Positions.Count;
                    Positions.Add(p);
                }
            }
            var triangles = mesh.triangles;
            Parts = Split(JacketWeights.Neighbors(triangles, Point, Positions.Count));
            if (triangles.Length == 0) return;
            var cloth = Enumerable.Range(0, triangles.Length / 3).GroupBy(t => Parts[Point[triangles[3 * t]]]).OrderByDescending(g => g.Count()).First();
            Cloth = cloth.Key;
            Faces = cloth.Select(t => (Positions[Point[triangles[3 * t]]], Positions[Point[triangles[3 * t + 1]]], Positions[Point[triangles[3 * t + 2]]])).ToArray();
        }

        static int[] Split(int[][] neighbors)
        {
            var parts = Enumerable.Repeat(-1, neighbors.Length).ToArray();
            var next = new Stack<int>();
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i] >= 0) continue;
                parts[i] = i;
                next.Push(i);
                while (next.Count > 0)
                    foreach (var j in neighbors[next.Pop()])
                    {
                        if (parts[j] >= 0) continue;
                        parts[j] = i;
                        next.Push(j);
                    }
            }
            return parts;
        }
    }
}
