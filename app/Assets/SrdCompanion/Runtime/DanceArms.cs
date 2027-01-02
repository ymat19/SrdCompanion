using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 踊る間と、IMERIS.json の clearArms の身振りの間、体に入った手と前腕を、腕の全体を肩からわずかに回して外へ出す。モーションは別の体型の
    // ために作られていて、腰や胸に当てた手と、胸の前で曲げた前腕が体に入る。
    // それでも前腕が体に入る分は、手の位置と向きを変えずに、肘だけを肩と手首を結ぶ軸のまわりに回して外へ出す。IMERIS.json の clearElbows の
    // 動き（本を持つので、手を動かせない）では、肘だけを回す。
    // 手首の位置は IK で動かさない。Final IK の LimbIK で手首を動かすと、肘の面が元の動きと変わり、肘が飛んで手首が折れる。
    // Final IK 2.5.0 の PenetrationAvoidance を使わないのは、FullBodyBipedIK の全身の計算が要り、1 本の Raycast で 1 点しか調べないので、
    // 指が体に入る分を求められないためである。Unity の Humanoid のリターゲットにも、手と体の表面を離す機能は無い（AnimationClipPlayable、
    // HumanPoseHandler、ModelImporter の文書を見た）。
    // 踊りで前腕どうしが重なるか、近づきすぎるときは、両腕を離す（SeparateForearms）。
    // 腕を広げた手が画面の外に出るのは、そのままにする。画面に収めるために腕を動かすと、振り付けが別の動きに変わる。
    // 体の位置と構図が決まったあと、足の IK（9997）より先に動かす。
    [DefaultExecutionOrder(9000)]
    public sealed class DanceArms : MonoBehaviour
    {
        // 指の骨から、指の表面までの長さ。
        const float FingerRadius = 0.010f;
        const float RayLength = 0.6f;
        // 腕を回す角度（度）の上限。これより深く入った手は、残りが体に入ったままになる。
        const float TurnLimit = 8f;
        // 前腕の骨から離す長さ。前腕の半径（VRMSpringBone の当たり判定は 0.032）より短くする。0.03 にして上限を 16 度にすると、
        // UNITE IN THE SKY の 2.6 秒で、胸の前の手が口と眼鏡に重なる。
        const float ForearmRadius = 0.02f;
        // 前腕を外へ出すために、手の分とあわせて腕を回す角度（度）の上限。前腕は手より肩に近いので、同じ深さでも、大きく回さないと出ない。
        // 胸の大きさに合わせて増やさないのは、115% で 15 度まで回すと、同じ 2.6 秒で、手が口と眼鏡に重なるためである。
        const float ForearmTurnLimit = 12f;
        // 手がもう片方の腕にこの距離（m）まで近づいたら、前腕のための回転を減らし始め、やめ終える。もう片方の腕をつかむ手が、腕から離れて見えるため。
        const float GripFrom = 0.14f, GripTo = 0.08f;
        // 骨を大きくしたときに、上限に足す角度（度）。倍率が 1 増えるごとの値。1.2 倍なら、胸の表面が約 3 cm
        // 前に出て、肩から手までの約 0.4 m の先をその分だけ動かすのに、約 5 度が要る。
        const float TurnPerSize = 30f;
        // 骨を大きくしたときに、手を体の表面から余分に離す長さ（m）。倍率が 1 増えるごとの値。大きい胸は、手に押されて、体の表面の凸包より
        // 外へ盛り上がり、親指が埋まる。
        const float BulgePerSize = 0.1f;
        const float TurnSmoothTime = 0.08f;
        // 肘を、肩と手首を結ぶ軸のまわりに回す角度（度）の上限。手の向きは変えないので、手首がこの角度だけねじれる。
        const float ElbowTurnLimit = 20f;
        // 前腕の点を外へ動かせる長さ（肘を 1 ラジアン回したときの m）がこれより短いほど、回す角度を減らす。腕が伸びると、回しても外へ出ない。
        const float ElbowReach = 0.04f;
        // 肘を戻すときの、SmoothDamp の時間。TurnSmoothTime で戻すと、踊る間に、肘が 0.5 秒以内に振れて戻る動きが何十回も出る。
        const float ElbowReleaseTime = 0.5f;
        // clearArms の身振りで、前腕の深さを何秒先まで見込むか。手を上げ始めた前腕は 0.05 秒ほどで胸に入るので、入ってから回すと間に合わない。
        const float ElbowLead = 0.12f;
        // もう片方の手がこの腕にこの距離（m）まで近づいたら、肘の回転を減らし始め、やめ終える。UNITE IN THE SKY の 39.9 秒で、左肘を外へ回すと、
        // 左の前腕が、すぐ前を通る右手に埋まる。39.5 秒では、左手が右腕から 0.148 m にあり、右肘の回転が要る。
        // 踊る間だけにする。本を読む間は、両手がいつも近くにあるので、肘を回せなくなる。
        const float ElbowGripFrom = 0.15f, ElbowGripTo = 0.11f;
        // 肘を回すと手に近づく長さ（m）がこれ以上なら、上の割合のとおりに減らす。
        const float ElbowGripCloser = 0.01f;
        // 手が離れたあとに、減らした回転を戻す速さ（1 秒あたりの重み）。すぐに戻すと、肘が 1 フレームで 4 度ほど跳ぶ。
        const float ElbowGripRelease = 3f;
        // 前腕の、肘と手首での半径（m）。踊りで前腕どうしが重なったときに、両腕を離す。途中の太さは、この 2 つの間とみなす。
        // 撮影の記録では、39.9 秒の交差は、軸の距離が約 0.047 で皮膚が離れる。2 つの和の 0.053 は、それより少し大きい。
        // Physics.ComputePenetration を使わないのは、CapsuleCollider の半径が 1 つで細い手首まで肘の太さになり、つかむ手を大きく離すことと、
        // 重なる前の距離を返さず、早めに離し始められないことの 2 つのためである。
        const float ElbowRadius = 0.031f, WristRadius = 0.022f;
        // 前腕どうしの軸の距離が、半径の和にこの長さ（m）を足した値まで近づいたら、少しずつ離し始める。重なってから離すと、手が急に動く。
        // 0.04 にすると、UNITE IN THE SKY の 60.4 秒と 78.2 秒のように、重ならない所でも腕が動く。
        const float CrossMargin = 0.03f;
        // 離す長さは、手首の速さの 2 乗の割合で両腕に分け、動いている腕を多く動かす。半分ずつにすると、39.9 秒に、ほぼ止まっている左手が
        // 0.1 秒で 3 cm 下がって戻る。CrossSlow（m/s）は、両方が遅いときに半分ずつへ近づけるために足す速さ、CrossShare は片方の割合の下限。
        const float CrossSlow = 0.05f, CrossShare = 0.1f;
        // 手首の速さをならす時定数（秒）。
        const float CrossSpeedTime = 0.1f;
        // 重なった前腕を離すために、それぞれの腕を肩から回す角度（度）の上限。
        const float CrossTurnLimit = 6f;
        // 同じ角度の、増やす速さと戻す速さ（度/秒）の上限。腕は 0.1 秒ほどですれ違うので、増やす方を速くする。
        const float CrossTurnIn = 80f, CrossTurnOut = 60f;
        // 重なった位置の割合（肘が 0、手首が 1）がこれより肘に近いと、離さない。肘の近くでは、大きく回さないと離れず、UNITE IN THE SKY の
        // 54.0 秒では、手前と奥が途中で入れ替わって、腕が跳ぶ。
        const float CrossNone = 0.2f, CrossFull = 0.35f;
        // 前腕の点が体に入る前から、深さを測る範囲（m）。
        const float ElbowRange = 0.08f;
        // clearArms の身振りの重みの、1 秒あたりの変化。0 と 1 をすぐに切り替えると、腕が跳ぶ。
        const float GestureIn = 6f, GestureOut = 2f;

        [SerializeField] TextAsset profile;
        [SerializeField] AvatarDance dance;
        [SerializeField] AvatarActivity activity;

        sealed class Arm
        {
            public Transform Shoulder, Elbow, Hand;
            public Transform[] Points, Ends;
            // 肩から回す向きと角度（度）。
            public Vector3 Turn, TurnVelocity;
            // 重なった前腕を離すために、肩から回す向きと角度（度）。
            public Vector3 Cross;
            // 前腕どうしを離す前の、前のフレームの手首の位置と、ならした速さ（m/s）。
            public Vector3? Wrist;
            public float Speed;
            // 肩と手首を結ぶ軸のまわりに、肘を回す角度（度）。
            public float ElbowTurn, ElbowVelocity;
            // もう片方の手が近い間に、肘の回転を減らす重み。
            public float Near = 1f;
            // 前のフレームの、ForearmPoints の深さ（m）。体の外なら負。
            public readonly float[] Depths = new float[ForearmPoints.Length];
            public bool Measured;
        }

        Arm[] arms = System.Array.Empty<Arm>();
        MeshCollider[] body = System.Array.Empty<MeshCollider>();
        // body のうち、太ももを除いたもの。膝を立てて読む間は、前腕が膝の内側にあるだけで、太ももに深く入ったことになる。
        MeshCollider[] torso = System.Array.Empty<MeshCollider>();
        // 肘から手首までのうち、体に入ったかを調べる位置の割合。
        static readonly float[] ForearmPoints = { 0f, 0.25f, 0.5f, 0.75f };

        Animator animator;
        // 腕を外へ出す身振りの、Animator のステート。
        HashSet<int> gestures = new();
        float gesture;
        Transform hips, neck;
        GameObject avatar;
        // 手の皮膚を持つメッシュを、体の皮膚とみなす。
        SkinnedMeshRenderer skin;
        // 大きさを変えた骨と、その倍率（BustSize）。
        string[] resized = System.Array.Empty<string>();
        float size = 1f;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatarObject)
        {
            avatar = avatarObject;
            animator = avatar.GetComponent<Animator>();
            gestures = AvatarProfile.Parse(profile.text).gestures.Where(g => g.clearArms).Select(g => Animator.StringToHash(g.name)).ToHashSet();
            (hips, neck) = (animator.GetBoneTransform(HumanBodyBones.Hips), animator.GetBoneTransform(HumanBodyBones.Neck));
            arms = new[] { true, false }.Select(left =>
            {
                var hand = animator.GetBoneTransform(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                var upper = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                var bones = Enumerable.Range((int)(left ? HumanBodyBones.LeftThumbProximal : HumanBodyBones.RightThumbProximal), 15)
                    .Select(i => animator.GetBoneTransform((HumanBodyBones)i)).Where(t => t != null).Prepend(hand).ToArray();
                var ends = Enumerable.Range(0, 5).Select(i => animator.GetBoneTransform((left ? HumanBodyBones.LeftThumbDistal : HumanBodyBones.RightThumbDistal) + i * 3)).Where(t => t != null).ToArray();
                var elbow = animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                return new Arm { Shoulder = upper, Elbow = elbow, Hand = hand, Points = bones, Ends = ends };
            }).ToArray();
            BuildBody(animator);
        }

        // 骨の大きさが変わったときに、体の表面を作り直す。BustSize が呼ぶ。1 より小さくしても、体の表面は 1 のままにする。表面に合わせて手を
        // 近づけると、振り付けの途中で、手がもう片方の腕に入る。
        public void Resize(string[] bones, float value)
        {
            value = Mathf.Max(1f, value);
            if (avatar == null || Mathf.Approximately(size, value)) return;
            (resized, size) = (bones, value);
            var on = body.Length > 0 && body[0].enabled;
            foreach (var part in body)
            {
                Destroy(part.sharedMesh);
                Destroy(part.gameObject);
            }
            BuildBody(avatar.GetComponent<Animator>());
            // 踊っている途中なら、そのまま続ける。切っておくと、LateUpdate が踊り始めとみなして、外へ出した腕を戻す。
            foreach (var part in body) part.enabled = on;
        }

        // 胴と太ももの表面。骨ごとの頂点の凸包にする（Unreal Engine の Physics Asset の Single Convex Hull と同じ）。
        void BuildBody(Animator animator)
        {
            Transform[] Bones(params HumanBodyBones[] ids) => ids.Select(animator.GetBoneTransform).Where(t => t != null).ToArray();
            var parts = Bones(HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg);
            var ends = Bones(HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder, HumanBodyBones.Neck, HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg);
            Transform PartOf(Transform bone)
            {
                for (; bone != null; bone = bone.parent)
                {
                    if (ends.Contains(bone)) return null;
                    if (parts.Contains(bone)) return bone;
                }
                return null;
            }
            if (skin == null) skin = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null).OrderByDescending(HandVertices).First();
            var (vertices, weights, bones) = (skin.sharedMesh.vertices, skin.sharedMesh.boneWeights, skin.bones);
            if (size != 1f) Scale(vertices, weights, bones, skin.sharedMesh.bindposes);
            var partOfBone = bones.Select(b => b == null ? null : PartOf(b)).ToArray();
            var points = parts.ToDictionary(p => p, _ => new List<Vector3>());
            for (var i = 0; i < vertices.Length; i++)
            {
                var part = partOfBone[weights[i].boneIndex0];
                if (part != null) points[part].Add(vertices[i]);
            }
            body = points.Where(p => p.Value.Count > 3 && System.Array.IndexOf(bones, p.Key) >= 0).Select(p =>
            {
                var toBone = skin.sharedMesh.bindposes[System.Array.IndexOf(bones, p.Key)];
                var local = p.Value.Select(toBone.MultiplyPoint3x4).ToArray();
                var mesh = new Mesh { name = p.Key.name, vertices = local, triangles = Enumerable.Range(0, local.Length / 3 * 3).ToArray() };
                // listen の間も有効にするので、体に触れたかを調べる Raycast（AvatarTouch）をさえぎらないレイヤーに置く。
                var collider = new GameObject("DanceBody") { layer = LayerMask.NameToLayer("Ignore Raycast") }.AddComponent<MeshCollider>();
                collider.transform.SetParent(p.Key, false);
                (collider.convex, collider.isTrigger, collider.sharedMesh, collider.enabled) = (true, true, mesh, false);
                return collider;
            }).ToArray();
            var legs = Bones(HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg);
            torso = body.Where(b => !legs.Contains(b.transform.parent)).ToArray();
            Debug.Log($"[DanceArms] 体の表面 {string.Join("、", body.Select(b => $"{b.sharedMesh.name} {b.sharedMesh.vertexCount}"))}");
        }

        // 手の骨に付いた頂点の数。SkinnedMeshRenderer.bones は読むたびに配列を作るので、頂点ごとに読まない。
        int HandVertices(SkinnedMeshRenderer renderer)
        {
            var hand = renderer.bones.Select(b => b != null && arms.Any(a => b.IsChildOf(a.Hand))).ToArray();
            return renderer.sharedMesh.boneWeights.Count(w => hand.Length > 0 && hand[w.boneIndex0]);
        }

        // 元の姿勢の頂点を、resized の骨を size 倍にしたときの位置に動かす。
        void Scale(Vector3[] vertices, BoneWeight[] weights, Transform[] bones, Matrix4x4[] bindposes)
        {
            var origins = bones.Select(bone =>
            {
                for (var b = bone; b != null; b = b.parent)
                {
                    var i = resized.Contains(b.name) ? System.Array.IndexOf(bones, b) : -1;
                    if (i >= 0) return bindposes[i].inverse.MultiplyPoint3x4(Vector3.zero);
                }
                return (Vector3?)null;
            }).ToArray();
            for (var i = 0; i < vertices.Length; i++)
            {
                var (v, w) = (vertices[i], weights[i]);
                Vector3 Move(int bone, float weight) => origins[bone] is { } origin ? (v - origin) * ((size - 1f) * weight) : Vector3.zero;
                vertices[i] = v + Move(w.boneIndex0, w.weight0) + Move(w.boneIndex1, w.weight1) + Move(w.boneIndex2, w.weight2) + Move(w.boneIndex3, w.weight3);
            }
        }

        void LateUpdate()
        {
            var playing = GesturePlaying();
            gesture = Mathf.MoveTowards(gesture, playing ? 1f : 0f, (playing ? GestureIn : GestureOut) * Time.deltaTime);
            var elbows = 0f;
            foreach (var (a, weight) in activity.Weights)
                if (a.clearElbows) elbows += weight;
            var on = (dance.Moving || gesture > 0f || elbows > 0f) && body.Length > 0;
            if (body.Length > 0 && body[0].enabled != on)
            {
                foreach (var part in body) part.enabled = on;
                foreach (var arm in arms) (arm.Turn, arm.TurnVelocity, arm.Cross, arm.Wrist, arm.Speed, arm.ElbowTurn, arm.ElbowVelocity, arm.Near, arm.Measured) = (Vector3.zero, Vector3.zero, Vector3.zero, null, 0f, 0f, 0f, 1f, false);
            }
            if (!on) return;
            Physics.SyncTransforms();
            var share = Mathf.Max(dance.Share, gesture);
            for (var i = 0; i < arms.Length; i++)
            {
                if (dance.Moving || gesture > 0f) KeepOutOfBody(arms[i], arms[1 - i], share);
                else (arms[i].Turn, arms[i].TurnVelocity) = (Vector3.zero, Vector3.zero);
            }
            if (dance.Share > 0f) SeparateForearms(arms[0], arms[1], dance.Share);
            else foreach (var arm in arms) (arm.Cross, arm.Wrist, arm.Speed) = (Vector3.zero, null, 0f);
            // 両腕の手の位置が決まってから回す。TurnElbow は手の位置を変えないので、左右の順番で結果が変わらない。
            for (var i = 0; i < arms.Length; i++) TurnElbow(arms[i], arms[1 - i], Mathf.Max(share, Mathf.Clamp01(elbows)));
        }

        // clearArms の身振りの間と、その前後の遷移の間か。遷移の重みに合わせて補正を強めると、手を上げ始めた腕が胸を通る間に足りない。
        bool GesturePlaying() =>
            gestures.Count > 0 && (gestures.Contains(animator.GetCurrentAnimatorStateInfo(0).shortNameHash)
                || animator.IsInTransition(0) && gestures.Contains(animator.GetNextAnimatorStateInfo(0).shortNameHash));

        // 手首、指の関節、指先。指先の骨は無いので、第 1 関節から、その手前の骨と同じ長さだけ先とみなす。
        static Vector3 PointOf(Arm arm, int i) =>
            i < arm.Points.Length ? arm.Points[i].position : arm.Ends[i - arm.Points.Length].position * 2f - arm.Ends[i - arm.Points.Length].parent.position;

        static Vector3 CenterOf(Arm arm)
        {
            var count = arm.Points.Length + arm.Ends.Length;
            var center = Vector3.zero;
            for (var i = 0; i < count; i++) center += PointOf(arm, i) / count;
            return center;
        }

        // 体の軸から点への、水平の向き。
        public Vector3 Outward(Vector3 point)
        {
            var spine = (neck.position - hips.position).normalized;
            return Vector3.ProjectOnPlane(point - hips.position - spine * Vector3.Dot(point - hips.position, spine), Vector3.up).normalized;
        }

        // 点を outward の向きに動かして、体の表面から margin だけ離すのに要る長さ。
        public float Depth(Vector3 point, Vector3 outward, float margin) => Depth(body, point, outward, margin);

        static float Depth(MeshCollider[] parts, Vector3 point, Vector3 outward, float margin)
        {
            var depth = 0f;
            foreach (var part in parts)
                if (part.Raycast(new Ray(point + outward * RayLength, -outward), out var hit, RayLength + margin)) depth = Mathf.Max(depth, RayLength + margin - hit.distance);
            return depth;
        }

        static float ToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            return Vector3.Distance(p, a + ab * Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-6f)));
        }

        // 手を外へ出す回転（turn）で足りない分だけ、前腕を外へ出す回転を足す。
        Vector3 TurnForearm(Arm arm, Vector3 turn)
        {
            var (elbow, hand) = (arm.Elbow.position, arm.Hand.position);
            var outward = Outward((elbow + hand) * 0.5f);
            var need = Vector3.zero;
            foreach (var t in ForearmPoints)
            {
                var point = Vector3.Lerp(elbow, hand, t);
                var depth = Depth(point, outward, ForearmRadius);
                if (depth <= 0f) continue;
                var axis = Vector3.Cross(point - arm.Shoulder.position, outward);
                var wanted = axis * (depth * Mathf.Rad2Deg / Mathf.Max(axis.sqrMagnitude, 1e-4f));
                if (wanted.sqrMagnitude > need.sqrMagnitude) need = wanted;
            }
            if (need == Vector3.zero) return turn;
            var direction = need.normalized;
            var lacking = need.magnitude - Vector3.Dot(turn, direction);
            if (lacking <= 0f) return turn;
            return Vector3.ClampMagnitude(turn + direction * lacking, Mathf.Max(turn.magnitude, ForearmTurnLimit));
        }

        // 前腕どうしが重なるか、CrossMargin より近づいたときに、両腕を肩から回して離す。離す長さは、両腕の速さで分ける。
        void SeparateForearms(Arm a, Arm b, float share)
        {
            var (ta, tb) = ClosestOnSegments(a.Elbow.position, a.Hand.position, b.Elbow.position, b.Hand.position);
            var (pa, pb) = (Vector3.Lerp(a.Elbow.position, a.Hand.position, ta), Vector3.Lerp(b.Elbow.position, b.Hand.position, tb));
            var gap = Vector3.Distance(pa, pb);
            var near = Mathf.Max(0f, Mathf.Lerp(ElbowRadius, WristRadius, ta) + Mathf.Lerp(ElbowRadius, WristRadius, tb) + CrossMargin - gap);
            var wanted = near < 2f * CrossMargin ? near * near / (4f * CrossMargin) : near - CrossMargin;
            var push = gap < 1e-3f ? Vector3.zero : (pa - pb) / gap * (wanted * Mathf.InverseLerp(CrossNone, CrossFull, Mathf.Min(ta, tb)));
            var (fast, other) = (Mathf.Pow(WristSpeed(a) + CrossSlow, 2f), Mathf.Pow(WristSpeed(b) + CrossSlow, 2f));
            var part = Mathf.Clamp(fast / (fast + other), CrossShare, 1f - CrossShare);
            Push(a, pa, push * part, share);
            Push(b, pb, push * (part - 1f), share);
        }

        static float WristSpeed(Arm arm)
        {
            var wrist = arm.Hand.position;
            if (arm.Wrist is { } last && Time.deltaTime > 0f)
                arm.Speed = Mathf.Lerp(arm.Speed, Vector3.Distance(wrist, last) / Time.deltaTime, 1f - Mathf.Exp(-Time.deltaTime / CrossSpeedTime));
            arm.Wrist = wrist;
            return arm.Speed;
        }

        // point が push（m）だけ動くように、腕を肩から回す。
        static void Push(Arm arm, Vector3 point, Vector3 push, float share)
        {
            var reach = point - arm.Shoulder.position;
            var (axis, square) = (Vector3.Cross(reach, push), push.sqrMagnitude);
            // 腕の向きと斜めに押すときも、push の向きに push の長さだけ動く角度にする。
            var turn = Vector3.ClampMagnitude(axis * (square * Mathf.Rad2Deg / Mathf.Max(axis.sqrMagnitude, 0.0025f * square, 1e-12f)), CrossTurnLimit);
            arm.Cross = Vector3.MoveTowards(arm.Cross, turn, (turn.sqrMagnitude > arm.Cross.sqrMagnitude ? CrossTurnIn : CrossTurnOut) * Time.deltaTime);
            arm.Shoulder.rotation = Quaternion.AngleAxis(arm.Cross.magnitude * share, arm.Cross) * arm.Shoulder.rotation;
        }

        // 2 本の線分の、いちばん近い点の位置の割合。片方の最近点からもう片方の最近点を求めるのをくり返す。線分は凸なので、最短に近づく。
        static (float, float) ClosestOnSegments(Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1)
        {
            static float On(Vector3 p, Vector3 from, Vector3 to) => Mathf.Clamp01(Vector3.Dot(p - from, to - from) / Mathf.Max((to - from).sqrMagnitude, 1e-6f));
            var (ta, tb) = (0.5f, 0.5f);
            for (var i = 0; i < 24; i++)
            {
                tb = On(Vector3.Lerp(a0, a1, ta), b0, b1);
                ta = On(Vector3.Lerp(b0, b1, tb), a0, a1);
            }
            return (ta, tb);
        }

        // 体に入った前腕が外へ出るように、肘を、肩と手首を結ぶ軸のまわりに回す。手の位置と向きは変わらない。
        // いちばん深い点だけで角度を決めると、その点が入れ替わるたびに角度が跳ぶので、入った点の全部から、深さを重みにした最小二乗で求める。
        void TurnElbow(Arm arm, Arm other, float share)
        {
            var (shoulder, elbow, hand) = (arm.Shoulder.position, arm.Elbow.position, arm.Hand.position);
            var axis = (hand - shoulder).normalized;
            var outward = Outward((elbow + hand) * 0.5f);
            var (up, down) = (0f, 0f);
            for (var i = 0; i < ForearmPoints.Length; i++)
            {
                var point = Vector3.Lerp(elbow, hand, ForearmPoints[i]);
                var depth = Depth(torso, point, outward, ForearmRadius + ElbowRange) - ElbowRange;
                var rate = arm.Measured && Time.deltaTime > 0f ? (depth - arm.Depths[i]) / Time.deltaTime : 0f;
                arm.Depths[i] = depth;
                depth += Mathf.Clamp(rate * ElbowLead, 0f, ElbowRange) * gesture;
                if (depth <= 0f) continue;
                var reach = Vector3.Dot(Vector3.Cross(axis, point - shoulder), outward);
                up += depth * depth * reach;
                down += depth * (reach * reach + ElbowReach * ElbowReach);
            }
            arm.Measured = true;
            var turn = down > 0f ? Mathf.Clamp(up / down * Mathf.Rad2Deg, -ElbowTurnLimit, ElbowTurnLimit) : 0f;
            // 逆の向きに回すときは、ゆっくり戻すと、その間は肘を体の中へ押すので、速い方にする。
            var release = turn * arm.ElbowTurn >= 0f && Mathf.Abs(turn) < Mathf.Abs(arm.ElbowTurn);
            arm.ElbowTurn = Mathf.SmoothDamp(arm.ElbowTurn, turn, ref arm.ElbowVelocity, release ? ElbowReleaseTime : TurnSmoothTime);
            var near = CenterOf(other);
            float Gap(Vector3 middle) => Mathf.Min(ToSegment(near, shoulder, middle), ToSegment(near, middle, hand));
            var gap = Gap(elbow);
            // 回すと手に近づく分。近づかないなら、手がそばを通っても減らさない。減らすと、手が速く通り過ぎる 69.6 秒で、肘が振れる。
            var closer = gap - Gap(shoulder + Quaternion.AngleAxis(arm.ElbowTurn * share, axis) * (elbow - shoulder));
            var block = Mathf.InverseLerp(ElbowGripFrom, ElbowGripTo, gap) * Mathf.InverseLerp(0f, ElbowGripCloser, closer);
            var weight = 1f - block * dance.Share;
            arm.Near = Mathf.Min(weight, arm.Near + ElbowGripRelease * Time.deltaTime);
            var angle = arm.ElbowTurn * share * arm.Near;
            if (Mathf.Abs(angle) < 0.01f) return;
            var rotation = arm.Hand.rotation;
            arm.Shoulder.rotation = Quaternion.AngleAxis(angle, axis) * arm.Shoulder.rotation;
            arm.Hand.rotation = rotation;
        }

        // 手を、体の軸から水平に外へ動かす。ComputePenetration の向きを使わないのは、骨ごとの凸包のいちばん近い面が、隣の骨との境目（体の中）に
        // なることがあり、腰に当てた手が脇の下まで上がるためである。
        void KeepOutOfBody(Arm arm, Arm other, float share)
        {
            var count = arm.Points.Length + arm.Ends.Length;
            var center = CenterOf(arm);
            var outward = Outward(center);
            var depth = 0f;
            for (var i = 0; i < count; i++) depth = Mathf.Max(depth, Depth(PointOf(arm, i), outward, FingerRadius + BulgePerSize * (size - 1f)));
            // 肩から手への向きに垂直な成分だけが、回して動かせる分である。
            var reach = center - arm.Shoulder.position;
            var axis = Vector3.Cross(reach, outward);
            var limit = TurnLimit + TurnPerSize * (size - 1f);
            var turn = axis * Mathf.Min(depth * Mathf.Rad2Deg / Mathf.Max(axis.sqrMagnitude, 1e-4f), limit / Mathf.Max(axis.magnitude, 1e-4f));
            var grip = Mathf.Min(ToSegment(center, other.Shoulder.position, other.Elbow.position), ToSegment(center, other.Elbow.position, other.Hand.position));
            turn = Vector3.Lerp(turn, TurnForearm(arm, turn), Mathf.InverseLerp(GripTo, GripFrom, grip));
            arm.Turn = Vector3.SmoothDamp(arm.Turn, turn, ref arm.TurnVelocity, TurnSmoothTime);
            var angle = arm.Turn.magnitude * share;
            if (angle > 0.01f) arm.Shoulder.rotation = Quaternion.AngleAxis(angle, arm.Turn) * arm.Shoulder.rotation;
        }
    }
}
