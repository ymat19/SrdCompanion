using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 上着の裾を、腰と太ももの球で外へ押す。窓を拭く、椅子やベッドから立つなど、腰を速く動かす動作では、裾の揺れ骨が遅れ、短パンが裾の外に出る
    // （球が無いと、窓を拭く 14.7 秒の 441 フレームのうち 201 フレーム）。VRM は、裾の揺れ骨に体のコライダーを付けていない。
    // 座る姿勢と寝る姿勢では、太ももの球が前の裾を跳ね上げるので、太ももの球を外す。寝る姿勢では、腰の球も、体の上の裾を浮かせるので外す。
    // どちらも、姿勢に入り始めるとき（Intro）に外し、起きるか立ち始めるとき（Outro）に戻す。立つ途中は、球が無いと短パンが大きく出る。
    // game だけは、Outro に入っても、太ももが曲がっている間は太ももの球を戻さない。立つクリップが無く、Outro に入ってから約 1 秒座ったままなので、
    // その間に戻すと、裾とポケットが外へ押されて 6.8 倍に伸び、短パンが突き抜ける。同じく立つクリップの無い snack では、球を戻しても崩れず、
    // 戻さないと短パンの見える面積が増えた（平均 1.1 から 2.1 cm²）。
    public sealed class HemCollider : MonoBehaviour
    {
        // 1 フレームで変えると裾が跳ねるので、この秒数で変える。
        const float ChangeSeconds = 0.4f;
        // 太ももが、腰の下の向きからこの角度（度）より曲がっている間は、座っているとみなす。
        const float SeatedBend = 60f;
        VRMSpringBoneColliderGroup.SphereCollider[] hips = System.Array.Empty<VRMSpringBoneColliderGroup.SphereCollider>();
        VRMSpringBoneColliderGroup.SphereCollider[] legs = System.Array.Empty<VRMSpringBoneColliderGroup.SphereCollider>();
        AvatarProfile.Garment jacket;
        AvatarActivity activity;
        Transform pelvis;
        (Transform hip, Transform knee)[] thighs = System.Array.Empty<(Transform, Transform)>();
        float hipShare = 1f;
        float legShare = 1f;

        public static HemCollider Create(GameObject avatar, AvatarProfile.Garment jacket)
        {
            var hem = avatar.AddComponent<HemCollider>();
            if (string.IsNullOrEmpty(jacket.hemBone) || jacket.hipSphere.radius <= 0f) return hem;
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
            HemCenter.Create(avatar, groups[0].transform.parent, springs);
            hem.hips = groups[0].Colliders;
            hem.legs = groups.Skip(1).SelectMany(g => g.Colliders).ToArray();
            hem.pelvis = animator.GetBoneTransform(HumanBodyBones.Hips);
            hem.thighs = new[]
            {
                (animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg), animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg)),
                (animator.GetBoneTransform(HumanBodyBones.RightUpperLeg), animator.GetBoneTransform(HumanBodyBones.RightLowerLeg)),
            };
            hem.jacket = jacket;
            hem.activity = FindFirstObjectByType<AvatarActivity>();
            return hem;
        }

        // AvatarActivity（-8）のあと、揺れ骨（11000）の前に呼ばれる。
        void LateUpdate()
        {
            if (jacket == null || !activity.Ready) return;
            var posed = activity.CurrentPhase != AvatarActivity.Phase.Outro;
            var step = Time.deltaTime / ChangeSeconds;
            hipShare = Mathf.MoveTowards(hipShare, posed && jacket.withoutHipSphere.Contains(activity.Current.id) ? 0f : 1f, step);
            // 次の動作へ直接移る間は、Current が次の動作になるので、移る前の動作も Weights で見る。
            var seated = activity.Weights.Any(w => jacket.withoutLegSphereUntilStanding.Contains(w.activity.id)) && Seated();
            legShare = Mathf.MoveTowards(legShare, seated || posed && jacket.withoutLegSphere.Contains(activity.Current.id) ? 0f : 1f, step);
            foreach (var sphere in hips) sphere.Radius = jacket.hipSphere.radius * hipShare;
            foreach (var sphere in legs) sphere.Radius = jacket.legSphere.radius * legShare;
        }

        // VRM の骨は、束縛姿勢で向きが単位なので、腰の下は -up である。
        bool Seated() => thighs.Any(t => Vector3.Angle(-pelvis.up, t.knee.position - t.hip.position) > SeatedBend);
    }
}
