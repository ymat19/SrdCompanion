using ChatdollKit;
using ChatdollKit.Model;
using Unity.Cinemachine;
using UnityEngine;

namespace SrdCompanion
{
    // 会話が無い間の寝る動き（Item 69）。ChatdollKit の AIAvatar は、会話が終わって idleTimeout の秒数が経つと Sleep のモードに
    // なる（AIAvatar.UpdateMode）。ChatdollKit の作者の README は、そのモードを待機のアニメーションの切り替えに使う方法として、
    // ModelController.AddIdleAnimation の mode "sleep" を挙げている。Sleep のモードの間だけ、ModelController.ChangeIdlingModeAsync で
    // 待機のモードを "sleep" にし、出たら "normal" に戻す。寝る姿勢は床に横になるので、端末の画面のカメラ（CameraFraming の立っている
    // 構図）には映らない。ELF-MN1 を接続していない間は、Cinemachine の Group Framing で、頭、腰、両足を撮る（座る身振りの
    // AvatarSeat と同じ既製品）。
    public sealed class AvatarSleep : MonoBehaviour
    {
        public const string SleepMode = "sleep";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] ModelController modelController;
        // IMERIS.json の sleepMixes があるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSleep;
        [SerializeField] CameraFraming framing;
        [SerializeField] CinemachineBrain brain;
        [SerializeField] CinemachineCamera sleepCamera;
        [SerializeField] CinemachineTargetGroup targetGroup;

        bool ready;
        bool sleeping;
        bool connected;
        bool onScreen;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (!hasSleep) return;
            var animator = avatar.GetComponent<Animator>();
            foreach (var bone in new[] { HumanBodyBones.Head, HumanBodyBones.Hips, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot })
                targetGroup.AddMember(animator.GetBoneTransform(bone), 1f, 0f);
            ready = true;
        }

        // SrdDisplaySwitch.ConnectionChanged から受ける。
        public void OnDisplayConnectionChanged(bool value)
        {
            connected = value;
        }

        void Update()
        {
            if (!ready) return;
            var nowSleeping = aiAvatar.Mode == AIAvatar.AvatarMode.Sleep;
            if (nowSleeping != sleeping)
            {
                sleeping = nowSleeping;
                Debug.Log($"[AvatarSleep] 待機のモード: {(sleeping ? SleepMode : "normal")}");
                _ = modelController.ChangeIdlingModeAsync(sleeping ? SleepMode : "normal");
            }
            var wantOnScreen = sleeping && !connected;
            if (wantOnScreen && !onScreen)
            {
                // 立っている構図のカメラの位置から始める。向きと距離は、Rotation Composer と Group Framing が決める。
                var start = brain.transform.position;
                sleepCamera.transform.SetPositionAndRotation(start, brain.transform.rotation);
                sleepCamera.Lens = LensSettings.FromCamera(brain.GetComponent<Camera>());
                sleepCamera.gameObject.SetActive(true);
                brain.enabled = true;
                onScreen = true;
            }
            else if (!wantOnScreen && onScreen)
            {
                brain.enabled = false;
                sleepCamera.gameObject.SetActive(false);
                framing.Restore();
                onScreen = false;
            }
        }
    }
}
