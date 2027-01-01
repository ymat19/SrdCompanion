using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 上着の裾を、腰と太ももの球で外へ押す。窓を拭く動きは、後ろ姿で腰を左右に大きく振るので、裾の揺れ骨が遅れ、短パンが裾の外に出る
    // （球が無いと、窓を拭く 14.7 秒の 441 フレームのうち 201 フレーム）。VRM は、裾の揺れ骨に体のコライダーを付けていない。
    // いつも付けないのは、立つ姿勢の裾が 1〜2 cm 広がり、寝室の、座る姿勢と寝る姿勢の裾も変わるため。
    public sealed class HemCollider : MonoBehaviour
    {
        VRMSpringBone[] springs = System.Array.Empty<VRMSpringBone>();
        VRMSpringBoneColliderGroup[] groups = System.Array.Empty<VRMSpringBoneColliderGroup>();
        bool shown;

        public static HemCollider Create(GameObject avatar, AvatarProfile.Garment jacket)
        {
            var hem = avatar.AddComponent<HemCollider>();
            if (string.IsNullOrEmpty(jacket.hemBone) || jacket.hipSphere.radius <= 0f) return hem;
            var animator = avatar.GetComponent<Animator>();
            hem.springs = avatar.GetComponentsInChildren<VRMSpringBone>(true).Where(s => s.RootBones.Any(b => b != null && b.name.StartsWith(jacket.hemBone))).ToArray();
            VRMSpringBoneColliderGroup Group(HumanBodyBones bone, params (Vector3 offset, float radius)[] spheres)
            {
                var group = new GameObject("HemCollider").AddComponent<VRMSpringBoneColliderGroup>();
                group.transform.SetParent(animator.GetBoneTransform(bone), false);
                group.Colliders = spheres.Select(s => new VRMSpringBoneColliderGroup.SphereCollider { Offset = s.offset, Radius = s.radius }).ToArray();
                return group;
            }
            var (hip, leg) = (jacket.hipSphere, jacket.legSphere);
            static Vector3 Mirror(Vector3 v) => new(-v.x, v.y, v.z);
            hem.groups = new[]
            {
                Group(HumanBodyBones.Hips, (hip.offset, hip.radius), (Mirror(hip.offset), hip.radius)),
                Group(HumanBodyBones.RightUpperLeg, (leg.offset, leg.radius)),
                Group(HumanBodyBones.LeftUpperLeg, (Mirror(leg.offset), leg.radius)),
            };
            return hem;
        }

        public void Show(bool value)
        {
            if (shown == value) return;
            shown = value;
            foreach (var spring in springs)
            {
                var others = (spring.ColliderGroups ?? System.Array.Empty<VRMSpringBoneColliderGroup>()).Except(groups);
                spring.ColliderGroups = (value ? others.Concat(groups) : others).ToArray();
            }
        }
    }
}
