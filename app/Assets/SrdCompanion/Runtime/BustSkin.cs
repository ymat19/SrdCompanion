using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // 胸の揺れ骨が大きく曲がったときだけ、ルームウェアのインナーに隠れた、胸とその周りの肌を、内側へ引っ込める。引っ込めないと、肌が布の前に
    // 出る（listen の身振りでは、もとの大きさでも出る。大きさを変えると、踊る間にも出た）。いつも引っ込めないのと、上体の上側から見ている間は
    // 胸の間を引っ込めないのは、上から見下ろしたときに、胸元の布と肌の間が開いて見えるため。
    // 服に隠れる肌を引っ込めるブレンドシェイプは、VRChat 用のアバターで使われる方法だが、IMERIS_outfits.vrm の Imeris_body には、胸のものが
    // 無い。Unity と UniVRM にも、作る機能は無い。
    sealed class BustSkin
    {
        // 胸の前側などと、胸の間（左右の胸の向かい合う面と、そのあいだ）を、別に引っ込める。
        const string OuterShape = "SrdCompanion.BustSkin.Outer", CleftShape = "SrdCompanion.BustSkin.Cleft";
        // 引っ込める深さ（m）と、服から出ている肌からその深さになるまでの距離（m）。Fade を 0.045 にすると、上から見下ろしたときに、胸元の布と
        // 肌の間が大きく開く。胸の間を前側と同じ値にすると、listen の身振りの 0.8 倍と 0.9 倍で、斜めから見たときに肌が残る。
        const float Depth = 0.03f, Fade = 0.08f, CleftDepth = 0.04f, CleftFade = 0.06f;
        // 引っ込める範囲（m）。背の高さと、中心からの幅。端は、段が付かないよう、Blend と Side の幅をかけて 0 にする。
        // 脇は、外側を向く度合い（法線の左右の成分）でも減らす。脇まで引っ込めると、腕を上げたときに、服と体の間が開いて見える。
        const float Bottom = 0.9f, Top = 1.24f, Blend = 0.03f, SideFrom = 0.08f, SideTo = 0.11f, OutwardFrom = 0.3f, OutwardTo = 0.7f, Reach = 0.2f;
        // 肌が布に隠れているかを調べる距離（m）。Skin は法線の向き、Front は正面の向き。胸の間では、布が肌から離れて張るので、
        // 前を向いた肌は、正面の向きにも調べる。背中の肌を正面の向きに調べると、体を突き抜けて胸の布に当たる。
        const float Inside = 0.003f, Skin = 0.025f, Front = 0.12f;
        // 胸の間とみなす範囲。中央の側を向く度合い（法線の左右の成分）と、中央からの幅（m）。
        const float FacingFrom = 0.2f, FacingTo = 0.6f, MiddleFrom = 0.005f, MiddleTo = 0.02f;
        // 引っ込め始める曲がりと、引っ込め終える曲がり（度）。片方の胸の揺れ骨の、起動したときの向きからの角度を、根元から先まで足した値。立ち姿では
        // 数度、listen の身振りでは約 60 度、踊りで肌が出た場面では 36〜57 度である。
        const float SwingFrom = 10f, SwingTo = 30f;
        // 見る人が、胸から見て、上体の上側にこの角度（度）だけ回ったら、胸の間を引っ込めるのをやめ始め、やめ終える。アプリの視点は、70 度まで
        // 見下ろせる。引っ込めたまま上から見ると、胸の間が開いて、へそや服の裏側が見える。前側は、上から見ても肌が布の前に出るので、引っ込めたままにする。
        const float AboveFrom = 35f, AboveTo = 48f;
        // 胸を小さくしたときは、斜め横から見ている間も、胸の間を引っ込めるのをやめる。胸の間が広がるので、踊りで胸が曲がった場面（曲がりは約 44 度）を
        // 斜め横（約 57 度）から見ると、引っ込めた所が暗い穴に見える。Small は大きさの倍率、Aside は上体の正面から左右への角度（度）。曲がりが Deep の
        // 範囲（度）を超える listen の身振り（約 60 度）では、斜め横から見ても、引っ込めないと肌が布の前に出るので、やめない。
        const float SmallFrom = 0.85f, SmallTo = 1f, AsideFrom = 37f, AsideTo = 50f, DeepFrom = 48f, DeepTo = 58f;

        readonly GameObject avatar;
        readonly AvatarProfile.Bust bust;
        readonly AvatarLookAt lookAt;
        // 左右の胸ごとの、揺れ骨と、起動したときの向き。
        readonly (Transform bone, Quaternion rest)[][] sides;
        SkinnedMeshRenderer body;
        SkinnedMeshRenderer[] cloths;
        int outer = -1, cleft = -1;
        float outerWeight, cleftWeight;

        public BustSkin(GameObject avatar, AvatarProfile.Bust bust, AvatarLookAt lookAt)
        {
            (this.avatar, this.bust, this.lookAt) = (avatar, bust, lookAt);
            sides = avatar.GetComponentsInChildren<Transform>(true).Where(t => bust.bones.Contains(t.name))
                .Select(root => root.GetComponentsInChildren<Transform>(true).Select(b => (b, b.localRotation)).ToArray()).ToArray();
            Build();
        }

        // 着替えは、服のメッシュの表示を切り替えるだけなので、インナーが見えているかも、毎フレーム調べる。
        public void Update()
        {
            if (outer < 0) return;
            var worn = false;
            foreach (var cloth in cloths) worn |= cloth.enabled && cloth.gameObject.activeInHierarchy;
            var swing = worn ? Swing() : 0f;
            var next = 100f * JacketWeights.Ramp(SwingFrom, SwingTo, swing);
            Write(outer, next, ref outerWeight);
            Write(cleft, next > 0f ? next * CleftShare(swing) : 0f, ref cleftWeight);
        }

        void Write(int shape, float weight, ref float written)
        {
            weight = Mathf.Round(weight);
            if (weight == written) return;
            written = weight;
            body.SetBlendShapeWeight(shape, weight);
        }

        // 胸の間を引っ込める割合。見る人の向きは、胸の中央から見た、上体の骨（胸の揺れ骨の親）の向きで測る。横になっている間は、真上から見ても、
        // 上体の正面になる。
        float CleftShare(float swing)
        {
            var center = Vector3.zero;
            foreach (var side in sides) center += side[0].bone.position / sides.Length;
            var torso = sides[0][0].bone.parent;
            var view = lookAt.Viewpoint - center;
            var above = 90f - Vector3.Angle(torso.up, view);
            var aside = Vector3.Angle(torso.forward, Vector3.ProjectOnPlane(view, torso.up));
            var small = 1f - JacketWeights.Ramp(SmallFrom, SmallTo, sides[0][0].bone.localScale.x);
            return (1f - JacketWeights.Ramp(AboveFrom, AboveTo, above))
                * (1f - small * JacketWeights.Ramp(AsideFrom, AsideTo, aside) * (1f - JacketWeights.Ramp(DeepFrom, DeepTo, swing)));
        }

        float Swing()
        {
            var largest = 0f;
            foreach (var side in sides)
            {
                var sum = 0f;
                foreach (var (bone, rest) in side) sum += Quaternion.Angle(rest, bone.localRotation);
                largest = Mathf.Max(largest, sum);
            }
            return largest;
        }

        void Build()
        {
            var watch = Stopwatch.StartNew();
            var renderers = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            cloths = renderers.Where(r => bust.cloths.Contains(r.name)).ToArray();
            body = renderers.FirstOrDefault(r => r.name == bust.body);
            // 色違いのインナーは、同じ形のメッシュである。
            var morph = cloths.Length > 0 ? cloths[0].sharedMesh.GetBlendShapeIndex(bust.clothMorph) : -1;
            if (body == null || morph < 0)
            {
                Debug.LogWarning($"[BustSkin] メッシュ {bust.body} か、{string.Join("、", bust.cloths)} のブレンドシェイプ {bust.clothMorph} が見つからない");
                return;
            }
            var mesh = body.sharedMesh;
            if (mesh.GetBlendShapeIndex(OuterShape) < 0)
            {
                // メッシュを付け直して、足したブレンドシェイプを SkinnedMeshRenderer に反映する。表情の値は、付け直したあとに戻す。
                var weights = Enumerable.Range(0, mesh.blendShapeCount).Select(body.GetBlendShapeWeight).ToArray();
                // へそ出しと、肩紐のずれのブレンドシェイプは、布を動かして肌を出す。どれを当てても布に隠れる肌だけを引っ込める。
                var cloth = cloths[0].sharedMesh;
                var worn = Enumerable.Range(0, cloth.blendShapeCount).Select(i => new Cloth(cloth, morph, i)).ToArray();
                var (front, middle) = Deltas(mesh, worn);
                mesh.AddBlendShapeFrame(OuterShape, 100f, front, null, null);
                mesh.AddBlendShapeFrame(CleftShape, 100f, middle, null, null);
                body.sharedMesh = mesh;
                for (var i = 0; i < weights.Length; i++) body.SetBlendShapeWeight(i, weights[i]);
            }
            (outer, cleft) = (mesh.GetBlendShapeIndex(OuterShape), mesh.GetBlendShapeIndex(CleftShape));
            Debug.Log($"[BustSkin] インナーに隠れた肌を引っ込める形を求めた（{watch.ElapsedMilliseconds} ms）");
        }

        static (Vector3[] outer, Vector3[] cleft) Deltas(Mesh mesh, Cloth[] worn)
        {
            var (vertices, normals) = (mesh.vertices, mesh.normals);
            var (outer, cleft) = (new Vector3[vertices.Length], new Vector3[vertices.Length]);
            var covered = new List<int>();
            var open = new List<Vector3>();
            for (var i = 0; i < vertices.Length; i++)
            {
                var (v, n) = (vertices[i], normals[i]);
                if (v.y < Bottom || v.y > Top || Mathf.Abs(v.x) > Reach) continue;
                if (worn.All(c => c.Hit(v - n * Inside, n, Inside + Skin) || (n.z > 0f && c.Hit(v, Vector3.forward, Front)))) covered.Add(i);
                else open.Add(v);
            }
            foreach (var i in covered)
            {
                var v = vertices[i];
                var nearest = Fade * Fade;
                foreach (var p in open) nearest = Mathf.Min(nearest, (p - v).sqrMagnitude);
                nearest = Mathf.Sqrt(nearest);
                var outward = Mathf.Sign(v.x) * normals[i].x;
                var share = JacketWeights.Ramp(Bottom, Bottom + Blend, v.y) * (1f - JacketWeights.Ramp(Top - Blend, Top, v.y))
                    * (1f - JacketWeights.Ramp(SideFrom, SideTo, Mathf.Abs(v.x))) * (1f - JacketWeights.Ramp(OutwardFrom, OutwardTo, outward));
                var between = Mathf.Max(JacketWeights.Ramp(FacingFrom, FacingTo, -outward),
                    1f - JacketWeights.Ramp(MiddleFrom, MiddleTo, Mathf.Abs(v.x)));
                outer[i] = normals[i] * (-Depth * JacketWeights.Ramp(0f, Fade, nearest) * share * (1f - between));
                cleft[i] = normals[i] * (-CleftDepth * JacketWeights.Ramp(0f, CleftFade, nearest) * share * between);
            }
            return (outer, cleft);
        }

        // インナーの面。正面から見た升目（1 辺 Cell）ごとに分けておき、線分の通る升目の面だけを調べる。
        sealed class Cloth
        {
            const float Cell = 0.01f;

            readonly Dictionary<(int x, int y), List<int>> cells = new();
            readonly Vector3[] vertices;
            readonly int[] triangles;

            // morph は、着ている間いつも当てるブレンドシェイプ。other は、足して当てるもの（morph と同じなら、morph だけ）。
            public Cloth(Mesh mesh, int morph, int other)
            {
                (vertices, triangles) = (mesh.vertices, mesh.triangles);
                var deltas = new Vector3[vertices.Length];
                foreach (var shape in new[] { morph, other }.Distinct())
                {
                    mesh.GetBlendShapeFrameVertices(shape, mesh.GetBlendShapeFrameCount(shape) - 1, deltas, null, null);
                    for (var i = 0; i < vertices.Length; i++) vertices[i] += deltas[i];
                }
                for (var t = 0; t < triangles.Length; t += 3)
                {
                    var (a, b, c) = (vertices[triangles[t]], vertices[triangles[t + 1]], vertices[triangles[t + 2]]);
                    var (min, max) = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
                    for (var x = At(min.x); x <= At(max.x); x++)
                        for (var y = At(min.y); y <= At(max.y); y++)
                        {
                            if (!cells.TryGetValue((x, y), out var list)) cells[(x, y)] = list = new List<int>();
                            list.Add(t);
                        }
                }
            }

            static int At(float value) => Mathf.FloorToInt(value / Cell);

            public bool Hit(Vector3 origin, Vector3 direction, float length)
            {
                var end = origin + direction * length;
                var (min, max) = (Vector3.Min(origin, end), Vector3.Max(origin, end));
                for (var x = At(min.x); x <= At(max.x); x++)
                    for (var y = At(min.y); y <= At(max.y); y++)
                    {
                        if (!cells.TryGetValue((x, y), out var list)) continue;
                        foreach (var t in list)
                            if (Hit(origin, direction, length, vertices[triangles[t]], vertices[triangles[t + 1]], vertices[triangles[t + 2]])) return true;
                    }
                return false;
            }

            // 線分と三角形の交差（Möller と Trumbore の方法）。表と裏を区別しない。
            static bool Hit(Vector3 origin, Vector3 direction, float length, Vector3 a, Vector3 b, Vector3 c)
            {
                var (ab, ac) = (b - a, c - a);
                var p = Vector3.Cross(direction, ac);
                var det = Vector3.Dot(ab, p);
                if (det == 0f) return false;
                var s = origin - a;
                var u = Vector3.Dot(s, p) / det;
                if (u < 0f || u > 1f) return false;
                var q = Vector3.Cross(s, ab);
                var v = Vector3.Dot(direction, q) / det;
                if (v < 0f || u + v > 1f) return false;
                var distance = Vector3.Dot(ac, q) / det;
                return distance >= 0f && distance <= length;
            }
        }
    }
}
