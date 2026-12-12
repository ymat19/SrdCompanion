// アバターの体の動き（アイドル、身振り、視線）をまとめる。表情と口は扱わない。
// 使い方: Attach(vrm) → SetState / PlayGesture / SetTone / SetMood（身振りの .vrma は MotionLibrary から）
// 毎フレームの順序: Animator（アイドル）→ このコンポーネントの LateUpdate（身振りの重ね、procedural、視線 IK）
//                  → Vrm10Instance.LateUpdate（実行順 11000: 目の LookAt、表情、揺れもの）
// 体は Unity の Humanoid（VRM 取り込み時に作られる Animator と Avatar）で動かし、実ボーンに直接書く。
using System;
using System.Collections.Generic;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Motion
{
    [DefaultExecutionOrder(10000)]
    public class MotionDirector : MonoBehaviour
    {
        [Tooltip("アイドルを切り替える間隔（秒）")]
        public Vector2 idleSwapSeconds = new(18f, 32f);
        [Tooltip("アイドル同士のクロスフェード（秒）")]
        public float crossFadeSeconds = 0.6f;

        /// <summary>見る相手の位置。null を返すと視線 IK を止める。未設定なら表示中のカメラ</summary>
        public Func<Vector3?> ViewerPosition;

        public MotionState State { get; private set; } = MotionState.Idle;
        public Vrm10Instance Avatar { get; private set; }
        public bool HasIdleLibrary => _library != null && _library.entries.Length > 0;
        public bool UsesFinalIK => _solver != null && _solver.GetType().Name.Contains("FinalIK");

        // アイドル（Anime Girl Idle Animations の FBX 名の一部）
        static readonly string[] CalmIdles = { "Idle_generic_01", "Idle_calm_02_hands_on_front", "Idle_cute_01_hands_on_front" };
        const string ThinkingIdle = "Idle_think_01";
        static readonly Dictionary<string, string> TonePoses = new(StringComparer.OrdinalIgnoreCase)
        {
            ["lean_forward"] = "Idle_cute_03_leaning_forward",
            ["chest_out"] = "Idle_brave_01_hand_on_chest",
        };
        static readonly Dictionary<string, string> MoodPoses = new(StringComparer.OrdinalIgnoreCase)
        {
            ["happy"] = "Idle_cute_02_hands_stick_out",
            ["sad"] = "Idle_fedup_01_slouching",
            ["angry"] = "Idle_angry_01_hands_on_waist",
            ["surprised"] = "Idle_surprise_01_hands_open_front",
            ["afraid"] = "Idle_surprise_01_hands_open_front",
            ["embarrassed"] = "Idle_pitiable_01_right_hand_on_back_head",
            ["disgusted"] = "Idle_deny_01",
        };
        // クリップの無い身振り（vocabulary.yaml の clip: null）に使う頭だけのクリップ
        static readonly Dictionary<string, string> HeadGestures = new(StringComparer.OrdinalIgnoreCase)
        {
            ["nod"] = "Layer_nod_once_01",
            ["ask"] = "Layer_tilt_neck_01",
            ["laugh"] = "Layer_laugh_down_01",
            ["shake"] = "Layer_shake_head_01",
            ["surprise"] = "Layer_surprise_01",
        };
        // .vrma が無いときに全身で代わりに使うクリップ
        static readonly Dictionary<string, string> BodyGestureFallbacks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["hello"] = "Other_wave_hand_01",
            ["bye"] = "Other_wave_hand_01",
            ["cheer"] = "Idle_energetic_01_right_fist_up",
        };

        MotionLibrary _library;
        BodyAnimator _body;
        VrmaGestures _vrma;
        GazeTargeting _gazeTargeting;
        IGazeSolver _solver;
        Transform _gazePoint;
        Animator _animator;
        HumanPoseHandler _pose;
        HumanPose _humanPose;
        readonly List<Transform> _spine = new();
        Transform _head;

        // 座る・立つ（脚の層の重み）。SitSeconds かけて 0↔1
        const float SitSeconds = 1.2f;
        float _sit, _sitTarget;

        /// <summary>座れる（脚のクリップとアイドルの Animator がある）</summary>
        public bool CanSit => _body != null && _library != null && _library.sit != null;
        /// <summary>今どれだけ座っているか（0: 立つ、1: 座る。なめらかに変わる）</summary>
        public float SitAmount => Mathf.SmoothStep(0f, 1f, _sit);
        /// <summary>座る・立つ</summary>
        public void SetSeated(bool seated, bool immediate = false)
        {
            _sitTarget = seated && CanSit ? 1f : 0f;
            if (immediate) _sit = _sitTarget;
        }
        /// <summary>身振りを止めておく（座る・立つ途中。腕や体を前に出すと手が表示空間の前の面を越える）</summary>
        public bool HoldGestures
        {
            get => _holdGestures;
            set { _holdGestures = value; if (value) StopGestures(); }
        }
        bool _holdGestures;

        /// <summary>
        /// 身振りで指先や顔が腰から前へ出てよい距離（m）。これより前へ出る身振り（ビルド時に測った値）は再生しない。
        /// 立っていて表示空間の前の面が近いときに Seating が決める
        /// </summary>
        public float GestureReachLimit { get; set; } = float.PositiveInfinity;
        bool Fits(float reach) => reach <= GestureReachLimit;

        float _nextIdleSwap;
        string _overridePose;   // tone / mood で一時的に使うアイドル
        float _overrideUntil;
        Procedural _procedural;
        Camera _viewerCamera;
        float _nextCameraLookup;

        void Awake()
        {
            _vrma = new VrmaGestures(transform);
            _gazeTargeting = new GazeTargeting();
            _library = MotionLibrary.Load();
            if (_library != null)
                foreach (var g in _library.gestures) _vrma.Add(g.name, g.vrma);
        }

        /// <summary>VRM に体の動きをつける。Humanoid の Animator（VRM の取り込みで付く）が要る</summary>
        public void Attach(Vrm10Instance vrm)
        {
            Detach();
            if (vrm == null) return;
            var animator = vrm.GetComponent<Animator>();
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
            {
                Debug.LogWarning("MotionDirector: Humanoid の Animator が無い VRM には体の動きをつけない");
                return;
            }
            Avatar = vrm;
            _animator = animator;
            _pose = new HumanPoseHandler(animator.avatar, vrm.transform);
            if (vrm.Runtime.VrmAnimation != null) vrm.Runtime.VrmAnimation = null; // ここで体を持つ

            _spine.Clear();
            foreach (var b in new[] { HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck })
            {
                var t = animator.GetBoneTransform(b);
                if (t != null) _spine.Add(t);
            }
            _head = animator.GetBoneTransform(HumanBodyBones.Head);

            // 視線 IK は T ポーズのうちに初期化する
            try
            {
                _solver = GazeSolvers.Factory();
                _solver.Initiate(vrm.transform, _spine.ToArray(), _head);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"MotionDirector: 視線 IK を初期化できない、簡易版に切り替える: {e.Message}");
                _solver = new SimpleGazeSolver();
                _solver.Initiate(vrm.transform, _spine.ToArray(), _head);
            }

            // 目は VRM の LookAt に任せ、見る点を渡す
            if (_gazePoint == null) _gazePoint = new GameObject("GazePoint").transform;
            vrm.LookAtTargetType = VRM10ObjectLookAt.LookAtTargetTypes.SpecifiedTransform;
            vrm.LookAtTarget = _gazePoint;

            if (HasIdleLibrary)
            {
                _body = new BodyAnimator(animator);
                _body.CrossFade(PickIdle(), 0f);
                if (_library.sit != null) _body.SetLegs(_library.sit);
                ScheduleIdleSwap();
            }
            _procedural = new Procedural();
            Debug.Log($"MotionDirector: attached (idle={(_body != null)}, gaze={_solver.GetType().Name}, vrma={string.Join(",", _vrma.Names)})");
        }

        public void Detach()
        {
            _body?.Dispose();
            _body = null;
            _pose?.Dispose();
            _pose = null;
            _animator = null;
            _solver = null;
            Avatar = null;
        }

        void OnDestroy()
        {
            Detach();
            _vrma?.Dispose();
            if (_gazePoint != null) Destroy(_gazePoint.gameObject);
        }

        public bool HasGestureClip(string clipName) => _vrma.Has(clipName);

        /// <summary>再生中の身振りをフェードアウトさせる（利用者が話し始めたとき）</summary>
        public void StopGestures() => _vrma.StopAll();

        /// <summary>
        /// 身振りを始める。clip（.vrma 名）があればそれを全身で、無ければ name で頭だけのクリップ、
        /// それも無ければ簡単な手続き的な動きで表す。表せたら true。
        /// </summary>
        public bool PlayGesture(string name, string clip = null, float intensity = 1f)
        {
            if (Avatar == null || _holdGestures) return false;
            if (!string.IsNullOrEmpty(clip) && Fits(_library != null ? _library.GestureReach(clip) : 0f) && _vrma.Play(clip, intensity)) return true;
            if (_body != null && !string.IsNullOrEmpty(name))
            {
                if (HeadGestures.TryGetValue(name, out var head) && _library.Find(head) is { } headClip && Fits(_library.ClipReach(headClip)))
                {
                    _body.PlayHead(headClip);
                    return true;
                }
                if (BodyGestureFallbacks.TryGetValue(name, out var body) && _library.Find(body) is { } bodyClip && Fits(_library.ClipReach(bodyClip)))
                {
                    _body.PlayOnce(bodyClip, 0.35f);
                    return true;
                }
            }
            return _procedural.Play(name, intensity);
        }

        /// <summary>話し方の姿勢（vocabulary.yaml の tone.*.pose）を durationMs のあいだ</summary>
        public void SetTone(string pose, float durationMs)
        {
            if (pose != null && TonePoses.TryGetValue(pose, out var key)) Override(key, durationMs);
        }

        /// <summary>感情に合う立ち姿を durationMs のあいだ（顔の表情は別の担当）</summary>
        public void SetMood(string emotion, float durationMs)
        {
            if (emotion != null && MoodPoses.TryGetValue(emotion, out var key)) Override(key, durationMs);
        }

        public void SetState(MotionState state)
        {
            if (State == state) return;
            State = state;
            if (_body == null) return;
            if (Time.time < _overrideUntil) return;
            _body.CrossFade(PickIdle(), crossFadeSeconds);
            ScheduleIdleSwap();
        }

        void Override(string key, float durationMs)
        {
            if (_body == null || _library.Find(key) is not { } clip) return;
            _overridePose = key;
            _overrideUntil = Time.time + Mathf.Max(1.5f, durationMs / 1000f);
            _body.CrossFade(clip, crossFadeSeconds);
        }

        AnimationClip PickIdle()
        {
            if (_library == null) return null;
            if (State == MotionState.Thinking && _library.Find(ThinkingIdle) is { } think) return think;
            var current = _body?.CurrentLoop;
            for (int i = 0; i < 4; i++)
            {
                var c = _library.Find(CalmIdles[UnityEngine.Random.Range(0, CalmIdles.Length)]);
                if (c != null && c != current) return c;
            }
            return _library.Find(CalmIdles[0]) ?? current;
        }

        void ScheduleIdleSwap() => _nextIdleSwap = Time.time + UnityEngine.Random.Range(idleSwapSeconds.x, idleSwapSeconds.y);

        void LateUpdate()
        {
            if (Avatar == null || _pose == null) return;
            float dt = Time.deltaTime;

            // 1. アイドル（Animator は既にこのフレームのポーズを書いている）
            if (_body != null)
            {
                if (_overridePose != null && Time.time >= _overrideUntil)
                {
                    _overridePose = null;
                    _body.CrossFade(PickIdle(), crossFadeSeconds);
                    ScheduleIdleSwap();
                }
                else if (_overridePose == null && Time.time >= _nextIdleSwap && State != MotionState.Thinking)
                {
                    _body.CrossFade(PickIdle(), crossFadeSeconds * 1.5f);
                    ScheduleIdleSwap();
                }
                _sit = Mathf.MoveTowards(_sit, _sitTarget, dt / SitSeconds);
                _body.SetLegsWeight(SitAmount);
                _body.Tick(dt);
            }
            else
            {
                RestPose();
            }

            // 2. .vrma の身振りを重ねる
            _vrma.Seated = SitAmount;
            _vrma.Apply(_pose);

            // 3. 頭の手続き的な動き（クリップの無い身振り）
            _procedural.Apply(_head, Avatar.transform, dt);

            // 4. 視線
            var viewer = ViewerPosition != null ? ViewerPosition() : DefaultViewer();
            if (viewer.HasValue && _head != null)
            {
                _gazeTargeting.Tick(viewer.Value, _head.position, Avatar.transform, State, _vrma.Weight, dt);
                _gazePoint.position = _gazeTargeting.Point;
                _solver?.Solve(_gazeTargeting.Point, _gazeTargeting.Weight, 0.25f);
            }
        }

        /// <summary>アイドルが無いとき: T ポーズのままにせず、Humanoid の筋肉をすべて 0 にする。
        /// これは各関節の可動域の中間の姿勢で、腕を下ろした立ち姿ではない</summary>
        void RestPose()
        {
            _pose.GetHumanPose(ref _humanPose);
            Array.Clear(_humanPose.muscles, 0, _humanPose.muscles.Length);
            _pose.SetHumanPose(ref _humanPose);
        }

        Vector3? DefaultViewer()
        {
            if (Time.time >= _nextCameraLookup || _viewerCamera == null || !_viewerCamera.isActiveAndEnabled)
            {
                _nextCameraLookup = Time.time + 1f;
                _viewerCamera = FindViewerCamera();
            }
            return _viewerCamera != null ? _viewerCamera.transform.position : null;
        }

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

        /// <summary>頭だけの簡単な動き（うなずき、首かしげ、笑い）。Idle のクリップが無いときの代わり</summary>
        sealed class Procedural
        {
            string _kind;
            float _start, _length, _intensity;

            public bool Play(string name, float intensity)
            {
                float length = name switch { "nod" => 0.8f, "ask" => 1.5f, "laugh" => 1.2f, "shake" => 1.0f, _ => 0f };
                if (length <= 0f) return false;
                _kind = name;
                _start = Time.time;
                _length = length;
                _intensity = intensity > 0f ? Mathf.Clamp01(intensity) : 1f;
                return true;
            }

            public void Apply(Transform head, Transform root, float dt)
            {
                if (_kind == null || head == null) return;
                float t = (Time.time - _start) / _length;
                if (t >= 1f) { _kind = null; return; }
                float env = Mathf.Sin(Mathf.PI * t); // 0 → 1 → 0
                Vector3 euler = _kind switch
                {
                    "nod" => new Vector3(14f * Mathf.Sin(Mathf.PI * 2f * t) * env, 0, 0),
                    "ask" => new Vector3(0, 0, 13f * env),
                    "laugh" => new Vector3(6f + 4f * Mathf.Sin(Mathf.PI * 8f * t), 0, 0) * env,
                    "shake" => new Vector3(0, 15f * Mathf.Sin(Mathf.PI * 4f * t) * env, 0),
                    _ => Vector3.zero,
                };
                // モデルの向きを基準にした回転を頭に足す
                var r = root.rotation;
                head.rotation = r * Quaternion.Euler(euler * _intensity) * Quaternion.Inverse(r) * head.rotation;
            }
        }
    }
}
