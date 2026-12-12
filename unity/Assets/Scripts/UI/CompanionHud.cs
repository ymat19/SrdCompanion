// 端末の画面の UI への橋渡し。UI そのものは iOS の SwiftUI（Assets/Plugins/iOS/SrdcUI.swift）が標準部品で描き、Unity は 3D だけを描く。
// 吹き出しの中身は ChatdollKit の公式の差し込み口 MessageWindowBase（AIAvatar.UserMessageWindow / CharacterMessageWindow、SwiftUIMessageWindow）から、
// 会話の状態は ChatdollKit の DialogProcessor・SpeechListener・SpeechController から取り、毎フレーム SwiftUI に渡す。
// 画面のマイクボタンで切られたら ChatdollKit のマイクを止める。iOS 以外（エディター）では何も出さない。話した内容・返事はログに出さない。
using System.Runtime.InteropServices;
using System.Text;
using ChatdollKit.Dialog;
using SrdCompanion.Chatdoll;
using UnityEngine;

namespace SrdCompanion
{
    [RequireComponent(typeof(CompanionApp))]
    public class CompanionHud : MonoBehaviour
    {
        // 会話が止んでから吹き出しを消すまで
        const float BubbleHoldSeconds = 8f;

        [Tooltip("アバターのクレジット（BuildIOS がアバター設定か VRM のメタから設定する）。クレジットの先頭に出す")]
        public string avatarCredit;

        // アバター以外のクレジット（設定シートのクレジットに出す）
        const string OtherCredits =
            "ChatdollKit: uezo (Apache-2.0)\nuLipSync: hecomi (MIT)\nFinal IK: RootMotion\nAnime Girl Idle Animations: Clean Curve Studio";

#if UNITY_IOS && !UNITY_EDITOR
        const string Lib = "__Internal";
        [DllImport(Lib)] static extern void srdc_ui_attach(byte[] credits, int length);
        [DllImport(Lib)] static extern void srdc_ui_set_status(int connection, int state, int onElf, byte[] detail, int length);
        [DllImport(Lib)] static extern void srdc_ui_set_levels(float input, float output);
        [DllImport(Lib)] static extern void srdc_ui_set_user(byte[] text, int length, int final, int visible);
        [DllImport(Lib)] static extern void srdc_ui_set_reply(byte[] text, int length, int thinking, int visible);
        [DllImport(Lib)] static extern void srdc_ui_set_anchor(float x, float y, int valid);
        [DllImport(Lib)] static extern int srdc_ui_muted();
#else
        static void srdc_ui_attach(byte[] credits, int length) { }
        static void srdc_ui_set_status(int connection, int state, int onElf, byte[] detail, int length) { }
        static void srdc_ui_set_levels(float input, float output) { }
        static void srdc_ui_set_user(byte[] text, int length, int final, int visible) { }
        static void srdc_ui_set_reply(byte[] text, int length, int thinking, int visible) { }
        static void srdc_ui_set_anchor(float x, float y, int valid) { }
        static int srdc_ui_muted() => 0;
#endif

        // SwiftUI の SrdcConnection / SrdcCompanionState と同じ値
        const int Online = 1, Offline = 2;
        const int Idle = 0, Listening = 1, Thinking = 2, Speaking = 3;

        CompanionApp _app;
        CompanionConversation _conv;
        Transform _head;
        readonly float[] _samples = new float[256];

        float _hideAt = -1;
        int _connection = -1, _state = -1, _onElf = -1, _muted = -1;
        string _detail;

        string _userText = "";
        bool _userVisible;
        string _replyText = "";
        bool _replyThinking, _replyVisible;

        void Start()
        {
            _app = GetComponent<CompanionApp>();
            _conv = _app.conversation;
            _app.AvatarLoaded += OnAvatarLoaded;
            AppleSpeechListener.RecognitionFailed += OnRecognitionFailed;
            if (_app.Avatar != null) OnAvatarLoaded(_app.Avatar);

            var credits = string.IsNullOrEmpty(avatarCredit) ? OtherCredits : avatarCredit + "\n" + OtherCredits;
            var bytes = Encoding.UTF8.GetBytes(credits);
            srdc_ui_attach(bytes, bytes.Length);
            PushUser();
            PushReply();
        }

        void OnDestroy()
        {
            if (_app != null) _app.AvatarLoaded -= OnAvatarLoaded;
            AppleSpeechListener.RecognitionFailed -= OnRecognitionFailed;
        }

        void OnAvatarLoaded(UniVRM10.Vrm10Instance avatar)
        {
            var animator = avatar != null ? avatar.GetComponent<Animator>() : null;
            _head = animator != null ? animator.GetBoneTransform(HumanBodyBones.Head) : null;
        }

        /// <summary>利用者の発話が文字になった（SwiftUIMessageWindow から）</summary>
        public void ShowUser(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            _userText = text;
            _userVisible = true;
            PushUser();
            // 新しい発話: 前の返事の吹き出しはしまう
            SetReply("", false, false);
            _hideAt = -1;
        }

        /// <summary>返事の1文が鳴り始めた（SwiftUIMessageWindow から）。返事の吹き出しに足していく</summary>
        public void ShowReply(string sentence)
        {
            if (string.IsNullOrWhiteSpace(sentence)) return;
            SetReply(_replyThinking || !_replyVisible ? sentence : _replyText + sentence, false, true);
            _hideAt = -1;
        }

        /// <summary>聞き取れなかった（認識の失敗、マイクか音声認識が許可されていない）。利用者の吹き出しに理由を出す</summary>
        void OnRecognitionFailed(string reason)
        {
            _userText = $"聞き取れませんでした（{reason}）";
            _userVisible = true;
            PushUser();
            _hideAt = -1;
        }

        void Update()
        {
            if (_conv == null)
            {
                // 会話の部品が無い（CompanionApp が LogError にし、StatusText に理由を入れている）。理由を画面の接続の表示に出す
                PushStatus(Idle);
                return;
            }
            ApplyMute();
            int state = State();
            if (state == Thinking && !_replyThinking && (!_replyVisible || _state != Thinking)) SetReply("", true, true);
            PushStatus(state);
            float input = !_conv.Microphone.IsMuted ? Mathf.InverseLerp(-60f, -10f, _conv.Microphone.CurrentVolumeDb) : 0f;
            srdc_ui_set_levels(input, OutputLevel());
            PushAnchor();
            HideWhenQuiet(state);
        }

        void ApplyMute()
        {
            int muted = srdc_ui_muted();
            if (muted == _muted) return;
            _muted = muted;
            _conv.Microphone.MuteMicrophone(muted != 0);
        }

        int State()
        {
            if (_conv.Model.SpeechController.AudioSource.isPlaying) return Speaking;
            switch (_conv.Dialog.Status)
            {
                // 返事を待っている（LLM の最初の応答の前）
                case DialogProcessor.DialogStatus.Initializing:
                case DialogProcessor.DialogStatus.Routing:
                case DialogProcessor.DialogStatus.Processing:
                    return Thinking;
                // 返事を出している（ChatdollKit の ShowContentAsync。文の合成を待つ間と文の間は声が鳴っていない）。
                // 考え中にすると、出した返事の吹き出しを「…」で置き換えてしまう
                case DialogProcessor.DialogStatus.Responding:
                    return Speaking;
            }
            if (_conv.Listener.IsVoiceDetected) return Listening;
            return Idle;
        }

        float OutputLevel()
        {
            var source = _conv.Model.SpeechController.AudioSource;
            if (!source.isPlaying) return 0f;
            source.GetOutputData(_samples, 0);
            float sum = 0f;
            foreach (var s in _samples) sum += s * s;
            return Mathf.Clamp01(Mathf.Sqrt(sum / _samples.Length) * 4f);
        }

        void PushStatus(int state)
        {
            int connection = _conv == null || _conv.LastError != null ? Offline : Online;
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
            srdc_ui_set_user(bytes, bytes.Length, 1, _userVisible ? 1 : 0);
        }

        void PushReply()
        {
            var bytes = Encoding.UTF8.GetBytes(_replyText);
            srdc_ui_set_reply(bytes, bytes.Length, _replyThinking ? 1 : 0, _replyVisible ? 1 : 0);
        }

        /// <summary>会話が止んでしばらくしたら吹き出しを両方しまう</summary>
        void HideWhenQuiet(int state)
        {
            if (state != Idle || (!_userVisible && !_replyVisible))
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
    }
}
