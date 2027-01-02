using System.Linq;
using RootMotion.FinalIK;
using SRD.Core;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // アバターの上半身と頭を、見る人の方へ向ける。ELF-MN1 につないでいる間は SRD プラグインが追う見る人の位置
    // （SRDCameras の WatcherCameraObject。Sony の LookAt のサンプルと同じ）、つながっていないときは端末の画面の
    // カメラを見る。Final IK の LookAtIK を、同梱の説明書の「Adding LookAtIK in runtime」のとおり、アバターを
    // 読み込んだあとに AddComponent して solver.SetChain で組み、目標への追い方はデモの LookAtController に任せる。
    // 目の骨は LookAtIK に渡さない。UniVRM の VRMLookAtHead が目を動かしているので、同じ骨を二重に動かさない。
    // AvatarBootstrap.AvatarReady で、読み込まれたアバターを受けて組む。
    public sealed class AvatarLookAt : MonoBehaviour
    {
        [SerializeField] Camera screenCamera;
        [SerializeField] PortraitSRDManager srdManager;
        [SerializeField] TextAsset profile;
        [SerializeField] AvatarActivity activity;
        // 利用者が視点を回している間も、アバターが見る位置は、回す前の見る人の位置にする（Item 89）。見る位置を回した視点に合わせると、
        // LookAtController の RootRotation（maxRootAngle の既定値 45 度を超えると、ルートを目標へ向ける）が、アバターのルートを視点に向け続け、
        // 回しても側面と背面が見えない。
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] AvatarDance dance;

        Transform target;
        SRDCameras srdCameras;
        LookAtIK ik;
        LookAtController controller;
        Animator animator;
        int additiveLayer;
        int[] releasingAdditive;
        int[] releasingBase;
        // 視線を外す間も、外す直前に LookAtIK が頭と背骨を上下に回していた分を残す身振り（AvatarProfile.Motion.keepLookAt）。待機のクリップの頭は
        // 見る人の高さより下を向いているので、残さないと、首を振る間と振り終わったあとに、うつむいて見える。Final IK の LookAtController と
        // LookAtIK には、重みを下げたあとの姿勢を選ぶ設定が無い（2.5.0 のソースで確認した）。
        int[] keeping;
        Transform[] bones;
        Quaternion[] beforeIk;
        Vector3[] rights;
        Quaternion[] kept;
        bool hasKept;
        // kept を、覚えた分ではなく、Probe で求めたか。
        bool probed;
        bool probing;
        bool releasingNow;
        float keepWeight;
        // LookAtIK がほぼ全部かかっているとみなす重み。
        const float FullWeight = 0.95f;

        // 見る人の位置。ELF-MN1 につないでいる間は見る人の目、つながっていないときは画面のカメラ。アバターの見る先と違って、利用者が視点を
        // 回したあとの位置である。
        public Vector3 Viewpoint { get; private set; }

        void Awake()
        {
            target = new GameObject("LookAtTarget").transform;
        }

        void LateUpdate()
        {
            if (ik == null) return;
            // うなずき、首振り（加算のレイヤー）と、頭と背骨をクリップのままにするアクティビティ（activities の releaseLookAt。
            // Item 74）の間だけ、LookAtController の weight を 0 にする。上げ下げは LookAtController が weightSmoothTime で
            // 滑らかにする（Final IK の LookAtController の「blend in/out of LookAtIK weight」）。
            var additive = animator.GetCurrentAnimatorStateInfo(additiveLayer).shortNameHash;
            var clipOnly = releasingBase.Contains(animator.GetCurrentAnimatorStateInfo(0).shortNameHash)
                || activity.Current.releaseLookAt
                || dance.Moving;
            var releasing = clipOnly || releasingAdditive.Contains(additive);
            controller.weight = releasing ? 0f : 1f;
            // LookAtIK の重みがほぼ 1 なら、足す分（AfterIk の 1 - weight）がまだ小さいので、すぐ全部残す。別の身振りのあとで重みが下がっている
            // ときは、1 フレームで頭が動かないように、weightSmoothTime 秒かけて増やす。
            if (keeping.Contains(additive) && !clipOnly)
                keepWeight = ik.solver.IKPositionWeight >= FullWeight ? 1f : Mathf.MoveTowards(keepWeight, 1f, Time.deltaTime / controller.weightSmoothTime);
            // 残さない身振りかアクティビティに移ったら、残した分を weightSmoothTime 秒で 0 に戻す。
            else if (releasing) keepWeight = Mathf.MoveTowards(keepWeight, 0f, Time.deltaTime / controller.weightSmoothTime);
            // 視線が戻り切るまでは残す（足す割合は AfterIk が、戻った分だけ減らす）。
            else if (ik.solver.IKPositionWeight >= 1f) keepWeight = 0f;
            // アクティビティと踊りのあとは、体の姿勢が変わっているので、前に覚えた分を使わず、Probe で求める。うなずきなど、ほかの身振りのあとは使う。
            if (clipOnly && keepWeight == 0f) hasKept = false;
            releasingNow = releasing;
            if (srdManager.IsConnectionActive)
            {
                srdCameras ??= new SRDCameras(srdManager);
                Viewpoint = srdCameras.WatcherCameraObject.transform.position;
            }
            else
            {
                srdCameras = null;
                Viewpoint = screenCamera.transform.position;
            }
            target.position = fit.NeutralViewpoint(Viewpoint);
        }

        void BeforeIk()
        {
            if (probing) return;
            for (var i = 0; i < bones.Length; i++)
            {
                beforeIk[i] = bones[i].localRotation;
                // アバターの右を、骨のローカルで表した軸。LookAtIK のあとの骨で求めると、見る人が横にいるときに、頭が横へ傾いて残る。
                rights[i] = Quaternion.Inverse(bones[i].rotation) * ik.transform.right;
            }
        }

        void AfterIk()
        {
            if (probing) return;
            var weight = ik.solver.IKPositionWeight;
            // 視線がほぼ全部かかっている間だけ、LookAtIK が回した分を覚える。身振りへ移る途中も覚えるのは、前の待機や身振りの姿勢が残っている
            // 間の分を使うと、移ったあとの姿勢で上下がずれるためである。
            if (!releasingNow && keepWeight == 0f && weight >= FullWeight)
            {
                for (var i = 0; i < bones.Length; i++) kept[i] = Pitch(Quaternion.Inverse(beforeIk[i]) * bones[i].localRotation, rights[i]);
                (hasKept, probed) = (true, false);
            }
            if (keepWeight == 0f) return;
            // 視線が戻り切る前に始まった身振り（座る動作や踊りの直後）では、覚えた分が無い。ベースのレイヤーが遷移している間は、姿勢が変わり続けるので、
            // 求め直す。
            if (!hasKept || (probed && animator.IsInTransition(0))) Probe();
            // LookAtIK の重みが下がった分だけ、覚えた回転を足す。重みが 1 なら足さず、0 なら全部足すので、外すときも戻すときも、向きが
            // 1 フレームで変わらない（頭に対する効きは重みに比例しないので、途中で少しずれる）。
            for (var i = 0; i < bones.Length; i++)
                bones[i].localRotation *= Quaternion.Slerp(Quaternion.identity, kept[i], keepWeight * (1f - weight));
        }

        // いまの姿勢から、LookAtIK が全部かかったときに回す分を求める。骨と重みは元に戻す。
        void Probe()
        {
            var (weight, position) = (ik.solver.IKPositionWeight, ik.solver.IKPosition);
            var solved = bones.Select(b => b.localRotation).ToArray();
            for (var i = 0; i < bones.Length; i++) bones[i].localRotation = beforeIk[i];
            // LookAtController は、重みが 0 の間は IKPosition を更新しないので、目標の位置を渡す。近い目標は、LookAtController の ApplyMinDistance と
            // 同じく、pivotOffsetFromRoot の位置から minDistance まで離す。
            var pivot = ik.transform.position + ik.transform.rotation * controller.pivotOffsetFromRoot;
            var toTarget = target.position - pivot;
            (ik.solver.IKPositionWeight, ik.solver.IKPosition) = (1f, pivot + toTarget.normalized * Mathf.Max(toTarget.magnitude, controller.minDistance));
            probing = true;
            try { ik.solver.Update(); }
            finally { probing = false; }
            for (var i = 0; i < bones.Length; i++)
            {
                kept[i] = Pitch(Quaternion.Inverse(beforeIk[i]) * bones[i].localRotation, rights[i]);
                bones[i].localRotation = solved[i];
            }
            (ik.solver.IKPositionWeight, ik.solver.IKPosition) = (weight, position);
            (hasKept, probed) = (true, true);
        }

        // 回転のうち、axis まわりの分だけを返す（上下の向きだけを残す）。左右の分を残すと、身振りへ移る途中に LookAtIK が首振りを戻していた分が
        // 混ざり、振り終わったあとに頭が約 6 度横を向いたまま残った。
        static Quaternion Pitch(Quaternion rotation, Vector3 axis)
        {
            var along = Vector3.Project(new Vector3(rotation.x, rotation.y, rotation.z), axis);
            return new Quaternion(along.x, along.y, along.z, rotation.w).normalized;
        }

        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            // Animator が持っていない骨（VRM で省ける UpperChest など）は除く。説明書の「bones can be skipped」のとおり。
            var spine = new[] { HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck }
                .Select(animator.GetBoneTransform).Where(t => t != null).ToArray();
            ik = avatar.AddComponent<LookAtIK>();
            ik.solver.SetChain(spine, animator.GetBoneTransform(HumanBodyBones.Head), new Transform[0], avatar.transform);
            ik.solver.eyesWeight = 0f;

            controller = avatar.AddComponent<LookAtController>();
            controller.ik = ik;
            controller.target = target;

            bones = spine.Append(ik.solver.head.transform).ToArray();
            beforeIk = new Quaternion[bones.Length];
            rights = new Vector3[bones.Length];
            kept = new Quaternion[bones.Length];
            hasKept = probed = probing = releasingNow = false;
            keepWeight = 0f;
            ik.solver.OnPreUpdate += BeforeIk;
            ik.solver.OnPostUpdate += AfterIk;

            avatar.GetComponent<VRMLookAtHead>().Target = target;
            this.animator = animator;
            additiveLayer = animator.GetLayerIndex(AnimatorBuilderNames.AdditiveLayerName);
            var gestures = AvatarProfile.Parse(profile.text).gestures;
            releasingAdditive = gestures.Where(g => g.layer && g.releaseLookAt).Select(g => Animator.StringToHash(g.name)).ToArray();
            releasingBase = gestures.Where(g => !g.layer && g.releaseLookAt).Select(g => Animator.StringToHash(g.name)).ToArray();
            keeping = gestures.Where(g => g.layer && g.releaseLookAt && g.keepLookAt).Select(g => Animator.StringToHash(g.name)).ToArray();
            Debug.Log($"[LookAt] LookAtIK を組んだ: 背骨 {spine.Length} 本、頭 {ik.solver.head.transform.name}");
        }
    }
}
