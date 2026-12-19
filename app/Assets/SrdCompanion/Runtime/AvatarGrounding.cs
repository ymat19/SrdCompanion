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

        Transform root;
        Transform hips;
        SkinnedMeshRenderer[] shoes = System.Array.Empty<SkinnedMeshRenderer>();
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
            var found = new List<SkinnedMeshRenderer>();
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh == null) continue;
                var bones = renderer.bones;
                var weights = renderer.sharedMesh.boneWeights;
                var onFeet = weights.Count(w =>
                {
                    var top = w.weight0 >= w.weight1 && w.weight0 >= w.weight2 && w.weight0 >= w.weight3 ? w.boneIndex0
                        : w.weight1 >= w.weight2 && w.weight1 >= w.weight3 ? w.boneIndex1
                        : w.weight2 >= w.weight3 ? w.boneIndex2 : w.boneIndex3;
                    return top < bones.Length && footBones.Contains(bones[top]);
                });
                // 靴の頂点は全部を見る。メイド服の靴（M_shoes）は、頂点の約半分が足の骨以外に付いていて、足の骨の頂点だけを見ると、
                // 床より下に入った頂点を見落とした（ローカルの確認で -1.2 cm）。
                if (weights.Length > 0 && onFeet > ShoeShare * weights.Length) found.Add(renderer);
            }
            shoes = found.ToArray();
            baked = new Mesh();
            Debug.Log($"[AvatarGrounding] 靴の Renderer: {string.Join("、", shoes.Select(s => $"{s.name}（{s.sharedMesh.vertexCount} 頂点）"))}");
        }

        void LateUpdate()
        {
            if (hips == null) return;
            var lowest = float.PositiveInfinity;
            foreach (var renderer in shoes)
            {
                // 着ていない服の靴（表示していない Renderer）は数えない。
                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                renderer.BakeMesh(baked, true);
                baked.GetVertices(vertices);
                var toRoot = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                foreach (var v in vertices) lowest = Mathf.Min(lowest, toRoot.MultiplyPoint3x4(v).y);
            }
            var floor = (propGrounding != null ? propGrounding.Lowered / root.lossyScale.y : 0f) + Clearance;
            if (lowest < floor) hips.position += root.TransformVector(Vector3.up * (floor - lowest));
        }

        void OnDestroy()
        {
            if (baked != null) Destroy(baked);
        }
    }
}
