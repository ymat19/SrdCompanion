using System.Collections.Generic;
using System.Linq;
using UnityEngine;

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
        // 0.65（Imeris_shoes）、靴下が 0.13、体が 0.05 だった。
        const float ShoeShare = 0.3f;
        // 靴の最低点を、床からこの高さ（m）まで上げる。床とちょうど同じ高さにすると、両面描画の靴（IMERIS の靴は MToon の
        // _CullMode 0）の底と床が同じ深度になり、Z ファイティングで点滅しうる（review75h-spirula の指摘）。立つ待機では、靴は
        // 床から 0.1 cm 浮いている。
        const float Clearance = 0.001f;

        // phone の間にルートを下げている量。床はルートの原点ではなく、その分だけ下になる。これを見ないと、ルートを下げている間に
        // 靴がルートの原点まで持ち上げられ、床より下に入る（Item 82。オーナーの「足が床にめり込んでる」）。
        [SerializeField] PropGrounding propGrounding;
        // placement.lift を負にして下げている間は、床の高さがその分だけルートの原点より上になる（Item 86。床や座面に座るポーズ）。
        [SerializeField] AvatarPlacement placement;
        // 靴のほかに、体と服のメッシュ（VRM のメッシュのうち、髪、メガネなど、頭の骨に付く頂点が半分を超えるものを除く）の最低点も、床に合わせる。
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
            // 頂点ごとに、床と比べない BlendShape（AvatarProfile.groundIgnoreShapes）が動かす頂点か。空なら全部 false。
            public bool[] Ignore;
            public float Lowest = float.PositiveInfinity;
            public float HandLeftLowest = float.PositiveInfinity;
            public float HandRightLowest = float.PositiveInfinity;
        }

        // 座る途中と立ち上がる途中に、左手と右手の指先が、床より下へ入る高さ（アバターのルートの座標。Hips を上げる前の値）。
        // HandGrounding が、手首の IK で持ち上げる量を決めるのに使う。
        public float HandLeftLowest { get; private set; } = float.PositiveInfinity;
        public float HandRightLowest { get; private set; } = float.PositiveInfinity;
        // いまのフレームで Hips を上げた量と、床の高さ（アバターのルートの座標）。
        public float HipsLift { get; private set; }
        public float Floor { get; private set; }

        Transform root;
        Transform hips;
        SkinnedMeshRenderer[] shoes = System.Array.Empty<SkinnedMeshRenderer>();
        Part[] parts = System.Array.Empty<Part>();
        int next;
        Mesh baked;
        readonly List<Vector3> vertices = new();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            root = avatar.transform;
            hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            var footBones = new[] { HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.LeftToes, HumanBodyBones.RightToes }
                .Select(animator.GetBoneTransform).Where(b => b != null).ToHashSet();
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
            var found = new List<SkinnedMeshRenderer>();
            var others = new List<Part>();
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh == null) continue;
                var tops = TopBones(renderer);
                var onFeet = tops.Count(t => t != null && footBones.Contains(t));
                // 靴の頂点は全部を見る。メイド服の靴（M_shoes）は、頂点の約半分が足の骨以外に付いていて、足の骨の頂点だけを見ると、
                // 床より下に入った頂点を見落とした（ローカルの確認で -1.2 cm）。
                if (tops.Length > 0 && onFeet > ShoeShare * tops.Length)
                {
                    found.Add(renderer);
                    continue;
                }
                // VRM のメッシュは、Humanoid の骨に付く。家具（クッション、抱き枕、机と椅子）の骨は Humanoid ではない。
                if (!renderer.bones.Any(humanBones.Contains)) continue;
                if (tops.Length > 0 && tops.Count(t => t == headBone) > 0.5f * tops.Length && !withHead.Contains(renderer.name)) continue;
                others.Add(new Part
                {
                    Renderer = renderer,
                    Leg = tops.Select(t => t != null && legBones.Contains(t)).ToArray(),
                    HandLeft = tops.Select(t => t != null && leftHand != null && t.IsChildOf(leftHand)).ToArray(),
                    HandRight = tops.Select(t => t != null && rightHand != null && t.IsChildOf(rightHand)).ToArray(),
                    Ignore = IgnoredVertices(renderer.sharedMesh, settings.groundIgnoreShapes),
                });
            }
            shoes = found.ToArray();
            parts = others.ToArray();
            baked = new Mesh();
            Debug.Log($"[AvatarGrounding] 体と服の Renderer: {string.Join("、", parts.Select(b => b.Renderer.name))}");
            Debug.Log($"[AvatarGrounding] 靴の Renderer: {string.Join("、", shoes.Select(s => $"{s.name}（{s.sharedMesh.vertexCount} 頂点）"))}");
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

        float Lowest(SkinnedMeshRenderer renderer)
        {
            renderer.BakeMesh(baked, true);
            baked.GetVertices(vertices);
            var toRoot = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
            var lowest = float.PositiveInfinity;
            for (var i = 0; i < vertices.Count; i++) lowest = Mathf.Min(lowest, toRoot.MultiplyPoint3x4(vertices[i]).y);
            return lowest;
        }

        // 体と服のメッシュ 1 つの最低点。all なら全部の頂点、そうでなければ脚と足の頂点だけ。手の指先の最低点も、同時に求める。
        void Measure(Part part, bool all)
        {
            part.Renderer.BakeMesh(baked, true);
            baked.GetVertices(vertices);
            var toRoot = root.worldToLocalMatrix * part.Renderer.transform.localToWorldMatrix;
            (part.Lowest, part.HandLeftLowest, part.HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            for (var i = 0; i < vertices.Count; i++)
            {
                if (part.Ignore[i]) continue;
                var y = toRoot.MultiplyPoint3x4(vertices[i]).y;
                if (all || part.Leg[i]) part.Lowest = Mathf.Min(part.Lowest, y);
                if (part.HandLeft[i]) part.HandLeftLowest = Mathf.Min(part.HandLeftLowest, y);
                if (part.HandRight[i]) part.HandRightLowest = Mathf.Min(part.HandRightLowest, y);
            }
        }

        static bool Visible(SkinnedMeshRenderer renderer) => renderer.enabled && renderer.gameObject.activeInHierarchy;

        void LateUpdate()
        {
            if (hips == null) return;
            var lowest = float.PositiveInfinity;
            // 着ていない服の靴（表示していない Renderer）は数えない。
            foreach (var renderer in shoes)
                if (Visible(renderer)) lowest = Mathf.Min(lowest, Lowest(renderer));
            var lying = activity != null && activity.Ready && activity.Current.lying;
            // 立つ、座る、歩くの Loop の間は、靴だけを見る（体と服は、靴より下へ出ない）。座る途中と立ち上がる途中（Intro と Outro）は、
            // 体と服を毎フレーム全部測る（1 フレームおきに測ると、靴下が 6 cm 入る瞬間を見逃した）。横になる Loop は、ほとんど動かないので、
            // 1 フレームに PartsPerFrame 個ずつ順に測る。
            var moving = activity != null && activity.Ready && activity.CurrentPhase != AvatarActivity.Phase.Loop;
            var count = moving ? parts.Length : lying ? PartsPerFrame : 0;
            if (count == 0)
                foreach (var part in parts)
                    (part.Lowest, part.HandLeftLowest, part.HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            for (int measured = 0, tries = 0; measured < count && tries < parts.Length; tries++)
            {
                var part = parts[next];
                next = (next + 1) % parts.Length;
                if (!Visible(part.Renderer)) (part.Lowest, part.HandLeftLowest, part.HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                else
                {
                    Measure(part, lying);
                    measured++;
                }
            }
            (HandLeftLowest, HandRightLowest) = (float.PositiveInfinity, float.PositiveInfinity);
            foreach (var part in parts)
            {
                if (!Visible(part.Renderer)) continue;
                lowest = Mathf.Min(lowest, part.Lowest);
                HandLeftLowest = Mathf.Min(HandLeftLowest, part.HandLeftLowest);
                HandRightLowest = Mathf.Min(HandRightLowest, part.HandRightLowest);
            }
            Floor = ((propGrounding != null ? propGrounding.Lowered : 0f) + (placement != null ? Mathf.Max(0f, -placement.AppliedLift) : 0f)) / root.lossyScale.y + Clearance;
            HipsLift = Mathf.Max(0f, Floor - lowest);
            if (HipsLift > 0f) hips.position += root.TransformVector(Vector3.up * HipsLift);
        }

        void OnDestroy()
        {
            if (baked != null) Destroy(baked);
        }
    }
}
