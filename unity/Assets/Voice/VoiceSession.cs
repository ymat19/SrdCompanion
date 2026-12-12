// 会話の音声側: バックエンドとの WebSocket、マイク→認識→送信、TTS 音声の再生、接続先の設定画面。
// アバター側（表情・口パク・身振り）はここのイベントとプロパティを読むだけにする。イベントはすべてメインスレッドで呼ばれる。
using System;
using System.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    public enum CompanionState { Idle, Listening, Thinking, Speaking }

    public class VoiceSession : MonoBehaviour
    {
        /// <summary>バックエンドの準備ができた（vocabularyVersion）</summary>
        public event Action<ServerMessage> Ready;
        /// <summary>音声経路（マイク・認識・再生）のエラー</summary>
        public event Action<string> VoiceError;
        /// <summary>サーバーが送ってきた error（code, message）</summary>
        public event Action<string, string> ServerError;
        /// <summary>こちらから切ったのではない切断・接続失敗・セッション終了（理由）</summary>
        public event Action<string> Disconnected;
        public event Action<CompanionState> StateChanged;
        /// <summary>返答が始まった（まだ音は鳴っていない）</summary>
        public event Action<int> ReplyStarted;
        /// <summary>返答の Cue（atMs はその返答の再生位置 PlaybackMs で測る）。今の返答の分だけ届く</summary>
        public event Action<int, Cue[], bool> CuesReceived;
        /// <summary>返答の声の再生が始まった。時刻は PlaybackMs で測る</summary>
        public event Action<int> SpeechStarted;
        /// <summary>返答の声が止んだ（replyId, 鳴らした ms, 割り込まれたか）</summary>
        public event Action<int, float, bool> SpeechEnded;
        /// <summary>受け取った TTS 音声（replyId, 48 kHz モノラル 16bit little-endian PCM）。口の形の解析用。今の返答の分だけ。再生は受信スレッドで済んでいる</summary>
        public event Action<int, byte[]> AudioReceived;
        /// <summary>バックエンドが返答を送り終えた（replyId, interrupted）</summary>
        public event Action<int, bool> ReplyEnded;
        /// <summary>字幕（role: user / assistant, text, final）</summary>
        public event Action<string, string, bool> Transcript;

        public CompanionState State { get; private set; } = CompanionState.Idle;
        public string Status { get; private set; } = "";
        public bool IsConnected => _backend != null && _backend.IsOpen;
        /// <summary>会話のセッションが始まっている（session を受けて音声経路ができた）。話しかけられるのはこの間だけ</summary>
        public bool InSession => IsConnected && _voice != null;
        /// <summary>今の返答の replyId（なければ -1）</summary>
        public int CurrentReplyId => _replyId;
        /// <summary>再生中の音量（0〜1）。口パク用</summary>
        public float LipSyncLevel => _voice?.OutputLevel ?? 0f;
        /// <summary>今の返答の再生位置（ms）。Cue・表情・口の形はこの時計1本で進める。鳴っていなければ負</summary>
        public float PlaybackMs => _voice != null && _replyId >= 0 ? _voice.PlaybackMs(_replyId) : -1f;

        volatile BackendClient _backend; // 受信スレッドの AudioSink からも読む
        volatile IVoiceTransport _voice; // 受信スレッドの AudioSink からも読む
        int _replyId = -1;
        bool _speaking;
        float _reconnectAt = -1;
        float _reconnectDelay = 2f;
        int _typedSeq;

        bool _showSettings;
        string _urlInput, _tokenInput, _textInput = "";

        void Awake()
        {
            _urlInput = AppSettings.BackendUrl;
            _tokenInput = AppSettings.SharedToken;
            _showSettings = !AppSettings.IsConfigured;
        }

        void Start()
        {
            // 許可の要求は接続より前に1回だけ済ませる（会話中に許可ダイアログを出さない）
            NativeVoiceTransport.PermissionsRequested += OnPermissionsRequested;
            NativeVoiceTransport.EnteredBackground += OnEnteredBackground;
            NativeVoiceTransport.WillEnterForeground += OnWillEnterForeground;
            NativeVoiceTransport.PrepareApp();
        }

        void OnPermissionsRequested()
        {
            if (AppSettings.IsConfigured && _backend == null) _ = ConnectAsync();
        }

        // 切るのはバックグラウンドに入った時だけ（許可ダイアログやコントロールセンターでの非アクティブでは切らない）
        void OnEnteredBackground()
        {
            _reconnectAt = -1;
            Disconnect();
        }

        void OnWillEnterForeground()
        {
            if (!AppSettings.IsConfigured || IsConnected) return;
            _reconnectDelay = 2f;
            _ = ConnectAsync();
        }

        void Update()
        {
            _backend?.Pump();
            NativeVoiceTransport.Pump();
            if (_reconnectAt > 0 && Time.realtimeSinceStartup >= _reconnectAt)
            {
                _reconnectAt = -1;
                _ = ConnectAsync();
            }
        }

        void OnDestroy()
        {
            NativeVoiceTransport.PermissionsRequested -= OnPermissionsRequested;
            NativeVoiceTransport.EnteredBackground -= OnEnteredBackground;
            NativeVoiceTransport.WillEnterForeground -= OnWillEnterForeground;
            Disconnect();
        }

        /// <summary>接続先を変えてつなぎ直す</summary>
        public void Configure(string backendUrl, string sharedToken)
        {
            AppSettings.BackendUrl = backendUrl;
            AppSettings.SharedToken = sharedToken;
            _reconnectDelay = 2f;
            _ = ConnectAsync();
        }

        /// <summary>声の代わりに文字で話しかける（認識が使えないときの確認用）</summary>
        public void SendText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !InSession) return;
            OnUserSpeechStarted();
            _typedSeq++;
            _ = _backend.SendAsync(ClientMessages.UserText($"t{_typedSeq}", text.Trim(), true));
            SetState(CompanionState.Thinking);
        }

        async Task ConnectAsync()
        {
            Disconnect();
            if (!AppSettings.IsConfigured) return;
            Status = "接続中";
            var backend = new BackendClient();
            _backend = backend;
            backend.OnMessage += OnServerMessage;
            backend.OnAudio += OnAudio;
            backend.AudioSink = (replyId, pcm) =>
            {
                if (_backend == backend) _voice?.EnqueueAudio(replyId, pcm);
            };
            backend.OnClosed += reason =>
            {
                if (_backend != backend) return;
                Status = $"切断: {reason}";
                Disconnected?.Invoke(reason);
                StopVoice();
                ScheduleReconnect();
            };
            try
            {
                Uri uri = AppSettings.WebSocketUri;
                await backend.ConnectAsync(uri, AppSettings.SharedToken, AppSettings.EndUserId);
            }
            catch (Exception e)
            {
                if (_backend != backend) return;
                Status = $"接続できない: {e.Message}";
                Disconnected?.Invoke(e.Message);
                AppSettings.NextCandidate();
                ScheduleReconnect();
            }
        }

        // 同じセッションは使わず、間隔を広げながら新しく始める（最大 30 秒）
        void ScheduleReconnect()
        {
            _reconnectAt = Time.realtimeSinceStartup + _reconnectDelay;
            _reconnectDelay = Mathf.Min(_reconnectDelay * 2f, 30f);
        }

        void Disconnect()
        {
            StopVoice();
            if (_backend != null)
            {
                var b = _backend;
                _backend = null;
                b.Close(ClientMessages.Stop());
            }
        }

        void OnServerMessage(ServerMessage m)
        {
            if (m == null) return;
            switch (m.type)
            {
                case "ready":
                    Status = "準備完了";
                    _reconnectDelay = 2f;
                    AppSettings.MarkConnected();
                    Ready?.Invoke(m);
                    _ = _backend?.SendAsync(ClientMessages.Start());
                    break;
                case "session":
                    StartVoice(m.transport);
                    break;
                case "reply_start":
                    _replyId = m.replyId;
                    _speaking = false;
                    SetState(CompanionState.Thinking);
                    ReplyStarted?.Invoke(m.replyId);
                    break;
                case "cues":
                    if (m.replyId == _replyId) CuesReceived?.Invoke(m.replyId, m.cues ?? Array.Empty<Cue>(), m.final);
                    break;
                case "reply_end":
                    if (m.replyId == _replyId)
                    {
                        _voice?.EndOfReply(m.replyId);
                        // 音が一度も鳴らなかった返答（空や割り込み）は待機に戻す
                        if (!_speaking && State == CompanionState.Thinking) SetState(CompanionState.Idle);
                    }
                    ReplyEnded?.Invoke(m.replyId, m.interrupted);
                    break;
                case "transcript":
                    if (m.final) Status = $"{(m.role == "user" ? "あなた" : "相手")}: {m.text}";
                    Transcript?.Invoke(m.role, m.text, m.final);
                    break;
                case "session_end":
                    Status = $"セッション終了: {m.reason}";
                    Disconnected?.Invoke(m.reason);
                    StopVoice();
                    if (m.reason != "replaced") ScheduleReconnect();
                    break;
                case "error":
                    Status = $"エラー {m.code}: {m.message}";
                    ServerError?.Invoke(m.code, m.message);
                    break;
            }
        }

        void OnAudio(int replyId, byte[] pcm)
        {
            if (replyId != _replyId || _voice == null) return;
            AudioReceived?.Invoke(replyId, pcm);
        }

        void StartVoice(TransportInfo transport)
        {
            StopVoice();
            if (transport == null || transport.kind != "native")
            {
                Status = $"未対応の音声経路: {transport?.kind}";
                VoiceError?.Invoke(Status);
                return;
            }
            var voice = new NativeVoiceTransport();
            voice.UserSpeechStarted += () =>
            {
                OnUserSpeechStarted();
                _ = _backend?.SendAsync(ClientMessages.UserSpeechStart());
            };
            voice.UserText += (id, text, final) =>
            {
                _ = _backend?.SendAsync(ClientMessages.UserText(id, text, final));
                if (final) SetState(string.IsNullOrWhiteSpace(text) ? CompanionState.Idle : CompanionState.Thinking);
            };
            voice.RemoteSpeechStarted += replyId =>
            {
                if (replyId != _replyId) return;
                _speaking = true;
                SetState(CompanionState.Speaking);
                SpeechStarted?.Invoke(replyId);
            };
            voice.RemoteSpeechEnded += (replyId, ms, interrupted) =>
            {
                _ = _backend?.SendAsync(ClientMessages.Played(replyId, ms, interrupted));
                SpeechEnded?.Invoke(replyId, ms, interrupted);
                if (replyId == _replyId) _speaking = false;
                if (State == CompanionState.Speaking) SetState(CompanionState.Idle);
            };
            voice.Error += msg =>
            {
                Status = $"音声: {msg}";
                VoiceError?.Invoke(msg);
            };
            _voice = voice;
            _voice.Start();
            SetState(CompanionState.Idle);
        }

        /// <summary>利用者が話し始めた: 鳴っている返答を止め、その返答の残りの音声と Cue は捨てる</summary>
        void OnUserSpeechStarted()
        {
            if (_replyId >= 0)
            {
                _voice?.Interrupt(_replyId);
                _replyId = -1;
                _speaking = false;
            }
            SetState(CompanionState.Listening);
        }

        void StopVoice()
        {
            _voice?.Dispose();
            _voice = null;
            _replyId = -1;
            _speaking = false;
            SetState(CompanionState.Idle);
        }

        void SetState(CompanionState s)
        {
            if (State == s) return;
            State = s;
            StateChanged?.Invoke(s);
        }

        /// <summary>設定画面と文字入力。CompanionApp の OnGUI の中から呼ぶ</summary>
        public void DrawGui()
        {
            if (!_showSettings)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("設定", GUILayout.Width(80))) _showSettings = true;
                _textInput = GUILayout.TextField(_textInput ?? "");
                if (GUILayout.Button("送る", GUILayout.Width(80)) && InSession)
                {
                    SendText(_textInput);
                    _textInput = "";
                }
                GUILayout.EndHorizontal();
                return;
            }
            GUILayout.Label("バックエンドの URL（例 http://192.168.1.10:8080）");
            _urlInput = GUILayout.TextField(_urlInput ?? "");
            GUILayout.Label("共有トークン");
            _tokenInput = GUILayout.PasswordField(_tokenInput ?? "", '*');
            bool valid = Uri.TryCreate((_urlInput ?? "").Trim(), UriKind.Absolute, out var u) &&
                         (u.Scheme == "http" || u.Scheme == "https") && !string.IsNullOrWhiteSpace(_tokenInput);
            if (!valid) GUILayout.Label("http:// か https:// で始まる URL とトークンを入れる");
            GUILayout.BeginHorizontal();
            GUI.enabled = valid;
            if (GUILayout.Button("保存して接続"))
            {
                _showSettings = false;
                Configure(_urlInput, _tokenInput);
            }
            GUI.enabled = true;
            if (AppSettings.IsConfigured && GUILayout.Button("閉じる", GUILayout.Width(80))) _showSettings = false;
            GUILayout.EndHorizontal();
        }
    }
}
