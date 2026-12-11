// 表示先の切り替え。ELF-MN1 がつながっていれば立体表示、つながっていなければ端末の画面に普通のカメラで描く。
// 接続と切断を見て自動で切り替える。
using System;
using SRD.Core;
using SRD.Utils;
using UnityEngine;

namespace SrdCompanion
{
    public enum DisplayMode { Phone, SpatialRealityDisplay }

    public class DisplayModeController : MonoBehaviour
    {
        public PortraitSRDManager srdManager;
        [Tooltip("ELF-MN1 がないときに使う普通のカメラ（無ければ作る）")]
        public Camera phoneCamera;
        [Range(15f, 60f)] public float phoneFieldOfView = 30f;

        public DisplayMode Mode { get; private set; } = DisplayMode.Phone;
        public event Action<DisplayMode> ModeChanged;

        Transform _target;
        bool _connecting;

        void Awake()
        {
            if (srdManager == null) srdManager = FindFirstObjectByType<PortraitSRDManager>();
            if (srdManager != null) srdManager.IsAutoConnectEnabled = false; // 接続はここで行う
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
        }

        void OnEnable()
        {
            SRDApplicationContext.AddDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.AddSRDErrorOccurredEventListener(OnSrdError);
        }

        void OnDisable()
        {
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            SRDApplicationContext.RemoveSRDErrorOccurredEventListener(OnSrdError);
        }

        void Start()
        {
            SetMode(DisplayMode.Phone);
            if (SRDApplicationContext.ConnectedDeviceCount > 0) TryConnect();
        }

        /// <summary>端末の画面で写すアバター</summary>
        public void SetTarget(Transform avatar)
        {
            _target = avatar;
            FramePhoneCamera();
        }

        void OnDeviceCount(uint count)
        {
            if (count > 0) TryConnect();
            else FallBackToPhone();
        }

        void OnSrdError(SRDApplicationContext.SRDErrorType error)
        {
            if (error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_LOST ||
                error == SRDApplicationContext.SRDErrorType.ERROR_CONNECTION_LOST ||
                error == SRDApplicationContext.SRDErrorType.ERROR_DEVICE_NOT_FOUND)
                FallBackToPhone();
        }

        async void TryConnect()
        {
            if (srdManager == null || _connecting || Mode == DisplayMode.SpatialRealityDisplay) return;
            _connecting = true;
            try
            {
                if (await srdManager.ConnectAsync()) SetMode(DisplayMode.SpatialRealityDisplay);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"ELF-MN1 に接続できない: {e.Message}");
            }
            finally
            {
                _connecting = false;
            }
        }

        void FallBackToPhone()
        {
            if (srdManager != null && srdManager.IsConnectionActive) srdManager.Disconnect();
            SetMode(DisplayMode.Phone);
        }

        void SetMode(DisplayMode mode)
        {
            Mode = mode;
            phoneCamera.gameObject.SetActive(mode == DisplayMode.Phone);
            if (mode == DisplayMode.Phone) FramePhoneCamera();
            ModeChanged?.Invoke(mode);
        }

        /// <summary>アバターの上半身が画面に収まる位置に普通のカメラを置く</summary>
        void FramePhoneCamera()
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
            phoneCamera.transform.position = focus + forward * distance;
            phoneCamera.transform.rotation = Quaternion.LookRotation(-forward, Vector3.up);
        }
    }
}
