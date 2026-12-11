// アプリの骨格: バックエンドに接続し、VRM を読み込んで ELF-MN1 の表示空間に置き、音声経路をつなぐ。
// 状態（待機・聞き取り・思考・発話）はここで持つ。Cue の予約再生と表情・身振りは段階4で足す。
using System;
using System.Threading.Tasks;
using SRD.Core;
using UniVRM10;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion
{
    public enum CompanionState { Idle, Listening, Thinking, Speaking }

    public class CompanionApp : MonoBehaviour
    {
        [Tooltip("シーンの PortraitSRDisplayManager")]
        public PortraitSRDManager srdManager;

        [Tooltip("ELF-MN1 と端末の画面の切り替え（無ければ付ける）")]
        public DisplayModeController displayMode;

        [Tooltip("アバターの身長をこの割合で表示空間の高さに収める")]
        [Range(0.3f, 1f)] public float fillRatio = 0.9f;

        public CompanionState State { get; private set; } = CompanionState.Idle;

        BackendClient _backend;
        IVoiceTransport _voice;
        Vrm10Instance _avatar;
        int _replyId = -1;
        string _status = "";
        bool _showSettings;
        string _urlInput, _tokenInput;
        float _reconnectAt = -1;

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
            _urlInput = AppSettings.BackendUrl;
            _tokenInput = AppSettings.SharedToken;
            _showSettings = !AppSettings.IsConfigured;
        }

        async void Start()
        {
            if (AppSettings.IsConfigured) await ConnectAsync();
        }

        void Update()
        {
            _backend?.Pump();
            (_voice as NativeVoiceTransport)?.Pump();
            if (_reconnectAt > 0 && Time.realtimeSinceStartup >= _reconnectAt)
            {
                _reconnectAt = -1;
                _ = ConnectAsync();
            }
        }

        void OnApplicationPause(bool paused)
        {
            // バックグラウンドに移ったらセッションを閉じる
            if (paused) Disconnect();
            else if (AppSettings.IsConfigured) _reconnectAt = Time.realtimeSinceStartup + 1f;
        }

        void OnDestroy() => Disconnect();

        async Task ConnectAsync()
        {
            Disconnect();
            _status = "接続中";
            _backend = new BackendClient();
            _backend.OnMessage += OnServerMessage;
            _backend.OnAudio += (replyId, pcm) => { if (replyId == _replyId) _voice?.EnqueueAudio(replyId, pcm); };
            _backend.OnClosed += reason =>
            {
                _status = $"切断: {reason}";
                StopVoice();
                // 同じセッションは使わず、間隔を空けて新しく始める
                _reconnectAt = Time.realtimeSinceStartup + 5f;
            };
            try
            {
                await _backend.ConnectAsync(AppSettings.WebSocketUri, AppSettings.SharedToken, AppSettings.EndUserId);
            }
            catch (Exception e)
            {
                _status = $"接続できない: {e.Message}";
                _reconnectAt = Time.realtimeSinceStartup + 5f;
            }
        }

        void Disconnect()
        {
            StopVoice();
            if (_backend != null)
            {
                _ = _backend.SendAsync(ClientMessages.Stop());
                _backend.Dispose();
                _backend = null;
            }
        }

        async void OnServerMessage(ServerMessage m)
        {
            switch (m.type)
            {
                case "ready":
                    _status = "準備完了";
                    if (_avatar == null && !string.IsNullOrEmpty(m.vrmUrl)) await LoadAvatarAsync(m.vrmUrl);
                    await _backend.SendAsync(ClientMessages.Start());
                    break;
                case "session":
                    StartVoice(m.transport);
                    break;
                case "reply_start":
                    _replyId = m.replyId;
                    State = CompanionState.Thinking;
                    break;
                case "reply_end":
                    if (m.replyId == _replyId) _voice?.EndOfReply(m.replyId);
                    break;
                case "transcript":
                    if (m.final) _status = $"{(m.role == "user" ? "あなた" : "相手")}: {m.text}";
                    break;
                case "session_end":
                    StopVoice();
                    _reconnectAt = Time.realtimeSinceStartup + 5f;
                    break;
                case "error":
                    _status = $"エラー {m.code}: {m.message}";
                    break;
            }
        }

        void StartVoice(TransportInfo transport)
        {
            StopVoice();
            if (transport == null || transport.kind != "native")
            {
                _status = $"未対応の音声経路: {transport?.kind}";
                return;
            }
            var voice = new NativeVoiceTransport();
            voice.UserSpeechStarted += () =>
            {
                State = CompanionState.Listening;
                voice.Interrupt();
                _ = _backend?.SendAsync(ClientMessages.UserSpeechStart());
            };
            voice.UserText += (id, text, final) =>
            {
                _ = _backend?.SendAsync(ClientMessages.UserText(id, text, final));
                if (final) State = CompanionState.Thinking;
            };
            voice.RemoteSpeechStarted += replyId => State = CompanionState.Speaking;
            voice.RemoteSpeechEnded += (replyId, ms, interrupted) =>
            {
                _ = _backend?.SendAsync(ClientMessages.Played(replyId, ms, interrupted));
                if (State == CompanionState.Speaking) State = CompanionState.Idle;
            };
            voice.Error += msg => _status = $"音声: {msg}";
            _voice = voice;
            _voice.Start();
            State = CompanionState.Idle;
        }

        void StopVoice()
        {
            _voice?.Dispose();
            _voice = null;
            _replyId = -1;
            State = CompanionState.Idle;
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
            _status = "準備完了";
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
            GUILayout.Label($"{State} / {(displayMode != null && displayMode.Mode == DisplayMode.SpatialRealityDisplay ? "ELF-MN1" : "画面")} / {_status}");
            if (!_showSettings)
            {
                if (GUILayout.Button("設定", GUILayout.Width(80))) _showSettings = true;
            }
            else
            {
                GUILayout.Label("バックエンドの URL（例 http://192.168.1.10:8080）");
                _urlInput = GUILayout.TextField(_urlInput ?? "");
                GUILayout.Label("共有トークン");
                _tokenInput = GUILayout.PasswordField(_tokenInput ?? "", '*');
                if (GUILayout.Button("保存して接続"))
                {
                    AppSettings.BackendUrl = _urlInput;
                    AppSettings.SharedToken = _tokenInput;
                    _showSettings = false;
                    _ = ConnectAsync();
                }
            }
            GUILayout.EndArea();
        }
    }
}
