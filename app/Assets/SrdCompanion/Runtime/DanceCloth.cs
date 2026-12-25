using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 踊る間、服が裂けて見えないように、揺れ骨の動きを直す。上着の裾は、列をとなりの列とそろえる。VRMSpringBone は列ごとに独立して計算し、列どうしをつなぐ設定が無いので
    // （UniVRM の VRMSpringBone の設定は、硬さ、重力、減衰、当たり判定だけ）、速い動きでは列が離れて、裾が裂ける。
    // 揺れ骨（11000）が決めた回転を、そのフレームの表示だけ直す。揺れ骨は毎フレーム元の向きから計算し直すので、結果は次のフレームに残らない。
    [DefaultExecutionOrder(11002)]
    public sealed class DanceCloth : MonoBehaviour
    {
        // となりの列との平均を取る回数。
        const int Passes = 5;
        // 体の表面から裾の骨までの長さ。ショートパンツの厚みを含む。
        const float Margin = 0.035f;
        // そろえてから体の外へ出すのを、くり返す回数。
        const int Rounds = 3;
        // 胸と腰の揺れ骨の、元の向きからの角度（度）の上限。胸は、交差した腕に押されると 7〜10 cm 動いて、キャミソールが伸びる。腰は、踊る速さで
        // 振れて、上着を突き抜ける。
        const float SoftLimit = 18f;

        [SerializeField] TextAsset profile;
        [SerializeField] AvatarDance dance;
        [SerializeField] DanceArms body;

        sealed class Joint
        {
            public Transform Bone;
            // 元の向きと、共通の親から測った、骨の親の元の向き。
            public Quaternion Rest, Parent;
            public Quaternion Swing;
        }

        // 上着の裾かスカート。列を、後ろを挟んで左前から右前へ並べる。上着は前が開いているので、端どうしはつながない。
        sealed class Hem
        {
            public Joint[][] Columns;
            // スカートの列はそろえない。そろえると、上げた脚の上の布が下がり、脚が布を突き抜ける。
            public bool Even;
            public SkinnedMeshRenderer[] Cloths;
        }

        Hem[] hems = System.Array.Empty<Hem>();

        (Transform bone, Quaternion rest)[] soft = System.Array.Empty<(Transform, Quaternion)>();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var settings = AvatarProfile.Parse(profile.text);
            soft = avatar.GetComponentsInChildren<Transform>(true).Where(t => settings.danceSoftBones.Contains(t.name)).Select(t => (t, t.localRotation)).ToArray();
            hems = new[] { FindHem(avatar, settings.jacket.hemBone, true), FindHem(avatar, settings.skirtBone, false) }.Where(h => h != null).ToArray();
        }

        static Hem FindHem(GameObject avatar, string prefix, bool even)
        {
            if (string.IsNullOrEmpty(prefix)) return null;
            var heads = avatar.GetComponentsInChildren<VRMSpringBone>(true).SelectMany(s => s.RootBones).Where(b => b != null && b.name.StartsWith(prefix)).Distinct().ToArray();
            if (heads.Length < 3) return null;
            var center = heads.Aggregate(Vector3.zero, (sum, h) => sum + avatar.transform.InverseTransformPoint(h.position)) / heads.Length;
            float Angle(Transform head)
            {
                var p = avatar.transform.InverseTransformPoint(head.position) - center;
                return Mathf.Atan2(p.x, -p.z);
            }
            var columns = heads.OrderBy(Angle).Select(head =>
            {
                var joints = new List<Joint>();
                var parent = Quaternion.Inverse(avatar.transform.rotation) * head.parent.rotation;
                for (var bone = head; bone != null; bone = bone.childCount > 0 ? bone.GetChild(0) : null)
                {
                    joints.Add(new Joint { Bone = bone, Rest = bone.localRotation, Parent = parent });
                    parent *= bone.localRotation;
                }
                return joints.ToArray();
            }).ToArray();
            var bones = columns.SelectMany(c => c).Select(j => j.Bone).ToHashSet();
            var cloths = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.bones.Any(bones.Contains)).ToArray();
            Debug.Log($"[DanceCloth] 裾の列 {string.Join("、", columns.Select(c => $"{c[0].Bone.name} {c.Length}"))}");
            return new Hem { Columns = columns, Even = even, Cloths = cloths };
        }

        void LateUpdate()
        {
            if (!dance.Moving) return;
            foreach (var (bone, rest) in soft)
            {
                var angle = Quaternion.Angle(rest, bone.localRotation);
                if (angle < 0.1f) continue;
                var limited = SoftLimit * (1f - Mathf.Exp(-angle / SoftLimit));
                bone.localRotation = Quaternion.Slerp(bone.localRotation, Quaternion.Slerp(rest, bone.localRotation, limited / angle), dance.Share);
            }
            Physics.SyncTransforms();
            foreach (var hem in hems)
            {
                if (!hem.Cloths.Any(c => c.enabled && c.gameObject.activeInHierarchy)) continue;
                for (var round = 0; round < Rounds; round++)
                {
                    if (hem.Even) Even(hem.Columns);
                    KeepOutOfBody(hem.Columns);
                }
            }
        }

        void Even(Joint[][] columns)
        {
            foreach (var column in columns)
            foreach (var joint in column)
                joint.Swing = joint.Parent * joint.Bone.localRotation * Quaternion.Inverse(joint.Rest) * Quaternion.Inverse(joint.Parent);
            for (var level = 0; level < columns.Max(c => c.Length); level++)
            {
                var row = columns.Where(c => c.Length > level).Select(c => c[level]).ToArray();
                var swings = row.Select(j => j.Swing).ToArray();
                for (var pass = 0; pass < Passes; pass++)
                {
                    var before = swings.ToArray();
                    for (var i = 0; i < row.Length; i++)
                    {
                        var around = Quaternion.Slerp(before[Mathf.Max(0, i - 1)], before[Mathf.Min(row.Length - 1, i + 1)], 0.5f);
                        swings[i] = Quaternion.Slerp(before[i], around, 0.5f);
                    }
                }
                for (var i = 0; i < row.Length; i++)
                {
                    var joint = row[i];
                    var even = Quaternion.Inverse(joint.Parent) * swings[i] * joint.Parent * joint.Rest;
                    joint.Bone.localRotation = Quaternion.Slerp(joint.Bone.localRotation, even, dance.Share);
                }
            }
        }

        // VRMSpringBone の当たり判定は球だけで、腰と太ももが、球の間から裾を突き抜ける。骨の先を、体の表面の外へ出す。
        void KeepOutOfBody(Joint[][] columns)
        {
            foreach (var column in columns)
            for (var i = 0; i < column.Length; i++)
            {
                var bone = column[i].Bone;
                // 先端の骨には次の骨が無いので、手前の骨と同じ長さだけ先とみなす。
                var tail = i + 1 < column.Length ? column[i + 1].Bone.position : bone.position * 2f - column[i - 1].Bone.position;
                var outward = body.Outward(tail);
                var depth = body.Depth(tail, outward, Margin) * dance.Share;
                if (depth > 0f) bone.rotation = Quaternion.FromToRotation(tail - bone.position, tail + outward * depth - bone.position) * bone.rotation;
            }
        }
    }
}
