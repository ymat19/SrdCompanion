using ChatdollKit;
using ChatdollKit.Model;
using Unity.Cinemachine;
using UnityEngine;

namespace SrdCompanion
{
    // 会話が無い間の寝る動き（Item 69）。ChatdollKit の AIAvatar は、会話が終わって idleTimeout の秒数が経つと Sleep のモードに
    // なる（AIAvatar.UpdateMode）。ChatdollKit の作者の README は、そのモードを待機のアニメーションの切り替えに使う方法として、
    // ModelController.AddIdleAnimation の mode "sleep" を挙げている。Sleep のモードの間だけ、ModelController.ChangeIdlingModeAsync で
    // 待機のモードを "sleep" にし、出たら "normal" に戻す。
    // 寝る姿勢は床に横になるので、端末の画面のカメラ（CameraFraming の立っている構図）には映らない。ELF-MN1 を接続していない間は、
    // 座る身振りの AvatarSeat と同じ既製品（Cinemachine の Rotation Composer と Group Framing）で、頭と腰を画面に収める。構図の
    // リファレンスは、VRSuya「VRChat AFK 3種セット」の BOOTH の商品ページの、寝るモード（すやすや）の紹介のスクリーンショットで、
    // 横向きに寝た顔の正面、床に近い高さにカメラがある。
    // カメラは、寝ている頭の高さ、顔の正面（ルートの +Z。VRSuya の Sleeping のクリップは、ルートの +Z に顔を向けて横になる）から始め、
    // 距離と向きは Group Framing と Rotation Composer が決める。
    // ルートは回さない。回すと、AvatarLookAt の Final IK の LookAtController（maxRootAngle の既定値 45 度）が、見る人との角度が
    // 45 度に収まるまでルートを戻した（Item 69 のログ）。
    public sealed class AvatarSleep : MonoBehaviour
    {
        public const string SleepMode = "sleep";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] ModelController modelController;
        // IMERIS.json の sleepMixes があるとき SceneBuilder が true にする。無ければ何もしない。
        [SerializeField] bool hasSleep;
        // アバターのルートの座標での、寝るクリップの 1 周の Head の骨の位置の中ほど。SceneBuilder がビルドのときに数える。
        [SerializeField] Vector3 sleepHead;
        // Head の骨から頭の上端までの距離（アバターの大きさ）。SceneBuilder がビルドのときに、立っている待機の姿勢で数える。
        [SerializeField] float sleepHeadRadius;
        [SerializeField] CameraFraming framing;
        [SerializeField] CinemachineBrain brain;
        [SerializeField] CinemachineCamera sleepCamera;
        [SerializeField] CinemachineTargetGroup targetGroup;
        [SerializeField] SrdViewSpaceFit fit;

        Transform avatarRoot;
        bool ready;
        bool sleeping;
        bool connected;
        bool onScreen;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            if (!hasSleep) return;
            avatarRoot = avatar.transform;
            var animator = avatar.GetComponent<Animator>();
            // 頭は、髪の先まで収めるよう、Head の骨から頭の上端までの距離を Radius にする（座る身振りの AvatarSeat と同じ）。
            // Radius を 0 にすると、髪が画面の端で切れた。CinemachineTargetGroup.Target の既定値 0.5 にすると、端末の画面の
            // 縦長の画角では 6.9 m まで離れ、アバターが小さく映った。
            targetGroup.AddMember(animator.GetBoneTransform(HumanBodyBones.Head), 1f, sleepHeadRadius);
            targetGroup.AddMember(animator.GetBoneTransform(HumanBodyBones.Hips), 1f, 0f);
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
                fit.SetSleeping(sleeping);
            }
            var wantOnScreen = sleeping && !connected;
            if (wantOnScreen && !onScreen)
            {
                // 立っている構図のカメラとアバターの水平の距離を保ち、寝ている頭の高さで、顔の正面に置く。
                var head = avatarRoot.TransformPoint(sleepHead);
                var toCamera = brain.transform.position - head;
                var distance = Vector3.ProjectOnPlane(toCamera, Vector3.up).magnitude;
                var start = head + avatarRoot.forward * distance;
                sleepCamera.transform.SetPositionAndRotation(start, Quaternion.LookRotation(head - start));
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
