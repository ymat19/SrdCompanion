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

        Transform target;
        SRDCameras srdCameras;
        LookAtIK ik;
        LookAtController controller;
        Animator animator;
        int additiveLayer;
        int[] releasingStates;

        void Awake()
        {
            target = new GameObject("LookAtTarget").transform;
        }

        void LateUpdate()
        {
            if (ik == null) return;
            // うなずきと首振りの間だけ、LookAtController の weight を 0 にする。上げ下げは LookAtController が
            // weightSmoothTime で滑らかにする（Final IK の LookAtController の「blend in/out of LookAtIK weight」）。
            var state = animator.GetCurrentAnimatorStateInfo(additiveLayer).shortNameHash;
            controller.weight = releasingStates.Contains(state) ? 0f : 1f;
            if (srdManager.IsConnectionActive)
            {
                srdCameras ??= new SRDCameras(srdManager);
                target.position = srdCameras.WatcherCameraObject.transform.position;
            }
            else
            {
                srdCameras = null;
                target.position = screenCamera.transform.position;
            }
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

            avatar.GetComponent<VRMLookAtHead>().Target = target;
            this.animator = animator;
            additiveLayer = animator.GetLayerIndex(AnimatorBuilderNames.AdditiveLayerName);
            releasingStates = AvatarProfile.Parse(profile.text).gestures.Where(g => g.layer && g.releaseLookAt)
                .Select(g => Animator.StringToHash(g.name)).ToArray();
            Debug.Log($"[LookAt] LookAtIK を組んだ: 背骨 {spine.Length} 本、頭 {ik.solver.head.transform.name}");
        }
    }
}
