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

        // 前後の余白（表示空間の奥行きに対する割合）。Sony プラグインの空間クリッピングは表示空間の前の面で切るので、その少し奥までに収める
        const float DepthInset = 0.02f;

        /// <summary>
        /// アバターを表示空間の底に立たせ、全身が収まるよう表示空間の倍率を合わせる。
        /// 前後は、腕を前にいっぱいに伸ばしても手が表示空間の前の面（Sony の空間クリッピングの面）を越えず、背中と髪が奥の面を越えない位置に置く。
        /// 奥行きが足りなければ表示空間を拡大する（アバターが少し小さく映る）。部屋があれば表示空間に合わせて置き、椅子と並べる
        /// </summary>
        void PlaceAvatar(GameObject avatar)
        {
            if (srdManager == null) return;
            // 取り込んだ直後の T ポーズで、モデルの正面（+Z）を向いたまま測る
            var root = avatar.transform.position;
            var bounds = new Bounds(root, Vector3.zero);
            foreach (var r in avatar.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            float height = Mathf.Max(0.01f, bounds.size.y);
            float reach = ForwardReach(avatar, root.z);
            float back = Mathf.Max(0f, root.z - bounds.min.z);

            float boxHeight = PanelHeight * Mathf.Cos(PanelTiltDeg * Mathf.Deg2Rad);
            float boxDepth = PanelHeight * Mathf.Sin(PanelTiltDeg * Mathf.Deg2Rad);
            float usableDepth = boxDepth * (1 - 2 * DepthInset);
            // 等身大のアバターがそのまま収まる倍率。前後に収まらなければ、収まるまで拡大する
            float scale = Mathf.Max(height / (boxHeight * fillRatio), (reach + back) / usableDepth);
            srdManager.SRDViewSpaceScale = scale;
            var origin = srdManager.transform;
            origin.localScale = Vector3.one * scale;
            // 前の面から腕の届く距離だけ下げ、残りの余裕は前後に半分ずつ
            float slack = usableDepth - (reach + back) / scale;
            float z = boxDepth * DepthInset + reach / scale + slack / 2;
            avatar.transform.position = origin.TransformPoint(new Vector3(0, 0, z));
            avatar.transform.rotation = origin.rotation * Quaternion.Euler(0, 180, 0); // 利用者の方を向く
            Debug.Log($"[place] height={height:F2} m, reach={reach:F2} m, back={back:F2} m, scale={scale:F2}, z={z / boxDepth:F2} of depth");
            if (roomPrefab != null)
            {
                if (_room == null) _room = Instantiate(roomPrefab);
                _room.Fit(origin, PanelWidth, boxHeight, boxDepth, avatar.transform, z, BodyWidth(avatar, height));
            }
            // 動きの中で頭や手が前の面を越えたら、その分だけ奥へ押し戻す（背中が奥の面に当たるまで）
            var guard = avatar.GetComponent<FrontPlaneGuard>();
            if (guard == null) guard = avatar.AddComponent<FrontPlaneGuard>();
            guard.Init(origin, boxDepth * DepthInset, boxDepth * (1 - DepthInset) - z - back / scale, boxDepth);
        }

        /// <summary>
        /// 体の中心から、腕を前に伸ばしたときの指先までの距離（m）。Humanoid のボーンの長さから出す:
        /// 肩（上腕の付け根）の前後位置 + 上腕 + 前腕 + 手（手首から中指の先。指のボーンが無ければ前腕の半分）。
        /// 視線の IK は首と背骨を回すだけで体を前に出さないので、届く範囲はこれで決まる
        /// </summary>
        static float ForwardReach(GameObject avatar, float rootZ)
        {
            var animator = avatar.GetComponent<Animator>();
            if (animator == null || !animator.isHuman) return 0f;
            float reach = 0f;
            foreach (var (upper, lower, hand, finger, tip) in new[]
            {
                (HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand, HumanBodyBones.LeftMiddleProximal, HumanBodyBones.LeftMiddleDistal),
                (HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand, HumanBodyBones.RightMiddleProximal, HumanBodyBones.RightMiddleDistal),
            })
            {
                var u = animator.GetBoneTransform(upper);
                var l = animator.GetBoneTransform(lower);
                var h = animator.GetBoneTransform(hand);
                if (u == null || l == null || h == null) continue;
                float forearm = Vector3.Distance(l.position, h.position);
                var f = animator.GetBoneTransform(finger);
                var t = animator.GetBoneTransform(tip);
                // 中指の先は末節の付け根から、その手前の節と同じ長さだけ先にあるとみなす
                float handLength = f != null && t != null
                    ? Vector3.Distance(h.position, t.position) + Vector3.Distance(f.position, t.position) / 2
                    : forearm / 2;
                float arm = Vector3.Distance(u.position, l.position) + forearm + handLength;
                reach = Mathf.Max(reach, (u.position.z - rootZ) + arm);
            }
            return reach;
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
