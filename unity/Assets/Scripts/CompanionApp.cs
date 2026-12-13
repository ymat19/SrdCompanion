// アプリの骨格: アバターを ELF-MN1 の表示空間（無ければ端末の画面）に置く。
// 会話・表情・口パク・体の動きは ChatdollKit（CompanionConversation が組み立てる）、画面の表示は CompanionHud（Scripts/UI）が受け持つ。
// アバターはビルド時に VRM から取り込んだもの（BuildIOS.EnsureAvatar）を起動時に置く。
using System;
using System.Linq;
using SRD.Core;
using SrdCompanion.Chatdoll;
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

        [Tooltip("会話（ChatdollKit の部品。CI がシーンに作る）")]
        public CompanionConversation conversation;

        /// <summary>今のアバター（読み込み前は null）</summary>
        public Vrm10Instance Avatar => _avatar;
        /// <summary>アバターを読み込んだ・差し替えた（身振りや視線はここで付ける）</summary>
        public event Action<Vrm10Instance> AvatarLoaded;

        Vrm10Instance _avatar;
        RoomLayout _room;
        string _status = "";

        /// <summary>診断用の状態（アプリの問題があればそれ、無ければ直近の会話の失敗）。画面の設定シートに出す</summary>
        public string StatusText => string.IsNullOrEmpty(_status) ? conversation?.LastError : _status;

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
            if (conversation == null) conversation = FindFirstObjectByType<CompanionConversation>();
        }

        // 診断: 配置した後に表示空間の原点（SRD マネージャーの Transform）が変わるか。Sony のプラグインが後から動かすかを確かめる
        (Vector3 position, Quaternion rotation, Vector3 scale)? _placedOrigin;
        int _originChanges;
        const int MaxOriginLogs = 10;

        Camera _viewer;
        Transform _gaze, _gazeHead;
        float _nextViewerLookup;

        /// <summary>ELF-MN1 では Sony プラグインの WatcherCamera（利用者の顔の位置）、画面表示では一番手前のカメラ</summary>
        static Camera FindViewerCamera()
        {
            Camera best = null;
            foreach (var c in Camera.allCameras)
            {
                if (c.name == "WatcherCamera") return c;
                if (best == null || c.depth > best.depth) best = c;
            }
            return best;
        }

        void LateUpdate()
        {
            if (_avatar != null && (Time.time >= _nextViewerLookup || _viewer == null || !_viewer.isActiveAndEnabled))
            {
                _nextViewerLookup = Time.time + 1f;
                _viewer = FindViewerCamera();
            }
            // 視線の目標（アバターの子の GazeTarget。頭と体は Final IK、目は VRM の LookAt がこれを見る）を見る人の位置へ。
            // 見る人がいなければ正面
            if (_gaze != null)
                _gaze.position = _viewer != null ? _viewer.transform.position : _gazeHead.position + _avatar.transform.forward * _avatar.transform.lossyScale.y;
            if (_placedOrigin == null || srdManager == null || _originChanges >= MaxOriginLogs) return;
            var o = srdManager.transform;
            var now = (o.position, o.rotation, o.lossyScale);
            var was = _placedOrigin.Value;
            if (now.position == was.position && now.rotation == was.rotation && now.lossyScale == was.scale) return;
            _originChanges++;
            Debug.Log("SRD origin " + $"changed after placing ({_originChanges}/{MaxOriginLogs}) at {Time.time:F2}s: position {was.position:F4} -> {now.position:F4}, " +
                      $"rotation {was.rotation.eulerAngles:F1} -> {now.rotation.eulerAngles:F1}, scale {was.scale:F3} -> {now.lossyScale:F3}");
            _placedOrigin = now;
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
            // 見る人（ELF-MN1 では顔の位置の WatcherCamera、画面表示ではカメラ）を見る。視線の部品はビルド時に BuildIOS.AddGaze が付ける
            var gaze = _avatar.GetComponentInChildren<GazeTarget>(true);
            var animator = _avatar.GetComponent<Animator>();
            if (gaze != null && animator != null && animator.GetBoneTransform(HumanBodyBones.Head) != null)
            {
                _gaze = gaze.transform;
                _gazeHead = animator.GetBoneTransform(HumanBodyBones.Head);
            }
            else
            {
                _status = "アバターに視線の目標（GazeTarget）か頭のボーンが無い"; // BuildIOS.AddGaze が付ける。画面の接続の表示にも出す
                Debug.LogError(_status);
            }
            var outfit = _avatar.GetComponent<AvatarOutfit>();
            if (conversation != null)
            {
                conversation.Attach(_avatar, outfit != null ? outfit.Descriptions() : null);
                if (outfit != null) conversation.OutfitRequested += id => outfit.Apply(id);
            }
            else
            {
                _status = "会話の部品がシーンに無い";
                Debug.LogError(_status);
            }
            AvatarLoaded?.Invoke(_avatar);
        }

        // ELF-MN1 のパネル（Sony プラグインの Portrait 仕様と同じ値）: 幅 6.804 cm、高さ 13.608 cm、25 度傾き
        const float PanelHeight = 0.13608f;
        const float PanelTiltDeg = 25f;

        const float PanelWidth = 0.06804f;

        // 前後の余白（表示空間の奥行きに対する割合）。Sony プラグインの空間クリッピングは表示空間の前の面で切るので、その少し奥までに収める
        const float DepthInset = 0.02f;

        // ビルド時に測った前へ届く距離に足す余裕（m）
        const float SampledReachMargin = 0.02f;
        // 立っているとき、アイドルで腰がルート（床に固定）より前へ揺れる分の余裕（m）
        const float HipsSwayMargin = 0.05f;

        /// <summary>
        /// アバターを表示空間の底に立たせ、全身が収まるよう表示空間の倍率を合わせる。
        /// 前後は、腕を前にいっぱいに伸ばしても手が表示空間の前の面（Sony の空間クリッピングの面）を越えず、背中と髪が奥の面を越えない位置に置く。
        /// 奥行きが足りなければ表示空間を拡大する（アバターが少し小さく映る）。
        /// 部屋があれば表示空間に合わせて置く。アバターと椅子（奥の壁に付ける）を横に並べ、その組を幅の中央に置く。入らなければ椅子は中央で、アバターはその前に立つ。
        /// 座りのクリップが無いので座らない。入れたら椅子を中央に戻して座らせる（移行前の構図）
        /// </summary>
        void PlaceAvatar(GameObject avatar)
        {
            if (srdManager == null) return;
            // 取り込んだ直後の T ポーズで、モデルの正面（+Z）を向いたまま測る
            var root = avatar.transform.position;
            var bounds = new Bounds(root, Vector3.zero);
            foreach (var r in avatar.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            float height = Mathf.Max(0.01f, bounds.size.y);
            // 前へ届く距離: ボーンの長さから出す最大値（腕を前にいっぱいに伸ばしたとき）に余裕を足す
            float reach = ForwardReach(avatar, root.z) + SampledReachMargin;
            float idleReach = reach;
            float back = Mathf.Max(0f, root.z - bounds.min.z);
            var animator = avatar.GetComponent<Animator>();
            var hips = animator != null && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
            var thigh = hips != null ? animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg) : null;
            var knee = hips != null ? animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg) : null;

            float boxHeight = PanelHeight * Mathf.Cos(PanelTiltDeg * Mathf.Deg2Rad);
            float boxDepth = PanelHeight * Mathf.Sin(PanelTiltDeg * Mathf.Deg2Rad);
            float usableDepth = boxDepth * (1 - 2 * DepthInset);
            // 座ると腰は椅子の奥行きの中央か、髪や尻尾が奥の壁を越えない所まで前（どちらか前の方）に来る。そこから腕を伸ばしても前の面を越えないこと
            float hipsBack = hips != null ? Mathf.Max(0f, hips.position.z - bounds.min.z) : back;
            float seatBack = roomPrefab != null && roomPrefab.chair != null ? Mathf.Max(roomPrefab.ChairDepthMeters / 2, hipsBack) : 0f;
            // 等身大のアバターがそのまま収まる倍率。前後に収まらなければ、収まるまで拡大する
            float scale = Mathf.Max(height / (boxHeight * fillRatio), (reach + back) / usableDepth, (reach + seatBack) / usableDepth);
            srdManager.SRDViewSpaceScale = scale;
            var origin = srdManager.transform;
            origin.localScale = Vector3.one * scale;
            _placedOrigin = (origin.position, origin.rotation, origin.lossyScale);
            avatar.transform.rotation = origin.rotation * Quaternion.Euler(0, 180, 0); // 利用者の方を向く

            if (roomPrefab != null)
            {
                if (_room == null) _room = Instantiate(roomPrefab);
                _room.Fit(origin, PanelWidth, boxHeight, boxDepth);
            }
            if (_room != null && _room.chair != null && hips != null && thigh != null && knee != null)
            {
                float thighLength = Vector3.Distance(thigh.position, knee.position);
                float hipsHeight = hips.position.y - root.y;
                // 座る: 脚の付け根（太ももの骨の根元）を座面から太ももの厚みの半分（太ももの長さの 0.2 とみなす）上に、
                // 腰（Hips）はそこから T ポーズのときと同じ高さだけ上。前後は座面の中央、髪や尻尾が奥の壁を越えるならその分前
                var seatHips = _room.SeatCenter;
                seatHips.y += (thighLength * 0.2f + (hips.position.y - thigh.position.y)) / scale;
                seatHips.z = Mathf.Min(seatHips.z, _room.BackWallZ - hipsBack / scale);

                // 立つ: アバターと椅子（奥の壁に付けたまま）を横に並べ、その組を幅の中央に置く（体の幅は両上腕の間の 1.6 倍、間は 2 cm）。
                // 組が横の壁の内側に入らなければ、椅子は中央のままでアバターがその前に立つ
                bool beside = RoomLayout.SideBySide(BodyHalfWidth(animator, height) / scale, _room.ChairWidthMeters / 2 / scale,
                    PanelWidth * (0.5f - RoomLayout.Inset), 0.02f / scale, out float avatarX, out float chairX);
                Vector3 standHips;
                if (beside)
                {
                    _room.Fit(origin, PanelWidth, boxHeight, boxDepth, chairX);
                    standHips = new Vector3(avatarX, hipsHeight / scale, seatHips.z);
                }
                else
                {
                    // 椅子の前（体の厚みの半分、太ももの長さの 0.3 とみなす、だけ手前）。アイドルの動きが前の面に収まらなければ表示空間を拡大する
                    float needed = idleReach + HipsSwayMargin + _room.ChairDepthMeters + thighLength * 0.3f;  // 椅子は奥の壁に付いている
                    float standScale = needed / (boxDepth * (1 - RoomLayout.Inset - DepthInset));
                    if (standScale > scale)
                    {
                        // 倍率を変えたので、部屋と座る位置を合わせ直す
                        scale = standScale;
                        srdManager.SRDViewSpaceScale = scale;
                        origin.localScale = Vector3.one * scale;
                        _placedOrigin = (origin.position, origin.rotation, origin.lossyScale);
                        _room.Fit(origin, PanelWidth, boxHeight, boxDepth);
                        seatHips = _room.SeatCenter;
                        seatHips.y += (thighLength * 0.2f + (hips.position.y - thigh.position.y)) / scale;
                        seatHips.z = Mathf.Min(seatHips.z, _room.BackWallZ - hipsBack / scale);
                    }
                    standHips = new Vector3(0, hipsHeight / scale, _room.ChairFrontZ - thighLength * 0.3f / scale);
                }
                var standRoot = new Vector3(standHips.x, 0f, standHips.z - (hips.position.z - root.z) / scale); // 床の上。T ポーズで腰の真下
                avatar.transform.position = origin.TransformPoint(standRoot);
                Debug.Log($"placement: height={height:F2} m, reach={reach:F2} m, back={hipsBack:F2} m, scale={scale:F2}, " +
                          $"standing {(beside ? "beside" : "in front of")} the chair, chair x={_room.SeatCenter.x * scale:F2} m, hips=({standHips.x * scale:F2}, {standHips.z * scale:F2}) m");
                return;
            }

            // 部屋が無い: 前の面から腕の届く距離だけ下げ、残りの余裕は前後に半分ずつ
            float slack = usableDepth - (reach + back) / scale;
            float z = boxDepth * DepthInset + reach / scale + slack / 2;
            avatar.transform.position = origin.TransformPoint(new Vector3(0, 0, z));
            Debug.Log($"placement: height={height:F2} m, reach={reach:F2} m, back={back:F2} m, scale={scale:F2}, z={z / boxDepth:F2} of depth");
        }

        /// <summary>腕を下ろして立ったときの体の幅の半分（m）。両上腕の付け根の間に、腕の太さと袖・髪のふくらみを足して 1.6 倍</summary>
        static float BodyHalfWidth(Animator animator, float height)
        {
            var left = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
            var right = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
            return left != null && right != null ? Vector3.Distance(left.position, right.position) * 0.8f : height * 0.15f;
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
    }
}
