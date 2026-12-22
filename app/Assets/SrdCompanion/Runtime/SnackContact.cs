using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    // 口より広いお菓子を口に入れる間、口の外の肌に入る部分を、肌の手前へ押し縮める。
    // ドーナツだけに使う。輪をかじると、口（幅は約 4 cm）の外の左右が必ず頬に刺さり、肌の線で切れて見えるため（Item 88）。
    // ほかの種類に使わないのは、押し縮めた分が、裂けた形や縮んだ形に見えたため。そちらは、塊を口に入る大きさに切りなおす（SnackCut）。
    // Weta Digital が「アリータ: バトル・エンジェル」で、かじるオレンジと顔の変形を、動きを付けたあとに形で直した方法と同じ考え方である
    // （https://beforesandafters.com/2019/03/20/she-eats-a-lot-during-this-film-you-know-giving-cg-characters-some-bite/）。
    // クリップごとの BlendShape に焼かないのは、実行時に首の角度（AvatarHeadPitch）と呼吸が加わり、口とお菓子の距離が数 mm 変わるため。
    [DefaultExecutionOrder(26000)]
    public sealed class SnackContact : MonoBehaviour
    {
        // 顔の高さの格子。口を中心に、Head の座標で左右と上下に Half ずつ。
        const float Half = 0.07f;
        const float Cell = 0.0025f;
        const int Size = 57;
        // 押し縮めた部分の厚み。奥にある頂点も重ねず、前後の順を保つ。
        const float Squash = 0.006f;
        const float Gap = 0.001f;
        // 口を開いたときに、閉じた顔よりこれ以上奥になる所を、口の穴とみなす。
        const float Opening = 0.004f;
        const string OpenShape = "あ";
        static readonly string[] OpenShapes = { "あ", "ワ", "jaw_morph_long" };

        Transform head;
        Vector3 mouth;
        SkinnedMeshRenderer body;
        SkinnedMeshRenderer snack;
        int openIndex;
        float[] closed;
        float[] open;
        Mesh mesh;
        Vector3[] rest;
        Vector3[] pressed;
        int[] boneOf;
        Matrix4x4[] bind;
        Transform[] bones;
        Matrix4x4[] toHead;
        Matrix4x4[] fromHead;
        bool dirty;

        public void Setup(Transform head, Vector3 mouth, SkinnedMeshRenderer body, SkinnedMeshRenderer snack)
        {
            (this.head, this.mouth, this.body, this.snack) = (head, mouth, body, snack);
            openIndex = body.sharedMesh.GetBlendShapeIndex(OpenShape);
            closed = Heights(0f);
            open = Heights(100f);
            mesh = Instantiate(snack.sharedMesh);
            mesh.MarkDynamic();
            rest = mesh.vertices;
            pressed = (Vector3[])rest.Clone();
            boneOf = System.Array.ConvertAll(mesh.boneWeights, w => w.boneIndex0);
            bind = mesh.bindposes;
            bones = snack.bones;
            toHead = new Matrix4x4[bones.Length];
            fromHead = new Matrix4x4[bones.Length];
            snack.sharedMesh = mesh;
        }

        void OnDestroy() => Destroy(mesh);

        void LateUpdate()
        {
            if (mesh == null || !snack.gameObject.activeInHierarchy) return;
            var touched = Vector3.Distance(snack.transform.position, head.TransformPoint(mouth)) < 0.3f && Press();
            if (!touched && !dirty) return;
            if (!touched) System.Array.Copy(rest, pressed, rest.Length);
            mesh.vertices = pressed;
            dirty = touched;
        }

        bool Press()
        {
            for (var b = 0; b < bones.Length; b++)
            {
                toHead[b] = head.worldToLocalMatrix * bones[b].localToWorldMatrix * bind[b];
                fromHead[b] = Mathf.Abs(toHead[b].determinant) > 1e-9f ? toHead[b].inverse : Matrix4x4.zero;
            }
            var opened = Mathf.Clamp01(body.GetBlendShapeWeight(openIndex) / 100f);
            var touched = false;
            for (var i = 0; i < rest.Length; i++)
            {
                pressed[i] = rest[i];
                var b = boneOf[i];
                if (fromHead[b].m33 == 0f) continue;
                var p = toHead[b].MultiplyPoint3x4(rest[i]);
                if (!Skin(p, opened, out var skin, out var inside) || inside >= 1f) continue;
                var over = p.z - (skin + Gap + Squash);
                if (over >= 0f || p.z < skin - Half) continue;
                p.z = Mathf.Lerp(skin + Gap + Squash * Mathf.Exp(over / Squash), p.z, inside);
                pressed[i] = fromHead[b].MultiplyPoint3x4(p);
                touched = true;
            }
            return touched;
        }

        // 顔の高さと、口の穴に入っている割合を、格子の間で補間して読む。
        bool Skin(Vector3 p, float opened, out float skin, out float inside)
        {
            skin = inside = 0f;
            var x = (p.x - mouth.x + Half) / Cell;
            var y = (p.y - mouth.y + Half) / Cell;
            if (x < 0f || y < 0f || x >= Size - 1 || y >= Size - 1) return false;
            var (i, j) = ((int)x, (int)y);
            var (u, v) = (x - i, y - j);
            for (var k = 0; k < 4; k++)
            {
                var at = i + (k & 1) + (j + (k >> 1)) * Size;
                if (float.IsNegativeInfinity(closed[at]) || float.IsNegativeInfinity(open[at])) return false;
                var weight = ((k & 1) == 0 ? 1f - u : u) * (k >> 1 == 0 ? 1f - v : v);
                var hole = closed[at] - open[at] > Opening;
                skin += weight * (hole ? closed[at] : Mathf.Lerp(closed[at], open[at], opened));
                if (hole) inside += weight;
            }
            return true;
        }

        // 口を閉じた顔と開いた顔の、正面から見える面の高さ（Head の座標の z）。
        float[] Heights(float weight)
        {
            var shapes = body.sharedMesh.blendShapeCount;
            var saved = new float[shapes];
            for (var i = 0; i < shapes; i++)
            {
                saved[i] = body.GetBlendShapeWeight(i);
                body.SetBlendShapeWeight(i, 0f);
            }
            foreach (var shape in OpenShapes) body.SetBlendShapeWeight(body.sharedMesh.GetBlendShapeIndex(shape), weight);
            var baked = new Mesh();
            body.BakeMesh(baked, true);
            for (var i = 0; i < shapes; i++) body.SetBlendShapeWeight(i, saved[i]);
            var points = new List<Vector3>();
            baked.GetVertices(points);
            var toHead = head.worldToLocalMatrix * body.transform.localToWorldMatrix;
            for (var i = 0; i < points.Count; i++) points[i] = toHead.MultiplyPoint3x4(points[i]);
            var triangles = baked.triangles;
            Destroy(baked);
            var heights = new float[Size * Size];
            System.Array.Fill(heights, float.NegativeInfinity);
            for (var t = 0; t < triangles.Length; t += 3) Raster(heights, points[triangles[t]], points[triangles[t + 1]], points[triangles[t + 2]]);
            return heights;
        }

        void Raster(float[] heights, Vector3 a, Vector3 b, Vector3 c)
        {
            float Column(float x) => (x - mouth.x + Half) / Cell;
            float Row(float y) => (y - mouth.y + Half) / Cell;
            var area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
            if (Mathf.Abs(area) < 1e-12f || Mathf.Max(a.z, b.z, c.z) < mouth.z - Half) return;
            var i1 = Mathf.Min(Size - 1, Mathf.FloorToInt(Column(Mathf.Max(a.x, b.x, c.x))));
            var j1 = Mathf.Min(Size - 1, Mathf.FloorToInt(Row(Mathf.Max(a.y, b.y, c.y))));
            for (var j = Mathf.Max(0, Mathf.CeilToInt(Row(Mathf.Min(a.y, b.y, c.y)))); j <= j1; j++)
            for (var i = Mathf.Max(0, Mathf.CeilToInt(Column(Mathf.Min(a.x, b.x, c.x)))); i <= i1; i++)
            {
                var x = i * Cell - Half + mouth.x;
                var y = j * Cell - Half + mouth.y;
                var u = ((b.x - x) * (c.y - y) - (c.x - x) * (b.y - y)) / area;
                var v = ((c.x - x) * (a.y - y) - (a.x - x) * (c.y - y)) / area;
                if (u < 0f || v < 0f || u + v > 1f) continue;
                heights[i + j * Size] = Mathf.Max(heights[i + j * Size], u * a.z + v * b.z + (1f - u - v) * c.z);
            }
        }
    }
}
