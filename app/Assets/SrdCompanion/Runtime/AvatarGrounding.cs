using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 靴が床（アバターのルートの高さ。座っている間は SeatPoint で、これも床の高さ）より下に入る分だけ、Hips の骨を上げる
    // （Item 75、靴の点滅）。VRSuya の Drinking と Sleeping のクリップを IMERIS に当てると、靴の最低点が床より 1.9〜4.0 cm 下に入り、
    // 床の面を上下にまたいで点滅した。床は ELF-MN1 の底面に固定する（オーナーの「床だけは常にelfの底面と一致させろ」）ので、
    // 床は動かさない。家具と小道具（抱き枕など）も動かさない。
    // Unity の Foot IK（ステートの m_IKOnFeet）を使わないのは、VRSuya の VRSuya_AFK_ActionLayer.controller でも Drinking と
    // Sleeping のステートでは無効で、同じクリップの手の IK のゴールは IMERIS に合わなかった（指先が 30 cm 下がった）ため。
    // ビルド時にクリップを 1 フレームずつ再生して数えた量は、再生中に靴が床より下に入る時点と一致しなかった（5716fc5 の確認）ので、
    // 毎フレーム、靴の Renderer を BakeMesh して最低点を求める。VRMSpringBone と LookAtIK（どちらも LateUpdate）より先に動く。
    [DefaultExecutionOrder(-5)]
    public sealed class AvatarGrounding : MonoBehaviour
    {
        // 頂点のうち、この割合より多くが足の骨（Foot、Toes）に付いている Renderer を靴とみなす。IMERIS では、靴が 0.48（M_shoes）と
        // 0.65（Imeris_shoes）、靴下が 0.13（Imeris_underwear_stocking）と 0.21（socks）、体が 0.05 だった。
        const float ShoeShare = 0.3f;
        // ShoeShare 以下で、この割合より多い Renderer を靴下とみなす。靴を履かない服（ルームウェア）では、靴の代わりに靴下を床に合わせる。
        const float SockShare = 0.1f;
        // 靴の最低点を、床からこの高さ（m）まで上げる。床とちょうど同じ高さにすると、両面描画の靴（IMERIS の靴は MToon の
        // _CullMode 0）の底と床が同じ深度になり、Z ファイティングで点滅しうる（review75h-spirula の指摘）。立つ待機では、靴は
        // 床から 0.1 cm 浮いている。
        const float Clearance = 0.001f;

        // phone の間にルートを下げている量。床はルートの原点ではなく、その分だけ下になる。これを見ないと、ルートを下げている間に
        // 靴がルートの原点まで持ち上げられ、床より下に入る（Item 82。オーナーの「足が床にめり込んでる」）。
        [SerializeField] PropGrounding propGrounding;
        // placement.lift を負にして下げている間は、床の高さがその分だけルートの原点より上になる（Item 86。床や座面に座るポーズ）。
        [SerializeField] AvatarPlacement placement;
        // 靴のほかに、体と服のメッシュ（VRM のメッシュのうち、上着と、髪、メガネなど頭の骨に付く頂点が半分を超えるものを除く）の最低点も、床に合わせる。
        // 横になっている間（Activity.lying）は全部の頂点を、それ以外は、脚と足の骨に付く頂点だけを見る（スカートとエプロンは、座るとき
        // 床へ垂れてよいので数えない）。靴だけを基準にすると、寝る間に頭と体が床へ 0.2 m 入り、座る途中と立ち上がる途中に、靴下と
        // 素足が 6〜10 cm 入った（Item 82。オーナーの「足が埋まってる」）。
        // 靴は毎フレーム測る。体と服は、BakeMesh が重いので、座る途中と立ち上がる途中と、横になる間だけ測る（LateUpdate のコメント）。
        [SerializeField] AvatarActivity activity;
        [SerializeField] TextAsset profile;

        const int PartsPerFrame = 3;

        sealed class Part
        {
            public SkinnedMeshRenderer Renderer;
            // 頂点ごとに、いちばん重みの大きい骨が脚と足の骨か。
            public bool[] Leg;
            // 頂点ごとに、いちばん重みの大きい骨が、左手と右手（手首から先。指を含む）の骨か。
            public bool[] HandLeft;
            public bool[] HandRight;
            // 頂点ごとに、床と比べない BlendShape（AvatarProfile.groundIgnoreShapes）が動かす頂点か、スカートの裾の頂点か。
            public bool[] Ignore;
            // 脚と足の頂点があるか、手の頂点があるか。どちらも無い Part（顔、袖など）は、横になる遷移と Loop 以外では測らない。
            public bool HasLeg;
            public bool HasHand;
            // 脚と足の頂点の最低点と、全部の頂点の最低点（どちらも、ルートの座標）。
            public float Lowest = float.PositiveInfinity;
            public float LowestAll = float.PositiveInfinity;
            public float HandLeftLowest = float.PositiveInfinity;
            public float HandRightLowest = float.PositiveInfinity;
        }

        // 座る途中と立ち上がる途中に、左手と右手の指先が、床より下へ入る高さ（アバターのルートの座標。Hips を上げる前の値）。
        // HandGrounding が、手首の IK で持ち上げる量を決めるのに使う。
        public float HandLeftLowest { get; private set; } = float.PositiveInfinity;
        public float HandRightLowest { get; private set; } = float.PositiveInfinity;
        // いまのフレームで Hips を上げた量（靴を履かずに床にいる間は、下げた量が負の値になる）と、床の高さ（アバターのルートの座標）。
        public float HipsLift { get; private set; }
        // 足の IK（FootGrounding）に任せるか（0 か 1）。Hips を上げる量が、床に入る量に追い付くまでの間と、Hips を上げずに足を持ち上げる間は 1。
        public float FootMode { get; private set; }
        // アクティビティが替わる遷移の間か。この間だけ、IK を解いたあとの確認（AfterIk）で、足の IK で直らない分の Hips を上げる。
        public bool Transition { get; private set; }
        // IK を解いたあとの確認で、Hips を上げた量（ルートの座標）。
        public float AfterIkLift { get; private set; }
        // 足が床より下に入る量（Hips を上げる前。ルートの座標）と、左右の足の靴の最低点（Hips を上げる前。ルートの座標）。
        public float Deficit { get; private set; }
        public float FootLeftLowest { get; private set; } = float.PositiveInfinity;
        public float FootRightLowest { get; private set; } = float.PositiveInfinity;
        public float Floor { get; private set; }

        Transform root;
        Transform hips;
        // Hips か、その下の骨に ParentConstraint で付く持ち物（本、ゲーム機、缶、スマートフォン、お菓子と器）。親を先に並べる。ParentConstraint は
        // LateUpdate より前に解かれるので、ここで Hips だけを動かすと、持ち物が元の高さに残り、手から離れる。
        ParentConstraint[] carried = System.Array.Empty<ParentConstraint>();
        Vector3[] carriedPositions = System.Array.Empty<Vector3>();
        float loopDrop;
        SkinnedMeshRenderer[] shoes = System.Array.Empty<SkinnedMeshRenderer>();
        SkinnedMeshRenderer[] socks = System.Array.Empty<SkinnedMeshRenderer>();
        // 靴を履かない間、床に立つか座るアクティビティで Hips を下げる量の上限（靴下の Renderer ごと。ルートの座標）。立つクリップと、床に座る
        // placement.lift は、靴の底を床に合わせてあり、靴を外すと体が床から浮く。T ポーズで靴下の底が床から離れている高さを、靴の底の厚さとみなす。
        // 上限を付けないと、両足が床を離れる身振りで、体が床へ引き戻される。
        readonly Dictionary<SkinnedMeshRenderer, float> soleHeights = new();
        // 靴の頂点ごとに、左足か右足の骨（UpperLeg の下）に付くか。FootGrounding が、足ごとの靴の最低点に使う。靴下は、足の骨に付く
        // 頂点だけを左右の足とみなす。膝まで含めると、床に膝をつく姿勢で、箱が膝を収めようとして前へ動く（ShoeReach）。
        readonly System.Collections.Generic.Dictionary<SkinnedMeshRenderer, (bool[] left, bool[] right)> shoeSides = new();
        Part[] parts = System.Array.Empty<Part>();
        int next;
        Mesh baked;
        readonly List<Vector3> vertices = new();
        // このフレームで測った靴の頂点（ルートの座標）と、左右の足の側か。床へ入った分を持ち上げる前の位置。
        readonly List<(Vector3 position, bool left, bool right)> shoeVertices = new();

        // 靴の頂点と direction（世界の座標）の内積の、最も大きい値。靴を履いていなければ null。
        public float? ShoeReach(Vector3 direction)
        {
            if (shoeVertices.Count == 0) return null;
            var local = Quaternion.Inverse(root.rotation) * direction;
            // 持ち上げたあとの位置で求める。前の位置を使うと、床へ入った足の分だけ下に見積もり、箱が余分に動いて戻った（Item 95）。
            float Lift(float lowest) => FootMode > 0f ? Mathf.Max(HipsLift, Floor - lowest) : HipsLift;
            var (liftLeft, liftRight) = (Lift(FootLeftLowest), Lift(FootRightLowest));
            var reach = float.NegativeInfinity;
            foreach (var (v, left, right) in shoeVertices)
                reach = Mathf.Max(reach, Vector3.Dot(v + Vector3.up * (left ? liftLeft : right ? liftRight : HipsLift), local));
            return Vector3.Dot(root.position, direction) + reach * root.lossyScale.y;
        }

        static HashSet<Transform> FootBones(Animator animator) => new[] { HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.LeftToes, HumanBodyBones.RightToes }
            .Select(animator.GetBoneTransform).Where(b => b != null).ToHashSet();
        static bool IsShoe(Transform[] tops, HashSet<Transform> footBones) => tops.Length > 0 && tops.Count(t => t != null && footBones.Contains(t)) > ShoeShare * tops.Length;

        // アバターの靴の Renderer。ビルドのときに SceneBuilder が、靴の範囲を測るために呼ぶ。
        public static SkinnedMeshRenderer[] ShoesOf(GameObject avatar)
        {
            var footBones = FootBones(avatar.GetComponent<Animator>());
            return avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null && IsShoe(TopBones(r), footBones)).ToArray();
        }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            carried = avatar.GetComponentsInChildren<ParentConstraint>(true).Where(c => !c.transform.IsChildOf(hips)
                && Enumerable.Range(0, c.sourceCount).Any(i => c.GetSource(i).sourceTransform is { } source && source.IsChildOf(hips))).ToArray();
            carriedPositions = new Vector3[carried.Length];
            var footBones = FootBones(animator);
            var legBones = new[] { HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg }
                .Select(animator.GetBoneTransform).Where(b => b != null).ToHashSet();
            legBones.UnionWith(footBones);
            var headBone = animator.GetBoneTransform(HumanBodyBones.Head);
            var humanBones = System.Enum.GetValues(typeof(HumanBodyBones)).Cast<HumanBodyBones>().Where(b => b != HumanBodyBones.LastBone)
                .Select(animator.GetBoneTransform).Where(b => b != null).ToHashSet();
            var leftHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
            var rightHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
            var settings = AvatarProfile.Parse(profile.text);
            var withHead = settings.groundWithHead;
            loopDrop = settings.Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.groundBone))?.loopDrop ?? 0f;
            var leftLeg = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
            var rightLeg = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
            var found = new List<SkinnedMeshRenderer>();
            var foundSocks = new List<SkinnedMeshRenderer>();
            var others = new List<Part>();
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh == null) continue;
                var tops = TopBones(renderer);
                // 靴の頂点は全部を見る。メイド服の靴（M_shoes）は、頂点の約半分が足の骨以外に付いていて、足の骨の頂点だけを見ると、
                // 床より下に入った頂点を見落とした（ローカルの確認で -1.2 cm）。
                if (IsShoe(tops, footBones))
                {
                    found.Add(renderer);
                    shoeSides[renderer] = (tops.Select(t => t != null && leftLeg != null && t.IsChildOf(leftLeg)).ToArray(), tops.Select(t => t != null && rightLeg != null && t.IsChildOf(rightLeg)).ToArray());
                    continue;
                }
                var onFoot = tops.Select(t => t != null && footBones.Contains(t)).ToArray();
                if (tops.Length > 0 && onFoot.Count(x => x) > SockShare * tops.Length)
                {
                    foundSocks.Add(renderer);
                    shoeSides[renderer] = (tops.Select((t, i) => onFoot[i] && t.IsChildOf(leftLeg)).ToArray(), tops.Select((t, i) => onFoot[i] && t.IsChildOf(rightLeg)).ToArray());
                    soleHeights[renderer] = Mathf.Max(0f, renderer.sharedMesh.vertices.Where((_, i) => onFoot[i]).Min(v => v.y));
                }
                // VRM のメッシュは、Humanoid の骨に付く。家具（クッション、抱き枕、机と椅子）の骨は Humanoid ではない。
                if (!renderer.bones.Any(humanBones.Contains)) continue;
                if (tops.Length > 0 && tops.Count(t => t == headBone) > 0.5f * tops.Length && !withHead.Contains(renderer.name)) continue;
                // 上着は、髪と同じく、床とベッドに広がってよいので、高さを測らない。測ると、横になる途中に、遅れて付いてくる布がベッドの面より下へ
                // 出た分だけ Hips が上がり、腰が 11 cm 上がってから 15 cm 落ちた（2027-01-02 の PC の計測）。bounds だけは、ほかの服と同じにする。
                if (settings.jacket.meshes.Contains(renderer.name))
                {
                    renderer.updateWhenOffscreen = true;
                    continue;
                }
                // スカートの裾も、遅れて付いてくる布なので、高さを測らない。スカートは胴と同じメッシュなので、揺れ骨に付く頂点だけを外す。
                var ignore = IgnoredVertices(renderer.sharedMesh, settings.groundIgnoreShapes);
                if (!string.IsNullOrEmpty(settings.skirt.hemBone))
                    for (var i = 0; i < ignore.Length; i++) ignore[i] |= tops[i] != null && tops[i].name.StartsWith(settings.skirt.hemBone);
                others.Add(new Part
                {
                    Renderer = renderer,
                    Leg = tops.Select(t => t != null && legBones.Contains(t)).ToArray(),
                    HandLeft = tops.Select(t => t != null && leftHand != null && t.IsChildOf(leftHand)).ToArray(),
                    HandRight = tops.Select(t => t != null && rightHand != null && t.IsChildOf(rightHand)).ToArray(),
                    Ignore = ignore,
                });
                var added = others[others.Count - 1];
                added.HasLeg = added.Leg.Any(x => x);
                added.HasHand = added.HandLeft.Any(x => x) || added.HandRight.Any(x => x);
            }
            shoes = found.ToArray();
            socks = foundSocks.ToArray();
            parts = others.ToArray();
            // 靴と、体と服の Renderer の bounds を、毎フレーム頂点から求める。既定（false）では、rootBone（Hips）の localBounds から
            // 求めるので、game のようにルートを placement の lift で下げ、足を前へ投げ出すと、bounds は床の下の Hips の真下に残り、
            // 足を含まない。端末の画面のカメラは足を画面の下端に収めるので、床の下の bounds が視野の外になり、靴が視錐台カリングで
            // 描かれなかった。game の Loop で全 Renderer を測ると、靴のほかに、足首の accessory も bounds が視錐台の外だった（Item 88）。
            // 毎フレーム BakeMesh するのは靴だけで、体と服は座る途中、立ち上がる途中、横になる Loop でしか測らない。そのため、体と服には、
            // 毎フレームの bounds の計算が新しく増える（顔の Body の 11,370 頂点を含む）。増える時間は測っていない。
            foreach (var shoe in shoes) shoe.updateWhenOffscreen = true;
            foreach (var part in parts) part.Renderer.updateWhenOffscreen = true;
            baked = new Mesh();
            Debug.Log($"[AvatarGrounding] 体と服の Renderer: {string.Join("、", parts.Select(b => b.Renderer.name))}");
            Debug.Log($"[AvatarGrounding] 靴の Renderer: {string.Join("、", shoes.Select(s => $"{s.name}（{s.sharedMesh.vertexCount} 頂点）"))}");
            Debug.Log($"[AvatarGrounding] 靴下の Renderer: {string.Join("、", socks.Select(s => $"{s.name}（底の高さ {soleHeights[s]:F3} m）"))}");
        }

        // names の BlendShape が（最後のフレームの重みで）動かす頂点。
        static bool[] IgnoredVertices(Mesh mesh, string[] names)
        {
            var ignored = new bool[mesh.vertexCount];
            var delta = new Vector3[mesh.vertexCount];
            foreach (var name in names)
            {
                var shape = mesh.GetBlendShapeIndex(name);
                if (shape < 0) continue;
                mesh.GetBlendShapeFrameVertices(shape, mesh.GetBlendShapeFrameCount(shape) - 1, delta, null, null);
                for (var i = 0; i < delta.Length; i++) ignored[i] |= delta[i] != Vector3.zero;
            }
            return ignored;
        }

        // 頂点ごとの、いちばん重みの大きい骨。
        static Transform[] TopBones(SkinnedMeshRenderer renderer)
        {
            var bones = renderer.bones;
            return renderer.sharedMesh.boneWeights.Select(w =>
            {
                var top = w.weight0 >= w.weight1 && w.weight0 >= w.weight2 && w.weight0 >= w.weight3 ? w.boneIndex0
                    : w.weight1 >= w.weight2 && w.weight1 >= w.weight3 ? w.boneIndex1
                    : w.weight2 >= w.weight3 ? w.boneIndex2 : w.boneIndex3;
                return top < bones.Length ? bones[top] : null;
            }).ToArray();
        }

        // 靴の最低点（ルートの座標）。左右の足ごとの最低点も、同時に求める。
        float Lowest(SkinnedMeshRenderer renderer, ref float left, ref float right)
        {
            renderer.BakeMesh(baked, true);
            baked.GetVertices(vertices);
            var toRoot = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
            var (isLeft, isRight) = shoeSides[renderer];
            var sock = soleHeights.ContainsKey(renderer);
            var lowest = float.PositiveInfinity;
            for (var i = 0; i < vertices.Count; i++)
            {
                vertices[i] = toRoot.MultiplyPoint3x4(vertices[i]);
                var y = vertices[i].y;
                lowest = Mathf.Min(lowest, y);
                if (isLeft[i]) left = Mathf.Min(left, y);
                if (isRight[i]) right = Mathf.Min(right, y);
                if (!sock || isLeft[i] || isRight[i]) shoeVertices.Add((vertices[i], isLeft[i], isRight[i]));
            }
            return lowest;
        }

        // 体と服のメッシュ 1 つの最低点（脚と足の頂点だけと、全部の頂点の 2 つ）。手の指先の最低点も、同時に求める。
        void Measure(Part part)
        {
            part.Renderer.BakeMesh(baked, true);
            baked.GetVertices(vertices);
            var toRoot = root.worldToLocalMatrix * part.Renderer.transform.localToWorldMatrix;
            (part.Lowest, part.LowestAll, part.HandLeftLowest, part.HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            for (var i = 0; i < vertices.Count; i++)
            {
                if (part.Ignore[i]) continue;
                var y = toRoot.MultiplyPoint3x4(vertices[i]).y;
                part.LowestAll = Mathf.Min(part.LowestAll, y);
                if (part.Leg[i]) part.Lowest = Mathf.Min(part.Lowest, y);
                if (part.HandLeft[i]) part.HandLeftLowest = Mathf.Min(part.HandLeftLowest, y);
                if (part.HandRight[i]) part.HandRightLowest = Mathf.Min(part.HandRightLowest, y);
            }
        }

        // 床に合わせる履物。着ていない服の靴（表示していない Renderer）は数えない。靴を履いていなければ、靴下。
        IEnumerable<SkinnedMeshRenderer> Footwear => shoes.Any(Visible) ? shoes.Where(Visible) : socks.Where(Visible);

        static bool Visible(SkinnedMeshRenderer renderer) => renderer.enabled && renderer.gameObject.activeInHierarchy;

        static void Reset(Part part) =>
            (part.Lowest, part.LowestAll, part.HandLeftLowest, part.HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);

        void LateUpdate()
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Ground();
            RecordFrame(System.Diagnostics.Stopwatch.GetTimestamp() - started);
        }

        // アクティビティが替わる遷移の間のフレーム時間と、この処理にかかった時間を、遷移の終わりに 1 行のログ（Sentry の構造化ログ）で出す
        // （Item 87。遷移の間は、靴と体と服の BakeMesh が 1 フレームに 2 回分になる。実機で 30 fps の予算 33 ms に収まるかを、次のビルドで読む）。
        // フレーム時間は、LateUpdate の間の実時間。AfterIk の時間は、AfterIk が足す。
        bool changing;
        bool tracking;
        double lastFrameAt;
        int trackFrames, trackOver;
        double trackFrameSum, trackFrameMax, trackGroundSum, trackGroundMax, trackAfterSum, trackAfterMax;
        string trackLabel;

        void RecordFrame(long groundTicks)
        {
            var now = Time.realtimeSinceStartupAsDouble;
            var ground = groundTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (changing)
            {
                if (!tracking)
                {
                    (tracking, trackFrames, trackOver) = (true, 0, 0);
                    (trackFrameSum, trackFrameMax, trackGroundSum, trackGroundMax, trackAfterSum, trackAfterMax) = (0, 0, 0, 0, 0, 0);
                    trackLabel = string.Join("、", activity.Weights.Select(w => w.activity.id));
                }
                var frame = (now - lastFrameAt) * 1000.0;
                if (trackFrames > 0)
                {
                    trackFrameSum += frame;
                    trackFrameMax = System.Math.Max(trackFrameMax, frame);
                    if (frame > 1000.0 / 30.0 + 0.5) trackOver++;
                }
                trackFrames++;
                trackGroundSum += ground;
                trackGroundMax = System.Math.Max(trackGroundMax, ground);
            }
            else if (tracking)
            {
                tracking = false;
                if (trackFrames > 2)
                    Debug.Log($"[AvatarGrounding] 遷移のフレーム時間（{trackLabel}）: {trackFrames} フレーム、1 フレーム 平均 {trackFrameSum / (trackFrames - 1):F1} ms・最大 {trackFrameMax:F1} ms、"
                        + $"33 ms を超えたフレーム {trackOver}、AvatarGrounding の測定（-5）平均 {trackGroundSum / trackFrames:F2} ms・最大 {trackGroundMax:F2} ms、"
                        + $"IK のあとの確認（AfterIk。別に足す）平均 {trackAfterSum / trackFrames:F2} ms・最大 {trackAfterMax:F2} ms");
            }
            lastFrameAt = now;
        }

        void Ground()
        {
            if (hips == null) return;
            var shoeLowest = float.PositiveInfinity;
            var (shoeLeft, shoeRight) = (float.PositiveInfinity, float.PositiveInfinity);
            shoeVertices.Clear();
            var sole = 0f;
            foreach (var renderer in Footwear)
            {
                shoeLowest = Mathf.Min(shoeLowest, Lowest(renderer, ref shoeLeft, ref shoeRight));
                if (soleHeights.TryGetValue(renderer, out var height)) sole = height;
            }
            // 横になるアクティビティの重み。遷移の間は、全部の頂点で求めた量と、脚の頂点で求めた量を、この重みで混ぜる。重みを使わずに
            // Current が替わった 1 フレームで切り替えると、脚以外の頂点が床より下にある姿勢から移るとき（寝落ちゲームから寝る）、HipsLift が
            // 1 フレームで 0.17 m 跳ねた（Item 87 の設計書 7.3 節）。
            var lyingWeight = 0f;
            if (activity != null && activity.Ready)
                foreach (var (a, w) in activity.Weights) if (a.lying) lyingWeight += w;
            lyingWeight = Mathf.Clamp01(lyingWeight);
            var lying = activity != null && activity.Ready && activity.Current.lying;
            // 立つ、座る、歩くの Loop の間は、靴だけを見る（体と服は、靴より下へ出ない）。座る途中と立ち上がる途中（Intro と Outro）は、
            // 体と服を毎フレーム全部測る（1 フレームおきに測ると、靴下が 6 cm 入る瞬間を見逃した）。横になる Loop は、ほとんど動かないので、
            // 1 フレームに PartsPerFrame 個ずつ順に測る。
            var moving = activity != null && activity.Ready && activity.CurrentPhase != AvatarActivity.Phase.Loop;
            var count = moving ? parts.Length : lying ? PartsPerFrame : 0;
            if (count == 0)
                foreach (var part in parts) Reset(part);
            for (int measured = 0, tries = 0; measured < count && tries < parts.Length; tries++)
            {
                var part = parts[next];
                next = (next + 1) % parts.Length;
                if (!Visible(part.Renderer)) Reset(part);
                // 脚の頂点も手の頂点も無い Part は、横になるアクティビティの重みが 0 の間は、結果に効かない（Deficit は脚の頂点だけ、
                // 手の IK は手の頂点だけを使う）ので、BakeMesh しない。顔（Body。頂点 11,370、BlendShape 312）が最も重い。
                else if (!part.HasLeg && !part.HasHand && lyingWeight <= 0f) Reset(part);
                else
                {
                    Measure(part);
                    measured++;
                }
            }
            (HandLeftLowest, HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity);
            var legLowest = shoeLowest;
            var allLowest = shoeLowest;
            foreach (var part in parts)
            {
                if (!Visible(part.Renderer)) continue;
                legLowest = Mathf.Min(legLowest, part.Lowest);
                allLowest = Mathf.Min(allLowest, part.LowestAll);
                HandLeftLowest = Mathf.Min(HandLeftLowest, part.HandLeftLowest);
                HandRightLowest = Mathf.Min(HandRightLowest, part.HandRightLowest);
            }
            Floor = ((propGrounding != null ? propGrounding.Lowered : 0f) + (placement != null ? Mathf.Max(0f, -placement.AppliedLift) : 0f)) / root.lossyScale.y + Clearance;
            Deficit = lyingWeight * Mathf.Max(0f, Floor - allLowest) + (1f - lyingWeight) * Mathf.Max(0f, Floor - legLowest);
            (FootLeftLowest, FootRightLowest) = (shoeLeft, shoeRight);
            // Hips を上げる量は、床に入る量（Deficit）が目標だが、毎秒 0.6 m までの速さでしか近づけない。残りは、いつでも足の IK が持ち上げる。
            // 足が床に入る量は、足の高さ（Animator が muscle を混ぜた結果）と床（lift が重みに比例して動く）の差で、アクティビティが替わる
            // 遷移の途中で 0.24 m まで増え、Hips をそのまま追わせると、体が 1 フレームに 0.077 m 浮き沈みした（Item 87 の設計書 8、9 節）。
            // 0.6 m/秒は、30 fps の 1 フレームで 0.02 m（7.1 節の基準）。
            // 横になるアクティビティの体の頂点は、足の IK では上げられないので、いまのまま Hips を上げる。
            changing = false;
            if (activity != null && activity.Ready)
                foreach (var (_, w) in activity.Weights) if (w > 0.001f && w < 0.999f) changing = true;
            // phone の Outro は、ルートが床へ戻るにつれて（Lowered）、Hips を上げる割合を 0 から 1 へ増やす。足の IK だけでは、
            // 膝と脛の頂点が床に入った（0.137 m）。
            var prop = propGrounding != null && loopDrop > 0f ? propGrounding.HipsMode * Mathf.Clamp01(propGrounding.Lowered / root.lossyScale.y / loopDrop) : 0f;
            Transition = changing && lyingWeight <= 0f && prop <= 0f;
            var seated = false;
            var target = Deficit * (1f - Mathf.Max(prop, Transition ? 1f : 0f));
            // 椅子、ベッド、クッションに座る姿勢は、体の高さを座面に合わせてあるので、下げない。その出入りで立っている間は下げる。work では、
            // 座っている間も腰の高さが立つ姿勢とほぼ同じなので、腰ではなく、足が床から離れた高さで見分ける。
            if (sole > 0f && Deficit <= 0f && activity != null && activity.Ready)
            {
                var gap = legLowest - Floor;
                var (onFloor, onSeat) = (1f, 0f);
                foreach (var (a, w) in activity.Weights)
                {
                    if (!a.seated && !a.lying && a.loopDrop <= 0f && a.placement is not { bed: { enabled: true } }) continue;
                    onFloor -= w;
                    // 寝る間は、ベッドの面が床になり、足が床に近いままなので、ベッドへ上がった割合で減らす。
                    onSeat += w * (a.lying && placement != null ? 1f - Mathf.Clamp01(placement.AppliedLift / a.placement.lift) : 1f);
                }
                seated = onSeat > 0f;
                target = -Mathf.Min(sole, gap) * Mathf.Clamp01(onFloor) - Mathf.Clamp(2f * sole - gap, 0f, gap) * Mathf.Clamp01(onSeat);
            }
            var step = Time.deltaTime / root.lossyScale.y;
            // 座る動きと立ち上がる動きでは、足が一瞬だけ床の近くを通る。0.6 m/秒のまま下げると、体が 1 フレームだけ 2 cm 沈んで戻る。
            var lowest = seated ? Mathf.Min(HipsLift, 0f) - 0.15f * step : float.NegativeInfinity;
            HipsLift = lyingWeight > 0f ? target : Mathf.Max(lowest, Mathf.MoveTowards(HipsLift, target, 0.6f * step));
            FootMode = lyingWeight <= 0f && Floor - legLowest - HipsLift > 0.0005f ? 1f : 0f;
            AfterIkLift = 0f;
            if (HipsLift != 0f) MoveHips(HipsLift);
        }

        void MoveHips(float lift)
        {
            var move = root.TransformVector(Vector3.up * lift);
            hips.position += move;
            for (var i = 0; i < carried.Length; i++) carriedPositions[i] = carried[i].transform.position;
            for (var i = 0; i < carried.Length; i++)
                // 止まっている ParentConstraint は、次のフレームに位置を書き直さないので、動かすとずれが積み重なる。
                carried[i].transform.position = carriedPositions[i] + (carried[i].isActiveAndEnabled && carried[i].constraintActive ? move * carried[i].weight : Vector3.zero);
        }

        // IK を解いたあとの確認（GroundingAfterIk が呼ぶ）。足の IK で床に上げたあとでも、膝を曲げると膝の頂点が下がることがある
        // （sleep から work の遷移の試作で、床より 0.033 m 下）。アクティビティが替わる遷移の間と、足の IK で持ち上げている間だけ、靴と脚の
        // 頂点をもう一度測り、まだ床に入る分だけ Hips を上げる。sleep には使わない（使うと 1 フレームの変化が 0.062 m に悪化した）。
        public void AfterIk()
        {
            if (hips == null || !Transition && FootMode <= 0f) return;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var lowest = float.PositiveInfinity;
            var (left, right) = (float.PositiveInfinity, float.PositiveInfinity);
            foreach (var renderer in Footwear) lowest = Mathf.Min(lowest, Lowest(renderer, ref left, ref right));
            foreach (var part in parts)
            {
                // 脚の頂点だけを使うので、脚の頂点が無い Part は測らない。
                if (!part.HasLeg || !Visible(part.Renderer)) continue;
                Measure(part);
                lowest = Mathf.Min(lowest, part.Lowest);
            }
            AfterIkLift = Mathf.Max(0f, Floor - lowest);
            if (AfterIkLift > 0f) MoveHips(AfterIkLift);
            var after = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (tracking)
            {
                trackAfterSum += after;
                trackAfterMax = System.Math.Max(trackAfterMax, after);
            }
        }

        void OnDestroy()
        {
            if (baked != null) Destroy(baked);
        }
    }
}
