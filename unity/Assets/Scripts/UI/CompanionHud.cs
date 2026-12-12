// 端末の画面の UI への橋渡し。UI そのものは iOS の SwiftUI（Assets/Plugins/iOS/SrdcUI.swift）が標準部品で描き、Unity は 3D だけを描く。
// ここは会話の状態・吹き出しの中身・頭の位置・声の大きさを毎フレーム渡すだけ。iOS 以外（エディター）では何も出さない。
// ・吹き出し: 利用者の声（端末の音声認識の途中経過をすぐ薄く、確定で濃く）と、イメリスの返事（考え中は「…」）。会話が止んでしばらくしたらしまう
// ・接続の状態は画面に文字で出さない（つながらないときは警告アイコンだけ。詳しくは設定シート）
// 話した内容・返事はログに出さない。
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace SrdCompanion
{
    [RequireComponent(typeof(CompanionApp))]
    public class CompanionHud : MonoBehaviour
    {
        // 会話が止んでから吹き出しを消すまで
        const float BubbleHoldSeconds = 8f;
        // つながらない状態がこれだけ続いたら「つながっていない」にする（それまでは接続中）
        const float OfflineAfterSeconds = 8f;

        [Tooltip("アバターのクレジット（BuildIOS がアバター設定か VRM のメタから設定する）。クレジットの先頭に出す")]
        public string avatarCredit;

        // アバター以外のクレジット（設定シートのクレジットに出す）
        const string OtherCredits =
            "キャラクターアニメーション: ピクシブ株式会社 VRoidプロジェクト\nFinal IK: RootMotion\nAnime Girl Idle Animations: Clean Curve Studio";

#if UNITY_IOS && !UNITY_EDITOR
        const string Lib = "__Internal";
        [DllImport(Lib)] static extern void srdc_ui_attach(byte[] credits, int length);
        [DllImport(Lib)] static extern void srdc_ui_set_status(int connection, int state, int onElf, byte[] detail, int length);
        [DllImport(Lib)] static extern void srdc_ui_set_levels(float input, float output);
        [DllImport(Lib)] static extern void srdc_ui_set_user(byte[] text, int length, int final, int visible);
        [DllImport(Lib)] static extern void srdc_ui_set_reply(byte[] text, int length, int thinking, int visible);
        [DllImport(Lib)] static extern void srdc_ui_set_anchor(float x, float y, int valid);
        [DllImport(Lib)] static extern int srdc_ui_bubble_frame(int which, float[] frame);
#else
        static void srdc_ui_attach(byte[] credits, int length) { }
        static void srdc_ui_set_status(int connection, int state, int onElf, byte[] detail, int length) { }
        static void srdc_ui_set_levels(float input, float output) { }
        static void srdc_ui_set_user(byte[] text, int length, int final, int visible) { }
        static void srdc_ui_set_reply(byte[] text, int length, int thinking, int visible) { }
        static void srdc_ui_set_anchor(float x, float y, int valid) { }
        static int srdc_ui_bubble_frame(int which, float[] frame) => 0;
#endif

        CompanionApp _app;
        VoiceSession _voice;
        Transform _head;

        float _offlineSince, _hideAt = -1;
        bool _interimNoted;
        int _connection = -1, _state = -1, _onElf = -1;
        string _detail;

        string _userText = "";
        bool _userFinal, _userVisible;
        string _replyText = "";
        bool _replyThinking, _replyVisible;

        readonly float[] _frame = new float[6];
        readonly System.Collections.Generic.HashSet<string> _reported = new System.Collections.Generic.HashSet<string>();
        readonly System.Collections.Generic.Dictionary<string, float> _shownSince = new System.Collections.Generic.Dictionary<string, float>();

        /// <summary>e2e 用: 吹き出しが画面に描かれているか（SwiftUI が描いた位置が画面の内側にある）と、その文字</summary>
        public bool UserBubbleShown => srdc_ui_bubble_frame(0, _frame) != 0;
        public bool ReplyBubbleShown => srdc_ui_bubble_frame(1, _frame) != 0 && !string.IsNullOrEmpty(_replyText);
        public string UserBubbleText => _userText;

        void Start()
        {
            _app = GetComponent<CompanionApp>();
            _voice = _app.voice;
            _voice.UserTranscript += OnUserTranscript;
            _voice.Transcript += OnTranscript;
            _voice.StateChanged += OnStateChanged;
            _app.AvatarLoaded += OnAvatarLoaded;
            if (_app.Avatar != null) OnAvatarLoaded(_app.Avatar);
            _offlineSince = Time.realtimeSinceStartup;

            var credits = string.IsNullOrEmpty(avatarCredit) ? OtherCredits : avatarCredit + "\n" + OtherCredits;
            var bytes = Encoding.UTF8.GetBytes(credits);
            srdc_ui_attach(bytes, bytes.Length);
            PushUser();
            PushReply();
        }

        void OnDestroy()
        {
            if (_voice != null)
            {
                _voice.UserTranscript -= OnUserTranscript;
                _voice.Transcript -= OnTranscript;
                _voice.StateChanged -= OnStateChanged;
            }
            if (_app != null) _app.AvatarLoaded -= OnAvatarLoaded;
        }

        void OnAvatarLoaded(UniVRM10.Vrm10Instance avatar)
        {
            var animator = avatar != null ? avatar.GetComponent<Animator>() : null;
            _head = animator != null ? animator.GetBoneTransform(HumanBodyBones.Head) : null;
        }

        void Update()
        {
            if (_voice == null) return;
            PushStatus();
            srdc_ui_set_levels(_voice.InSession ? Mathf.Clamp01(_voice.InputLevel) : 0f, Mathf.Clamp01(_voice.LipSyncLevel));
            PushAnchor();
            HideWhenQuiet();
            ReportLayout("user", 0, _userVisible && !string.IsNullOrEmpty(_userText));
            ReportLayout("reply", 1, _replyVisible && !string.IsNullOrEmpty(_replyText));
        }

        void PushStatus()
        {
            int connection;
            if (_voice.InSession)
            {
                _offlineSince = Time.realtimeSinceStartup;
                connection = 1;
            }
            else connection = Time.realtimeSinceStartup - _offlineSince > OfflineAfterSeconds ? 2 : 0;
            int state = (int)_voice.State;
            int onElf = _app.displayMode != null && _app.displayMode.Mode == DisplayMode.SpatialRealityDisplay ? 1 : 0;
            var detail = _app.StatusText ?? "";
            if (connection == _connection && state == _state && onElf == _onElf && detail == _detail) return;
            _connection = connection;
            _state = state;
            _onElf = onElf;
            _detail = detail;
            var bytes = Encoding.UTF8.GetBytes(detail);
            srdc_ui_set_status(connection, state, onElf, bytes, bytes.Length);
        }

        /// <summary>端末の画面にキャラを描いているときだけ、頭の位置（画面全体に対する 0〜1、左上が原点）を渡す</summary>
        void PushAnchor()
        {
            var mode = _app.displayMode;
            var cam = mode != null ? mode.phoneCamera : null;
            if (mode == null || mode.Mode != DisplayMode.Phone || cam == null || _head == null || Screen.width <= 0)
            {
                srdc_ui_set_anchor(0, 0, 0);
                return;
            }
            var p = cam.WorldToScreenPoint(_head.position);
            if (p.z <= 0)
            {
                srdc_ui_set_anchor(0, 0, 0);
                return;
            }
            // Unity の画面座標は左下が原点
            srdc_ui_set_anchor(p.x / Screen.width, 1f - p.y / Screen.height, 1);
        }

        void OnUserTranscript(string text, bool final)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // 途中経過は発話ごとに最初の 1 回だけ残す（ブレッドクラムは 100 件までなので、途中経過で埋めない）
            if (final || !_interimNoted) HudDiagnostics.Transcript(final ? "user_final" : "user_interim", text.Length);
            _interimNoted = !final;
            _userText = text;
            _userFinal = final;
            _userVisible = true;
            PushUser();
            // 新しい発話: 前の返事の吹き出しはしまう
            SetReply("", false, false);
            _hideAt = -1;
        }

        void OnStateChanged(CompanionState state)
        {
            if (state == CompanionState.Thinking) SetReply("", true, true);
            _hideAt = -1;
        }

        void OnTranscript(string role, string text, bool final)
        {
            // 利用者の側は端末の認識（UserTranscript）をそのまま出す。ここはイメリスの返事だけ
            if (role == "user" || string.IsNullOrWhiteSpace(text)) return;
            HudDiagnostics.Transcript(final ? "reply_final" : "reply_partial", text.Length);
            SetReply(text, false, true);
            _hideAt = -1;
        }

        void SetReply(string text, bool thinking, bool visible)
        {
            _replyText = text ?? "";
            _replyThinking = thinking;
            _replyVisible = visible;
            PushReply();
        }

        void PushUser()
        {
            var bytes = Encoding.UTF8.GetBytes(_userText);
            srdc_ui_set_user(bytes, bytes.Length, _userFinal ? 1 : 0, _userVisible ? 1 : 0);
        }

        void PushReply()
        {
            var bytes = Encoding.UTF8.GetBytes(_replyText);
            srdc_ui_set_reply(bytes, bytes.Length, _replyThinking ? 1 : 0, _replyVisible ? 1 : 0);
        }

        /// <summary>会話が止んでしばらくしたら吹き出しを両方しまう</summary>
        void HideWhenQuiet()
        {
            bool quiet = !_voice.InSession || _voice.State == CompanionState.Idle;
            if (!quiet || (!_userVisible && !_replyVisible))
            {
                _hideAt = -1;
                return;
            }
            if (_hideAt < 0) _hideAt = Time.realtimeSinceStartup + BubbleHoldSeconds;
            else if (Time.realtimeSinceStartup >= _hideAt)
            {
                _userVisible = false;
                PushUser();
                SetReply("", false, false);
            }
        }

        /// <summary>吹き出しを出したら、実際に描かれた配置を診断に 1 回だけ残す。0.5 秒たっても描かれていなければ、それ自体が不具合なのでそのまま記録する</summary>
        void ReportLayout(string name, int which, bool expected)
        {
            if (!expected)
            {
                _shownSince.Remove(name);
                return;
            }
            if (_reported.Contains(name)) return;
            if (!_shownSince.TryGetValue(name, out var since)) _shownSince[name] = since = Time.realtimeSinceStartup;
            bool shown = srdc_ui_bubble_frame(which, _frame) != 0;
            if (!shown && Time.realtimeSinceStartup - since < 0.5f) return;
            _reported.Add(name);
            HudDiagnostics.BubbleLayout(name, shown, new Rect(_frame[0], _frame[1], _frame[2], _frame[3]),
                new Vector2(_frame[4], _frame[5]), _app.displayMode != null ? _app.displayMode.Mode.ToString() : "none");
        }
    }
}
