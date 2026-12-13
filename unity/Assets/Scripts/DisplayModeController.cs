// 表示先の切り替え。ELF-MN1 がつながっていれば立体表示、つながっていなければ端末の画面に普通のカメラで描く。
// 接続と切断を見て自動で切り替える。接続は Sony の手動接続の手順（ConnectAsync / Disconnect、検出は SRDApplicationContext）どおり。
// 映像は USB-C の外部画面（Display 1）に出るので、ELF-MN1 の検出と外部画面の両方がそろってから接続し、失敗したら条件がそろっている間だけ試し直す。
// 立体表示が実機で実際に動いたかを端末に触らずに確かめるため、接続できたことと、接続の失敗・立体表示中の Sony のエラーを Bugsink（Sentry）のイベントにする。
// 失敗は Debug.LogError（Sentry Unity SDK が標準でイベントにする）、成功は SentrySdk.CaptureMessage の Info。Debug.Log / LogWarning はイベントにならない。
using System;
using SRD.Core;
using SRD.Utils;
using Sentry;
using UnityEngine;
// Unity では Sentry.Unity.SentrySdk を使う（Sentry.SentrySdk は SDK の内部用で見えない）
using SentrySdk = Sentry.Unity.SentrySdk;

namespace SrdCompanion
{
    public enum DisplayMode { Phone, SpatialRealityDisplay }

    // Sony の PortraitSRDManager の async Awake より先に自動接続を切る（接続はここで Sony の手動接続の手順どおりに行う）
    [DefaultExecutionOrder(-1000)]
    public class DisplayModeController : MonoBehaviour
    {
        public PortraitSRDManager srdManager;
        [Tooltip("ELF-MN1 がないときに使う普通のカメラ（無ければ作る）")]
        public Camera phoneCamera;
        [Range(15f, 60f)] public float phoneFieldOfView = 30f;

        // Sony のネイティブランタイムがこのプラットフォームにあるか。Sony の文書では、デスクトップのプラグインは
        // 「Windows Intel 64-bit architecture のみ」対応（https://xyn.sony.net/en/developer/setup/spatial-reality-display/unity/setup ）。
        // iOS はプラグイン v3.0 の iOS ガイドのとおり実機で使う。プラグインはエディタでは（ビルドのターゲットが iOS でも）デスクトップ用の
        // ランタイムを呼ぶので、Windows 以外のエディタ（Linux の CI など）にはランタイムが無く、Sony の接続監視（SRDApplicationContext に最初に触れたときに始まる）がネイティブを呼んで
        // DllNotFoundException になる（PR の unity-pr の PlayMode で観測）。ランタイムが無ければ ELF-MN1 はつながらないので、
        // SRDApplicationContext に触れず、端末の画面のままにする
#if UNITY_EDITOR
        const bool SonyRuntimeAvailable =
#if UNITY_EDITOR_WIN
            true;
#else
            false;
#endif
#else
        const bool SonyRuntimeAvailable =
#if UNITY_IOS || UNITY_STANDALONE_WIN
            true;
#else
            false;
#endif
#endif

        public DisplayMode Mode { get; private set; } = DisplayMode.Phone;
        public event Action<DisplayMode> ModeChanged;

        // 接続に失敗したときの再試行の間隔（秒）。条件（ELF-MN1 の検出・外部画面・アプリがアクティブ）が満たされている間だけ試す
        const float FirstRetryDelay = 2f;
        const float MaxRetryDelay = 10f;

        Transform _target;
        bool _connecting;
        bool _appActive = true;
        float _retryAt = -1;
        float _retryDelay = FirstRetryDelay;
        // 今の試し直しの連続で失敗した回数と、最後の Sony のエラー（報告用）
        int _failures;
        string _lastError;

        void Awake()
        {
            if (srdManager == null) srdManager = FindFirstObjectByType<PortraitSRDManager>();
            if (srdManager != null) srdManager.IsAutoConnectEnabled = false;
            if (phoneCamera == null)
            {
                var go = new GameObject("PhoneCamera");
                phoneCamera = go.AddComponent<Camera>();
                phoneCamera.clearFlags = CameraClearFlags.SolidColor;
                phoneCamera.backgroundColor = new Color(0.12f, 0.12f, 0.14f);
                phoneCamera.nearClipPlane = 0.05f;
            }
            phoneCamera.fieldOfView = phoneFieldOfView;
            phoneCamera.depth = 100; // SRD 側のカメラより上に描く
            phoneCamera.targetDisplay = 0; // 端末の画面だけ。ELF-MN1 の Display 1 には描かない
        }

        void OnEnable()
        {
            if (!SonyRuntimeAvailable) return;
            SRDApplicationContext.AddDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.AddSRDErrorOccurredEventListener(OnSrdError);
            Display.onDisplaysUpdated += OnDisplaysUpdated;
        }

        void OnDisable()
        {
            if (!SonyRuntimeAvailable) return;
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.RemoveSRDErrorOccurredEventListener(OnSrdError);
            Display.onDisplaysUpdated -= OnDisplaysUpdated;
        }

        void Start()
        {
            SetMode(DisplayMode.Phone);
            if (!SonyRuntimeAvailable) Debug.Log("[display] Sony のランタイムが無いプラットフォームなので、端末の画面だけで表示する");
            Evaluate("start");
        }

        void Update()
        {
            if (_retryAt < 0 || Time.realtimeSinceStartup < _retryAt) return;
            _retryAt = -1;
            if (CanConnect) TryConnect();
        }

        // 許可ダイアログやコントロールセンターで非アクティブな間は試さない
        void OnApplicationFocus(bool focus)
        {
            _appActive = focus;
            if (focus) Evaluate("focus");
            else _retryAt = -1;
        }

        /// <summary>端末の画面で写すアバター</summary>
        public void SetTarget(Transform avatar)
        {
            _target = avatar;
            FramePhoneCamera();
        }

        /// <summary>アバターの姿勢が変わった（立った・座った）ので、端末の画面のカメラを合わせ直す（ReframeSeconds かけてなめらかに動かす）</summary>
        public void Reframe(bool immediate = false) => FramePhoneCamera(immediate);

        // 合わせ直しでカメラが目標に寄るまでのおおよその時間（SmoothDamp の smoothTime）
        const float ReframeSeconds = 0.6f;
        Vector3 _cameraGoal, _cameraVelocity;
        Quaternion _cameraGoalRotation;
        bool _cameraMoving;

        void LateUpdate()
        {
            if (!_cameraMoving || phoneCamera == null) return;
            var t = phoneCamera.transform;
            t.position = Vector3.SmoothDamp(t.position, _cameraGoal, ref _cameraVelocity, ReframeSeconds);
            // 回転も同じ割合で寄せる（位置の残りに対する進み具合）
            t.rotation = Quaternion.Slerp(t.rotation, _cameraGoalRotation, 1f - Mathf.Exp(-Time.deltaTime * 4f / ReframeSeconds));
            if ((t.position - _cameraGoal).sqrMagnitude < 1e-6f && Quaternion.Angle(t.rotation, _cameraGoalRotation) < 0.1f)
            {
                t.SetPositionAndRotation(_cameraGoal, _cameraGoalRotation);
                _cameraMoving = false;
            }
        }

        /// <summary>ELF-MN1 の検出（アクセサリ）と、その映像出力（外部画面）がそろい、アプリが前面にある</summary>
        bool CanConnect =>
            srdManager != null && !_connecting && Mode == DisplayMode.Phone && _appActive &&
            SRDApplicationContext.ConnectedDeviceCount > 0 && Display.displays.Length >= 2;

        void OnDeviceCount(uint count) => Evaluate($"devices={count}");

        void OnDisplaysUpdated() => Evaluate($"displays={Display.displays.Length}");

        /// <summary>状態が変わったら: ELF-MN1 が無ければ画面に戻し、接続できる条件がそろっていればすぐ試す</summary>
        void Evaluate(string reason)
        {
            if (!SonyRuntimeAvailable) return;
            if (SRDApplicationContext.ConnectedDeviceCount == 0)
            {
                _retryAt = -1;
                _failures = 0;
                if (Mode == DisplayMode.SpatialRealityDisplay) FallBackToPhone();
                return;
            }
            Debug.Log($"[display] {reason}: devices={SRDApplicationContext.ConnectedDeviceCount}, displays={Display.displays.Length}, active={_appActive}, mode={Mode}");
            if (!CanConnect) return;
            _retryDelay = FirstRetryDelay;
            TryConnect();
        }

        void OnSrdError(SRDApplicationContext.SRDErrorType error)
        {
            Debug.LogWarning($"[display] ELF-MN1: {error}");
            _lastError = error.ToString();
            if (Mode != DisplayMode.SpatialRealityDisplay) return; // 接続中の失敗は TryConnect が再試行する（報告もそこで出す）
            Debug.LogError($"[display] ELF-MN1 error while showing in 3D: {error}");
            if (error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_LOST ||
                error == SRDApplicationContext.SRDErrorType.ERROR_CONNECTION_LOST ||
                error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
            {
                FallBackToPhone();
                ScheduleRetry();
            }
        }

        async void TryConnect()
        {
            if (!CanConnect) return;
            _connecting = true;
            bool ok = false;
            try
            {
                // Sony の InitAsync は失敗すると SRD マネージャーの GameObject を無効にする。有効に戻してから試す
                if (!srdManager.gameObject.activeSelf) srdManager.gameObject.SetActive(true);
                ok = await srdManager.ConnectAsync();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[display] ELF-MN1 に接続できない: {e.Message}");
                _lastError = $"{e.GetType().Name}: {e.Message}";
            }
            finally
            {
                _connecting = false;
            }
            Debug.Log($"[display] connect {(ok ? "ok" : "failed")}: devices={SRDApplicationContext.ConnectedDeviceCount}, displays={Display.displays.Length}");
            if (ok)
            {
                Debug.Log($"[display] connected to ELF-MN1 after {_failures + 1} attempt(s)");
                SentrySdk.CaptureMessage("[display] connected to ELF-MN1", SentryLevel.Info);
                _failures = 0;
                _lastError = null;
                _retryDelay = FirstRetryDelay;
                SetMode(DisplayMode.SpatialRealityDisplay);
            }
            else
            {
                // 2〜10 秒おきに試し直すので、送るのは試し直しの連続ごとに最初の失敗だけ。何回目で成功したかは接続時の Debug.Log（Sentry のブレッドクラム）に出る
                if (_failures == 0)
                    Debug.LogError($"[display] could not connect to ELF-MN1: {_lastError ?? "ConnectAsync returned false"}");
                _failures++;
                ScheduleRetry();
            }
        }

        /// <summary>条件がそろっている間だけ、間隔を広げながら試し直す。そろっていなければ次の状態の変化を待つ</summary>
        void ScheduleRetry()
        {
            if (!CanConnect) return;
            _retryAt = Time.realtimeSinceStartup + _retryDelay;
            _retryDelay = Mathf.Min(_retryDelay * 2f, MaxRetryDelay);
        }

        void FallBackToPhone()
        {
            _lastError = null;
            if (srdManager != null && srdManager.IsConnectionActive) srdManager.Disconnect();
            SetMode(DisplayMode.Phone);
        }

        void SetMode(DisplayMode mode)
        {
            Mode = mode;
            // ELF-MN1 の映像は Display 1 に出る。端末の画面（Display 0）にもカメラを1台残し、ELF-MN1 の間は何も描かずに消すだけにする。
            // 描くカメラが無いと端末の画面は最後のフレームのまま止まり、URP がカメラの描画の中で重ねる UI も更新されない
            phoneCamera.gameObject.SetActive(true);
            phoneCamera.cullingMask = mode == DisplayMode.Phone ? ~0 : 0;
            if (mode == DisplayMode.Phone) FramePhoneCamera();
            ModeChanged?.Invoke(mode);
        }

        /// <summary>アバターの上半身が画面に収まる位置に普通のカメラを置く。immediate でなければ LateUpdate でなめらかに寄せる</summary>
        void FramePhoneCamera(bool immediate = true)
        {
            if (_target == null || phoneCamera == null) return;
            var bounds = new Bounds(_target.position, Vector3.zero);
            foreach (var r in _target.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            float height = Mathf.Max(0.1f, bounds.size.y);
            // 胸から上を中心に、身長の 6 割が縦に収まる距離
            var focus = new Vector3(bounds.center.x, bounds.min.y + height * 0.75f, bounds.center.z);
            float span = height * 0.6f;
            float distance = span / 2f / Mathf.Tan(phoneCamera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            var forward = _target.forward; // アバターの正面側から写す
            _cameraGoal = focus + forward * distance;
            _cameraGoalRotation = Quaternion.LookRotation(-forward, Vector3.up);
            _cameraMoving = !immediate;
            if (immediate)
            {
                _cameraVelocity = Vector3.zero;
                phoneCamera.transform.SetPositionAndRotation(_cameraGoal, _cameraGoalRotation);
            }
        }
    }
}
