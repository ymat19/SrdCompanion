using System;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 両膝を正座の角度まで曲げている間だけ、ストッキングの輪郭線を FoldedOutline.shader で描く（AvatarProfile.foldedOutline）。
    // 常に FoldedOutline.shader で描かないのは、脚を組む姿勢などで、膝の裏の布のすぐ後ろにある、もう一方の脚の外形の線まで隠れるため。
    // 実行順は、IK（LimbIK の 9997）が膝の角度を決めたあとにする。
    [DefaultExecutionOrder(10000)]
    public sealed class FoldedOutline : MonoBehaviour
    {
        static readonly int Pull = Shader.PropertyToID("_Pull");
        static readonly int AreaCount = Shader.PropertyToID("_AreaCount");
        static readonly int Areas = Shader.PropertyToID("_Areas");

        [SerializeField] TextAsset profile;

        AvatarProfile.FoldedOutlineArea setting;
        Transform[][] legs;
        Transform root;
        Renderer target;
        Material original, outline;
        MaterialPropertyBlock withoutOutline;

        public bool Folded { get; private set; }

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            setting = AvatarProfile.Parse(profile.text).foldedOutline;
            if (string.IsNullOrEmpty(setting.node)) return;
            var node = AvatarProfile.Find(avatar.transform, setting.node);
            var shader = Shader.Find("SrdCompanion/FoldedOutline");
            if (shader == null || node == null || !node.TryGetComponent<Renderer>(out var renderer))
            {
                Debug.LogWarning($"[FoldedOutline] {setting.node} の Renderer か、SrdCompanion/FoldedOutline のシェーダーが無い");
                return;
            }
            var animator = avatar.GetComponent<Animator>();
            legs = new[]
            {
                new[] { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot },
                new[] { HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot },
            }.Select(leg => leg.Select(animator.GetBoneTransform).ToArray()).ToArray();
            root = avatar.transform;
            original = renderer.sharedMaterial;
            outline = new Material(shader);
            withoutOutline = new MaterialPropertyBlock();
            withoutOutline.SetFloat(MToon.Utils.PropOutlineWidth, 0f);
            target = renderer;
        }

        void LateUpdate()
        {
            if (target == null) return;
            var folded = target.enabled && Array.TrueForAll(legs, IsFolded);
            if (folded == Folded) return;
            Folded = folded;
            if (!folded)
            {
                target.sharedMaterials = new[] { original };
                target.SetPropertyBlock(null, 0);
                return;
            }
            outline.CopyPropertiesFromMaterial(original);
            outline.renderQueue = original.renderQueue + 1;
            outline.SetFloat(Pull, setting.pullMeters * root.lossyScale.y);
            outline.SetInt(AreaCount, setting.areas.Length);
            outline.SetVectorArray(Areas, setting.areas.Select(a => new Vector4(a.min.x, a.min.y, a.max.x, a.max.y)).ToArray());
            target.sharedMaterials = new[] { original, outline };
            target.SetPropertyBlock(withoutOutline, 0);
        }

        void OnDestroy()
        {
            if (outline != null) Destroy(outline);
        }

        // 膝の曲げ角度は、脚を伸ばすと 0 度になる。
        bool IsFolded(Transform[] leg)
        {
            var bend = Vector3.Angle(leg[1].position - leg[0].position, leg[2].position - leg[1].position);
            return bend > setting.minKneeDegrees && bend < setting.maxKneeDegrees;
        }
    }
}
