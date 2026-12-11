// アプリの骨格: VRM を読み込んで ELF-MN1 の表示空間に置く。
// 接続と音声は VoiceSession（Assets/Voice）が受け持ち、ここは ready で VRM を読むだけ。
using System;
using System.Threading.Tasks;
using SRD.Core;
using UniVRM10;
using UnityEngine;
using UnityEngine.Networking;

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

        public CompanionState State => voice != null ? voice.State : CompanionState.Idle;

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
        }

        void OnDestroy()
        {
            if (voice != null) voice.Ready -= OnReady;
        }

        async void OnReady(ServerMessage ready)
        {
            if (_avatar != null || _loadingAvatar || string.IsNullOrEmpty(ready.vrmUrl)) return;
            _loadingAvatar = true;
            try
            {
                await LoadAvatarAsync(ready.vrmUrl);
            }
            finally
            {
                _loadingAvatar = false;
            }
        }

        async Task LoadAvatarAsync(string vrmPath)
        {
            _status = "VRM を読み込み中";
            using var req = UnityWebRequest.Get(AppSettings.HttpUri(vrmPath));
            req.SetRequestHeader("Authorization", "Bearer " + AppSettings.SharedToken);
            var op = req.SendWebRequest();
            while (!op.isDone) await Task.Yield();
            if (req.result != UnityWebRequest.Result.Success)
            {
                _status = $"VRM を取得できない: {req.error}";
                return;
            }
            _avatar = await Vrm10.LoadBytesAsync(req.downloadHandler.data, canLoadVrm0X: true, showMeshes: true);
            if (_avatar == null)
            {
                _status = "VRM を読めない";
                return;
            }
            PlaceAvatar(_avatar.gameObject);
            displayMode.SetTarget(_avatar.transform);
            _status = "";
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
