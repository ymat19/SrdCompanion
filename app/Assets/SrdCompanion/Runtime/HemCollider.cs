using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 上着の裾を、腰と太ももの球で外へ押す。窓を拭く、ベッドや椅子から立つなど、腰を速く動かす動作では、裾の揺れ骨が遅れ、短パンが裾の外に出る
    // （球が無いと、窓を拭く 14.7 秒の 441 フレームのうち 201 フレーム）。VRM は、裾の揺れ骨に体のコライダーを付けていない。
    // 動作ごとに付け外しすると、外した直後に裾が動き、付けない動作では突き抜けが残るので、いつも付ける。立つ姿勢と座る姿勢の裾は、1〜3 cm 広がる。
    public static class HemCollider
    {
        public static void Attach(GameObject avatar, AvatarProfile.Garment jacket)
        {
            if (string.IsNullOrEmpty(jacket.hemBone) || jacket.hipSphere.radius <= 0f) return;
            var animator = avatar.GetComponent<Animator>();
            var springs = avatar.GetComponentsInChildren<VRMSpringBone>(true).Where(s => s.RootBones.Any(b => b != null && b.name.StartsWith(jacket.hemBone))).ToArray();
            VRMSpringBoneColliderGroup Group(HumanBodyBones bone, params (Vector3 offset, float radius)[] spheres)
            {
                var group = new GameObject("HemCollider").AddComponent<VRMSpringBoneColliderGroup>();
                group.transform.SetParent(animator.GetBoneTransform(bone), false);
                group.Colliders = spheres.Select(s => new VRMSpringBoneColliderGroup.SphereCollider { Offset = s.offset, Radius = s.radius }).ToArray();
                return group;
            }
            var (hip, leg) = (jacket.hipSphere, jacket.legSphere);
            static Vector3 Mirror(Vector3 v) => new(-v.x, v.y, v.z);
            var groups = new[]
            {
                // 左右の球だけだと、椅子に座る姿勢で、裾の列が間に落ちて左右に分かれ、背中の中央が割れるので、真ん中にも置く。
                Group(HumanBodyBones.Hips, (hip.offset, hip.radius), (new Vector3(0f, hip.offset.y, hip.offset.z), hip.radius), (Mirror(hip.offset), hip.radius)),
                Group(HumanBodyBones.RightUpperLeg, (leg.offset, leg.radius)),
                Group(HumanBodyBones.LeftUpperLeg, (Mirror(leg.offset), leg.radius)),
            };
            foreach (var spring in springs)
                spring.ColliderGroups = (spring.ColliderGroups ?? System.Array.Empty<VRMSpringBoneColliderGroup>()).Concat(groups).ToArray();
        }
    }
}
