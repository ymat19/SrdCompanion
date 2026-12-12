// アプリの骨格: アバターを ELF-MN1 の表示空間（無ければ端末の画面）に置く。
// 接続と音声は VoiceSession（Assets/Voice）、表情と口パクは AvatarRig（Scripts/Avatar）、画面の表示は CompanionHud（Scripts/UI）が受け持つ。
// アバターはビルド時に VRM から取り込んだもの（BuildIOS.EnsureAvatar）を起動時に置く。
using System;
using SRD.Core;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion
{
    public class CompanionApp : MonoBehaviour
    {
        [Tooltip("シーンの PortraitSRDisplayManager")]
        public PortraitSRDManager srdManager;

        [Tooltip("ELF-MN1 と端末の画面の切り替え（無ければ付ける）")]
        public DisplayModeController displayMode;

        [Tooltip("アバター（ビルド時に VRM から取り込んだもの。CI がシーンに設定する）")]
        public GameObject avatarPrefab;

        [Tooltip("背景の部屋（ビルド時に作ったもの。CI がシーンに設定する。無ければ部屋なし）")]
        public RoomLayout roomPrefab;

        [Tooltip("アバターの身長をこの割合で表示空間の高さに収める")]
        [Range(0.3f, 1f)] public float fillRatio = 0.9f;

        [Tooltip("接続と音声（無ければ付ける）")]
        public VoiceSession voice;

        [Tooltip("表情と口パク（無ければ付ける）")]
        public AvatarRig rig;

        public CompanionState State => voice != null ? voice.State : CompanionState.Idle;

        /// <summary>今のアバター（読み込み前は null）</summary>
        public Vrm10Instance Avatar => _avatar;
        /// <summary>アバターを読み込んだ・差し替えた（身振りや視線はここで付ける）</summary>
        public event Action<Vrm10Instance> AvatarLoaded;

        Vrm10Instance _avatar;
        RoomLayout _room;
        string _status = "";

        /// <summary>診断用の状態（アプリの問題があればそれ、無ければ接続と音声の状態）。画面には出さない</summary>
        public string StatusText => string.IsNullOrEmpty(_status) ? voice?.Status : _status;

        void Awake()
        {
            Application.targetFrameRate = 60;
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
            if (srdManager == null) srdManager = FindFirstObjectByType<PortraitSRDManager>();
            if (displayMode == null) displayMode = FindFirstObjectByType<DisplayModeController>();
            if (displayMode == null)
            {
                displayMode = gameObject.AddComponent<DisplayModeController>();
                displayMode.srdManager = srdManager;
            }
            if (voice == null) voice = GetComponent<VoiceSession>();
            if (voice == null) voice = gameObject.AddComponent<VoiceSession>();
            ErrorReporter.Attach(voice);
            if (rig == null) rig = GetComponent<AvatarRig>();
            if (rig == null)
            {
                rig = gameObject.AddComponent<AvatarRig>();
                rig.voice = voice;
            }
#if SRDC_E2E
            gameObject.AddComponent<E2eProbe>();
#endif
        }

        void Start()
        {
            if (avatarPrefab == null)
            {
                _status = "アバターがビルドに入っていない";
                Debug.LogError(_status);
                return;
            }
            var avatar = Instantiate(avatarPrefab).GetComponent<Vrm10Instance>();
            if (avatar == null)
            {
                _status = "アバターが VRM ではない";
                Debug.LogError(_status);
                return;
            }
            _avatar = avatar;
            PlaceAvatar(_avatar.gameObject);
            displayMode.SetTarget(_avatar.transform);
            rig.Attach(_avatar);
            AvatarLoaded?.Invoke(_avatar);
        }

        // ELF-MN1 のパネル（Sony プラグインの Portrait 仕様と同じ値）: 幅 6.804 cm、高さ 13.608 cm、25 度傾き
        const float PanelHeight = 0.13608f;
        const float PanelTiltDeg = 25f;

        const float PanelWidth = 0.06804f;

        /// <summary>アバターを表示空間の底に立たせ、全身が収まるよう表示空間の倍率を合わせる。部屋があれば表示空間に合わせて置き、椅子と並べる</summary>
        void PlaceAvatar(GameObject avatar)
        {
            if (srdManager == null) return;
            var bounds = new Bounds(avatar.transform.position, Vector3.zero);
            foreach (var r in avatar.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            float boxHeight = PanelHeight * Mathf.Cos(PanelTiltDeg * Mathf.Deg2Rad);
            float boxDepth = PanelHeight * Mathf.Sin(PanelTiltDeg * Mathf.Deg2Rad);
            float height = Mathf.Max(0.01f, bounds.size.y);
            // 表示空間を拡大して、等身大のアバターがそのまま収まるようにする
            srdManager.SRDViewSpaceScale = height / (boxHeight * fillRatio);
            var origin = srdManager.transform;
            origin.localScale = Vector3.one * srdManager.SRDViewSpaceScale;
            avatar.transform.position = origin.TransformPoint(new Vector3(0, 0, boxDepth / 2));
            avatar.transform.rotation = origin.rotation * Quaternion.Euler(0, 180, 0); // 利用者の方を向く
            if (roomPrefab == null) return;
            if (_room == null) _room = Instantiate(roomPrefab);
            _room.Fit(origin, PanelWidth, boxHeight, boxDepth, avatar.transform, BodyWidth(avatar, height));
        }

        /// <summary>
        /// 腕を下ろして立ったときの体の幅（m）。取り込んだ直後は T ポーズで Renderer の範囲は腕の長さになるので、Humanoid の両上腕の間から出す
        /// </summary>
        static float BodyWidth(GameObject avatar, float height)
        {
            var animator = avatar.GetComponent<Animator>();
            if (animator != null && animator.isHuman)
            {
                var left = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                var right = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
                // 上腕の付け根の間に、両腕の太さと袖・髪のふくらみを足す
                if (left != null && right != null) return Vector3.Distance(left.position, right.position) * 1.6f;
            }
            return height * 0.3f;
        }
    }
}
