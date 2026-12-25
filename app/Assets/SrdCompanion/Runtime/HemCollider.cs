using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 上着の裾を、腰と太ももの球で外へ押す。窓を拭く動きは、後ろ姿で腰を左右に大きく振るので、裾の揺れ骨が遅れ、短パンが裾の外に出る
    // （球が無いと、窓を拭く 14.7 秒の 441 フレームのうち 201 フレーム）。VRM は、裾の揺れ骨に体のコライダーを付けていない。
    // いつも付けないのは、立つ姿勢の裾が 1〜2 cm 広がり、寝室の、座る姿勢と寝る姿勢の裾も変わるため。
    // 身頃のメッシュも、球と同じ間だけ外へ広げる。上半身をひねる場面で、身頃の下に着たインナーが、脇と背中から点になって出るため。揺れ骨の球は、
    // 胸の骨に付く身頃の面を動かせない。
    public sealed class HemCollider : MonoBehaviour
    {
        VRMSpringBone[] springs = System.Array.Empty<VRMSpringBone>();
        VRMSpringBoneColliderGroup[] groups = System.Array.Empty<VRMSpringBoneColliderGroup>();
        const float WidenBy = 0.01f;
        (Mesh mesh, Vector3[] source, Vector3[] wide)[] bodies = System.Array.Empty<(Mesh, Vector3[], Vector3[])>();
        bool shown;

        public static HemCollider Create(GameObject avatar, AvatarProfile.Garment jacket)
        {
            var hem = avatar.AddComponent<HemCollider>();
            if (string.IsNullOrEmpty(jacket.hemBone) || jacket.hipSphere.radius <= 0f) return hem;
            hem.bodies = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => jacket.meshes.Contains(r.name)).Select(r => r.sharedMesh).Distinct()
                .Select(mesh => (mesh, mesh.vertices, mesh.vertices.Select(Widen).ToArray())).ToArray();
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

        // 体の中心の軸から外へ、脇の下（高さ 0.95〜1.1 m）から下だけを広げる。
        static Vector3 Widen(Vector3 p) => p + new Vector3(p.x, 0f, p.z).normalized * (WidenBy * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(1.1f, 0.95f, p.y)));

        public void Show(bool value)
        {
            if (shown == value) return;
            shown = value;
            foreach (var (mesh, source, wide) in bodies) mesh.vertices = value ? wide : source;
            foreach (var spring in springs)
            {
                var others = (spring.ColliderGroups ?? System.Array.Empty<VRMSpringBoneColliderGroup>()).Except(groups);
                spring.ColliderGroups = (value ? others.Concat(groups) : others).ToArray();
            }
        }
    }
}
