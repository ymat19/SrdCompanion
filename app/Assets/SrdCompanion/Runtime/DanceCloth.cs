using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 服が裂けたり、肌が服の外へ出たりしないように、揺れ骨の動きを直す。胸の揺れ骨はいつも、腰の揺れ骨は踊る間と横になる間、上着の裾とスカートは踊る間だけ直す（上着の裾は、スマホのビーズクッションから立つ間も、列をそろえる）。上着の裾は、列をとなりの列とそろえる。VRMSpringBone は列ごとに独立して計算し、列どうしをつなぐ設定が無いので
    // （UniVRM 0.127.2 の VRMSpringBone.cs）、速い動きでは列が離れて、裾が裂ける。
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
        // 胸と腰の揺れ骨の、1 本ごとの、元の向きからの角度（度）の上限。胸は、交差した腕に押されると 7〜10 cm 動いて、キャミソールが伸びる。腰は、踊る速さで
        // 振れて、上着を突き抜ける。
        const float SoftLimit = 18f;
        // 踊る間と横になる間のほかの、胸の揺れ骨の、同じ角度（度）の上限。EverydayFrom までは変えないので、ふだんの揺れは元のままである。
        // 曲げた腕に押されると、listen の身振りで 55 度、座って読む間で 43 度まで曲がり、左右の胸の布が中央で段違いに重なって、布と紐が
        // 腕の下から突き出る。
        const float EverydayFrom = 8f, EverydayLimit = 18f;
        // ベッドで横になる間の、同じ角度の上限。左を下にして寝るので、左の胸が左腕に下から押されて 50 度ほど曲がり、肌が服の外へ出る。
        // SoftLimit を使わないのは、胸が元の向きに近いほど、下にある左腕が服の手前に出て見えるため。40 度では、メイド服の胸の布から、
        // 下の布と肌の小片が出る。60 度では、白い服の胸に肌の筋が残る。
        const float LyingLimit = 50f;
        // 上着の裾の、元の向きからの角度（度）の上限。回る踊りでは、前の端の列が真横まで振れて、裾の角が突き出す。
        const float HemLimit = 35f;

        // 踊り以外で、裾の列をそろえる割合を、0 と 1 の間で変える秒数。
        const float EvenSeconds = 0.4f;

        [SerializeField] TextAsset profile;
        [SerializeField] AvatarDance dance;
        [SerializeField] DanceArms body;
        [SerializeField] AvatarActivity activity;

        sealed class Joint
        {
            public Transform Bone;
            // 元の向きと、共通の親から測った、骨の親の元の向き。
            public Quaternion Rest, Parent;
            public Quaternion Swing, Before;
        }

        // 上着の裾かスカート。列を、後ろを挟んで左前から右前へ並べる。上着は前が開いているので、端どうしはつながない。
        sealed class Hem
        {
            public Joint[][] Columns;
            // 同じ段の骨を、列の並びのまま並べたもの。
            public Joint[][] Rows;
            // スカートの列はそろえない。そろえると、上げた脚の上の布が下がり、脚が布を突き抜ける。
            public bool Even;
            public SkinnedMeshRenderer[] Cloths;
        }

        Hem[] hems = System.Array.Empty<Hem>();
        // Outro の間、上着の裾の列をそろえるアクティビティ（スマホ）。腰が速く上がって、前の裾の列が別々にひねられ、ポケットの内側の暗い面が
        // 外側の面より前に出て、黒い穴のように見えるため（2027-01-03 に、PC の Unity で、黒い画素の面を調べた）。
        string[] evenIds = System.Array.Empty<string>();
        float evenShare;

        // danceSoftBones の骨（roots）と、その先の骨を含むもの（soft）。先の骨も根元と別に曲がるので、根元だけを抑えても、布は大きくずれる。
        (Transform bone, Quaternion rest)[] roots = System.Array.Empty<(Transform, Quaternion)>();
        (Transform bone, Quaternion rest)[] soft = System.Array.Empty<(Transform, Quaternion)>();
        // soft のうち、胸の骨と、その先の骨。
        (Transform bone, Quaternion rest)[] bust = System.Array.Empty<(Transform, Quaternion)>();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var settings = AvatarProfile.Parse(profile.text);
            (Transform, Quaternion)[] Chain(IEnumerable<Transform> heads) => heads.SelectMany(h => h.GetComponentsInChildren<Transform>(true)).Where(t => t.childCount > 0).Select(t => (t, t.localRotation)).ToArray();
            roots = avatar.GetComponentsInChildren<Transform>(true).Where(t => settings.danceSoftBones.Contains(t.name)).Select(t => (t, t.localRotation)).ToArray();
            soft = Chain(roots.Select(r => r.bone));
            bust = Chain(roots.Select(r => r.bone).Where(b => settings.bust.bones.Contains(b.name)));
            evenIds = settings.jacket.evenInOutro;
            hems = new[] { FindHem(avatar, settings.jacket, true), FindHem(avatar, settings.skirt, false) }.Where(h => h != null).ToArray();
        }

        static Hem FindHem(GameObject avatar, AvatarProfile.Garment garment, bool even)
        {
            if (string.IsNullOrEmpty(garment.hemBone)) return null;
            var heads = avatar.GetComponentsInChildren<VRMSpringBone>(true).SelectMany(s => s.RootBones).Where(b => b != null && b.name.StartsWith(garment.hemBone)).Distinct().ToArray();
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
            var cloths = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => garment.meshes.Contains(r.name)).ToArray();
            Debug.Log($"[DanceCloth] 裾の列 {string.Join("、", columns.Select(c => $"{c[0].Bone.name} {c.Length}"))}");
            return new Hem { Columns = columns, Rows = Enumerable.Range(0, columns.Max(c => c.Length)).Select(level => columns.Where(c => c.Length > level).Select(c => c[level]).ToArray()).ToArray(), Even = even, Cloths = cloths };
        }

        void LateUpdate()
        {
            var lying = 0f;
            var limit = EverydayLimit;
            foreach (var (a, weight) in activity.Weights)
            {
                if (a.lying) lying += weight;
                if (a.bustLimit > 0f) limit += weight * (a.bustLimit - EverydayLimit);
            }
            if (lying > 0f) LimitSoft(roots, LyingLimit, lying);
            LimitBust(limit, (1f - Mathf.Clamp01(lying)) * (1f - dance.Share));
            var rising = !dance.Moving && activity.Ready && activity.CurrentPhase == AvatarActivity.Phase.Outro && evenIds.Contains(activity.Current.id);
            evenShare = Mathf.MoveTowards(evenShare, rising ? 1f : 0f, Time.deltaTime / EvenSeconds);
            // 立った直後に踊りが始まっても、割合が 0 に戻るまでかける。途中でやめると、裾が 1 フレームで跳ぶ。
            if (evenShare > 0f) foreach (var hem in hems) if (hem.Even && Worn(hem.Cloths)) Even(hem.Rows, evenShare);
            if (!dance.Moving) return;
            LimitSoft(soft, SoftLimit, dance.Share);
            Physics.SyncTransforms();
            foreach (var hem in hems)
            {
                if (!Worn(hem.Cloths)) continue;
                for (var round = 0; round < Rounds; round++)
                {
                    if (hem.Even) Even(hem.Rows, dance.Share);
                    KeepOutOfBody(hem.Columns);
                }
            }
        }

        static void LimitSoft((Transform bone, Quaternion rest)[] bones, float limit, float share)
        {
            foreach (var (bone, rest) in bones)
                bone.localRotation = Quaternion.Slerp(bone.localRotation, Limit(rest, bone.localRotation, limit), share);
        }

        void LimitBust(float limit, float share)
        {
            if (share <= 0f) return;
            foreach (var (bone, rest) in bust)
            {
                var angle = Quaternion.Angle(rest, bone.localRotation);
                if (angle <= EverydayFrom) continue;
                var range = Mathf.Max(0.1f, limit - EverydayFrom);
                var limited = EverydayFrom + range * (1f - Mathf.Exp((EverydayFrom - angle) / range));
                bone.localRotation = Quaternion.Slerp(bone.localRotation, Quaternion.Slerp(rest, bone.localRotation, limited / angle), share);
            }
        }

        // rest からの角度を、limit に近づくように縮める。
        static Quaternion Limit(Quaternion rest, Quaternion rotation, float limit)
        {
            var angle = Quaternion.Angle(rest, rotation);
            return angle < 0.1f ? rotation : Quaternion.Slerp(rest, rotation, limit * (1f - Mathf.Exp(-angle / limit)) / angle);
        }

        static bool Worn(SkinnedMeshRenderer[] cloths)
        {
            foreach (var cloth in cloths)
                if (cloth.enabled && cloth.gameObject.activeInHierarchy) return true;
            return false;
        }

        static void Even(Joint[][] rows, float share)
        {
            foreach (var row in rows)
            {
                foreach (var joint in row)
                    joint.Swing = Limit(Quaternion.identity, joint.Parent * joint.Bone.localRotation * Quaternion.Inverse(joint.Rest) * Quaternion.Inverse(joint.Parent), HemLimit);
                for (var pass = 0; pass < Passes; pass++)
                {
                    foreach (var joint in row) joint.Before = joint.Swing;
                    for (var i = 0; i < row.Length; i++)
                    {
                        var around = Quaternion.Slerp(row[Mathf.Max(0, i - 1)].Before, row[Mathf.Min(row.Length - 1, i + 1)].Before, 0.5f);
                        row[i].Swing = Quaternion.Slerp(row[i].Before, around, 0.5f);
                    }
                }
                foreach (var joint in row)
                {
                    var even = Quaternion.Inverse(joint.Parent) * joint.Swing * joint.Parent * joint.Rest;
                    joint.Bone.localRotation = Quaternion.Slerp(joint.Bone.localRotation, even, share);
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
