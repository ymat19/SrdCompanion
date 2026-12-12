// アプリの骨格: VRM を読み込んで ELF-MN1 の表示空間に置く。
// 接続と音声は VoiceSession（Assets/Voice）、表情と口パクは AvatarRig（Scripts/Avatar）が受け持つ。
// VRM は起動時に端末の保存分か同梱分をすぐ出し、ready でバックエンドの VRM が変わっていれば差し替える。
using System;
using System.Threading.Tasks;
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
        bool _loadingAvatar;
        string _status = "";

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
            voice.Ready += OnReady;
            if (rig == null) rig = GetComponent<AvatarRig>();
            if (rig == null)
            {
                rig = gameObject.AddComponent<AvatarRig>();
                rig.voice = voice;
            }
        }

        async void Start()
        {
            // バックエンドを待たずに、前回の VRM か同梱の VRM を出す
            var bytes = AvatarSource.LoadLocal(out var from);
            if (bytes == null) return;
            _loadingAvatar = true;
            try
            {
                await ShowAvatarAsync(bytes, from);
            }
            finally
            {
                _loadingAvatar = false;
            }
        }

        void OnDestroy()
        {
            if (voice != null) voice.Ready -= OnReady;
        }

        async void OnReady(ServerMessage ready)
        {
            if (_loadingAvatar || string.IsNullOrEmpty(ready.vrmUrl)) return;
            _loadingAvatar = true;
            try
            {
                if (_avatar == null) _status = "VRM を読み込み中";
                var r = await AvatarSource.FetchAsync(AppSettings.HttpUri(ready.vrmUrl), AppSettings.SharedToken);
                if (r.error != null)
                {
                    // 手元の VRM が出ていればそのまま使う
                    if (_avatar == null) _status = $"VRM を取得できない: {r.error}";
                    return;
                }
                if (r.bytes != null) await ShowAvatarAsync(r.bytes, "バックエンド");
                else if (_avatar == null && r.notModified)
                {
                    var bytes = AvatarSource.LoadLocal(out var from);
                    if (bytes != null) await ShowAvatarAsync(bytes, from);
                }
            }
            finally
            {
                _loadingAvatar = false;
            }
        }

        async Task ShowAvatarAsync(byte[] bytes, string from)
        {
            Vrm10Instance avatar;
            string reason = null;
            try
            {
                avatar = await Vrm10.LoadBytesAsync(bytes, canLoadVrm0X: true, showMeshes: true);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                avatar = null;
                reason = $"{e.GetType().Name}: {e.Message}";
            }
            if (avatar == null)
            {
                // 原因を画面に出す（端末のログを見られないため）
                _status = $"VRM を読めない（{from}, {bytes.Length / 1024} KB）{reason}";
                return;
            }
            if (_avatar != null) Destroy(_avatar.gameObject);
            _avatar = avatar;
            PlaceAvatar(_avatar.gameObject);
            displayMode.SetTarget(_avatar.transform);
            rig.Attach(_avatar);
            _status = "";
            AvatarLoaded?.Invoke(_avatar);
        }

        // ELF-MN1 のパネル（Sony プラグインの Portrait 仕様と同じ値）: 幅 6.804 cm、高さ 13.608 cm、25 度傾き
        const float PanelHeight = 0.13608f;
        const float PanelTiltDeg = 25f;

        /// <summary>アバターを表示空間の底に立たせ、全身が収まるよう表示空間の倍率を合わせる</summary>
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
        }

        void OnGUI()
        {
            var s = Mathf.Max(1, Screen.dpi / 160f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1));
            float w = Screen.width / s - 20;
            GUILayout.BeginArea(new Rect(10, 40, w, Screen.height / s - 50));
            var display = displayMode != null && displayMode.Mode == DisplayMode.SpatialRealityDisplay ? "ELF-MN1" : "画面";
            var status = string.IsNullOrEmpty(_status) ? voice?.Status : _status;
            GUILayout.Label($"{State} / {display} / {status}");
            voice?.DrawGui();
            GUILayout.EndArea();
        }
    }
}
