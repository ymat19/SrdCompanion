using System.Collections.Generic;
using System.Linq;
using RootMotion.FinalIK;
using UnityEngine;

namespace SrdCompanion
{
    // 踊る間、手が画面の外に出る分と、体に入る分だけ、腕を直す。モーションは、舞台の上で、別の体型のために作られている。
    // 画面の外に出る分は、手の振れ幅を縮める。縦の画面のために作られた踊りは、動きの側を枠に収める（Dance Spirit の「The Serious Dancer's
    // Guide to TikTok」）。構図を引いて収める方法は、アバターが小さくなるので採らない。
    // 体に入る分は、Final IK の LimbIK で、手首を体の表面の外へ動かす。Final IK 2.5.0 の PenetrationAvoidance を使わないのは、FullBodyBipedIK の
    // 全身の計算が要り、1 本の Raycast で 1 点しか調べないので、指が体に入る分を求められないためである。Unity の Humanoid のリターゲットにも、
    // 手と体の表面を離す機能は無い（AnimationClipPlayable、HumanPoseHandler、ModelImporter の文書を見た）。
    // 体の位置と構図が決まったあと、足の IK（9997）より先に動かす。
    [DefaultExecutionOrder(9000)]
    public sealed class DanceArms : MonoBehaviour
    {
        // 画面の中ほどから、手を収める端までと、縮め始める所までの、画面の幅と高さに対する割合。
        const float EdgeLimit = 0.49f;
        const float SideKnee = 0.25f;
        const float TopKnee = 0.42f;
        const float Forward = 0.5f;
        // 指の骨から、指の表面までの長さと、服の厚み。
        const float FingerRadius = 0.018f;
        const float RayLength = 0.6f;
        const float PushLimit = 0.15f;
        const float PushSmoothTime = 0.06f;

        [SerializeField] AvatarDance dance;
        [SerializeField] SrdViewSpaceFit fit;

        sealed class Arm
        {
            public Transform Shoulder, Hand;
            public Transform[] Points, Ends;
            public LimbIK Ik;
            public Vector3 Push, PushVelocity;
        }

        Arm[] arms = System.Array.Empty<Arm>();
        MeshCollider[] body = System.Array.Empty<MeshCollider>();
        Transform root, hips, neck;
        (System.Func<Vector3, (float u, float v)> project, Vector3 right, Vector3 eye) view;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var animator = avatar.GetComponent<Animator>();
            (hips, neck) = (animator.GetBoneTransform(HumanBodyBones.Hips), animator.GetBoneTransform(HumanBodyBones.Neck));
            arms = new[] { true, false }.Select(left =>
            {
                var hand = animator.GetBoneTransform(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                var upper = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                var ik = avatar.AddComponent<LimbIK>();
                ik.solver.SetChain(upper, animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm), hand, root);
                ik.solver.goal = left ? AvatarIKGoal.LeftHand : AvatarIKGoal.RightHand;
                ik.solver.bendModifier = IKSolverLimb.BendModifier.Animation;
                ik.solver.maintainRotationWeight = 1f;
                ik.solver.IKPositionWeight = 1f;
                ik.solver.IKRotationWeight = 0f;
                // LateUpdate から、手を動かすときだけ解く。
                ik.enabled = false;
                var bones = Enumerable.Range((int)(left ? HumanBodyBones.LeftThumbProximal : HumanBodyBones.RightThumbProximal), 15)
                    .Select(i => animator.GetBoneTransform((HumanBodyBones)i)).Where(t => t != null).Prepend(hand).ToArray();
                var ends = Enumerable.Range(0, 5).Select(i => animator.GetBoneTransform((left ? HumanBodyBones.LeftThumbDistal : HumanBodyBones.RightThumbDistal) + i * 3)).Where(t => t != null).ToArray();
                return new Arm { Shoulder = upper, Hand = hand, Points = bones, Ends = ends, Ik = ik };
            }).ToArray();
            BuildBody(avatar, animator);
        }

        // 胴と太ももの表面。骨ごとの頂点の凸包にする（Unreal Engine の Physics Asset の Single Convex Hull と同じ）。
        void BuildBody(GameObject avatar, Animator animator)
        {
            Transform[] Bones(params HumanBodyBones[] ids) => ids.Select(animator.GetBoneTransform).Where(t => t != null).ToArray();
            var parts = Bones(HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg);
            var ends = Bones(HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder, HumanBodyBones.Neck, HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg);
            var hands = arms.Select(a => a.Hand).ToArray();
            Transform PartOf(Transform bone)
            {
                for (; bone != null; bone = bone.parent)
                {
                    if (ends.Contains(bone)) return null;
                    if (parts.Contains(bone)) return bone;
                }
                return null;
            }
            // 手の皮膚を持つメッシュを、体の皮膚とみなす。
            var skin = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null)
                .OrderByDescending(r => r.sharedMesh.boneWeights.Count(w => hands.Any(h => r.bones[w.boneIndex0] != null && r.bones[w.boneIndex0].IsChildOf(h)))).First();
            var (vertices, weights, bones) = (skin.sharedMesh.vertices, skin.sharedMesh.boneWeights, skin.bones);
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
                var collider = new GameObject("DanceBody").AddComponent<MeshCollider>();
                collider.transform.SetParent(p.Key, false);
                (collider.convex, collider.isTrigger, collider.sharedMesh, collider.enabled) = (true, true, mesh, false);
                return collider;
            }).ToArray();
            Debug.Log($"[DanceArms] 体の表面 {string.Join("、", body.Select(b => $"{b.sharedMesh.name} {b.sharedMesh.vertexCount}"))}");
        }

        void LateUpdate()
        {
            var on = dance.Moving && body.Length > 0;
            if (body.Length > 0 && body[0].enabled != on)
            {
                foreach (var part in body) part.enabled = on;
                foreach (var arm in arms) (arm.Push, arm.PushVelocity) = (Vector3.zero, Vector3.zero);
            }
            if (!on) return;
            Physics.SyncTransforms();
            view = fit.StandingView();
            foreach (var arm in arms)
            {
                KeepInFrame(arm, dance.Share);
                KeepOutOfBody(arm, dance.Share);
            }
        }

        // 手首、指の関節、指先。指先の骨は無いので、第 1 関節から、その手前の骨と同じ長さだけ先とみなす。
        static Vector3[] Reach(Arm arm) => arm.Points.Select(p => p.position)
            .Concat(arm.Ends.Select(e => e.position * 2f - e.parent.position)).ToArray();

        // 手のいちばん外の点が画面の辺に近いほど、手の振れ幅を縮める。辺の手前で止めると、手が壁に沿って滑るように動き、腕を肩から回して
        // 収めると、腕が伸びきる付近で手の速さが飛ぶ。
        void KeepInFrame(Arm arm, float share)
        {
            var (side, up) = (0f, 0f);
            var (left, right, top) = (1f, 0f, 0f);
            foreach (var point in Reach(arm))
            {
                var (u, v) = view.project(point);
                (left, right, top) = (Mathf.Min(left, u), Mathf.Max(right, u), Mathf.Max(top, v));
            }
            side = Squeeze(right - 0.5f, SideKnee) - Squeeze(0.5f - left, SideKnee);
            up = Squeeze(top - 0.5f, TopKnee);
            if (side == 0f && up == 0f) return;
            var hand = arm.Hand.position;
            var here = view.project(hand);
            const float Step = 0.01f;
            var move = view.right * (side * Step / (view.project(hand + view.right * Step).u - here.u)) + Vector3.up * (up * Step / (view.project(hand + Vector3.up * Step).v - here.v));
            // 縮めた分の一部を見る人の側へ出し、肘の曲がりを小さくする。
            var toEye = Vector3.ProjectOnPlane(view.eye - hand, Vector3.up).normalized;
            Move(arm, (move + toEye * (move.magnitude * Forward)) * share);
        }

        // 画面の中ほどからの距離 x が knee を超えた分を、EdgeLimit に近づくように縮める量（0 以下）。
        static float Squeeze(float x, float knee) =>
            x <= knee ? 0f : knee + (EdgeLimit - knee) * (1f - Mathf.Exp(-(x - knee) / (EdgeLimit - knee))) - x;

        static void Move(Arm arm, Vector3 offset)
        {
            arm.Ik.solver.IKPosition = arm.Hand.position + offset;
            arm.Ik.solver.Update();
        }

        // 体の軸から点への、水平の向き。
        public Vector3 Outward(Vector3 point)
        {
            var spine = (neck.position - hips.position).normalized;
            return Vector3.ProjectOnPlane(point - hips.position - spine * Vector3.Dot(point - hips.position, spine), Vector3.up).normalized;
        }

        // 点を outward の向きに動かして、体の表面から margin だけ離すのに要る長さ。
        public float Depth(Vector3 point, Vector3 outward, float margin)
        {
            var depth = 0f;
            foreach (var part in body)
                if (part.Raycast(new Ray(point + outward * RayLength, -outward), out var hit, RayLength + margin)) depth = Mathf.Max(depth, RayLength + margin - hit.distance);
            return depth;
        }

        // 手を、体の軸から水平に外へ動かす。ComputePenetration の向きを使わないのは、骨ごとの凸包のいちばん近い面が、隣の骨との境目（体の中）に
        // なることがあり、腰に当てた手が脇の下まで上がるためである。
        void KeepOutOfBody(Arm arm, float share)
        {
            var points = Reach(arm);
            var center = points.Aggregate(Vector3.zero, (sum, p) => sum + p) / points.Length;
            var outward = Outward(center);
            var push = points.Max(p => Depth(p, outward, FingerRadius));
            arm.Push = Vector3.SmoothDamp(arm.Push, outward * Mathf.Min(push, PushLimit), ref arm.PushVelocity, PushSmoothTime);
            if (arm.Push.sqrMagnitude > 1e-8f) Move(arm, arm.Push * share);
        }
    }
}
