// 画面の表示（UI Toolkit）。キャラを全面に出し、上に会話の状態、下に字幕だけを出す。利用者が操作するものは置かない（クレジットの ⓘ だけ）。
// 見た目は Assets/UI の UXML・USS が持ち、ここは VoiceSession の状態を表示に移すだけ。
// UIDocument と Panel Settings アセットは BuildIOS がシーンに置く。
// ELF-MN1 がつながっていても、表示は端末の画面に出す。
using UnityEngine;
using UnityEngine.UIElements;

namespace SrdCompanion
{
    [RequireComponent(typeof(CompanionApp))]
    public class CompanionHud : MonoBehaviour
    {
        // 返事が終わってから字幕を消すまで
        const float CaptionHoldSeconds = 6f;
        // つながらない状態がこれだけ続いたら「つながりません」にする（それまでは「接続中」）
        const float OfflineAfterSeconds = 8f;

        [Tooltip("画面の表示（BuildIOS が設定する）")]
        public UIDocument document;

        [Tooltip("アバターのクレジット（BuildIOS がアバター設定か VRM のメタから設定する）。クレジットの先頭に出す")]
        public string avatarCredit;

        CompanionApp _app;
        VoiceSession _voice;

        VisualElement _safe, _pill, _dot, _captions, _credits, _sheet;
        Label _stateLabel, _userCaption, _replyCaption;
        IVisualElementScheduledItem _pulse;

        string _stateClass;
        Rect _safeArea;
        Vector2 _panelSize;
        float _offlineSince;
        float _hideCaptionsAt = -1;
        bool _captionsShown;

        // UIDocument は OnEnable で UI を作るので、出そろった Start で組み立てる
        void Start()
        {
            _app = GetComponent<CompanionApp>();
            _voice = _app.voice;
            _voice.Transcript += OnTranscript;
            _offlineSince = Time.realtimeSinceStartup;

            var root = document.rootVisualElement;
            _safe = root.Q("safe");
            _pill = root.Q("state-pill");
            _dot = root.Q("state-dot");
            _stateLabel = root.Q<Label>("state-label");
            _captions = root.Q("captions");
            _userCaption = root.Q<Label>("user-caption");
            _replyCaption = root.Q<Label>("reply-caption");
            _credits = root.Q("credits");
            _sheet = root.Q("credits-sheet");
            if (!string.IsNullOrEmpty(avatarCredit))
            {
                var body = root.Q<Label>("credits-body");
                body.text = avatarCredit + "\n" + body.text;
            }

            root.Q<Button>("info-button").clicked += () => _credits.RemoveFromClassList("is-closed");
            root.Q<Button>("credits-close").clicked += () => _credits.AddToClassList("is-closed");
            // シートの外を触っても閉じる
            _credits.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.target == _credits) _credits.AddToClassList("is-closed");
            });

            // 聞いている間は点を脈打たせる
            _pulse = _dot.schedule.Execute(() => _dot.ToggleInClassList("is-pulse")).Every(600);
            _pulse.Pause();
            SetCaption(_userCaption, "");
            SetCaption(_replyCaption, "");
        }

        void OnDestroy()
        {
            if (_voice != null) _voice.Transcript -= OnTranscript;
        }

        void Update()
        {
            if (_voice == null) return;
            ApplySafeArea();
            UpdateState();
            UpdateCaptions();
        }

        /// <summary>ノッチ・ホームインジケーターを避ける（Screen.safeArea をパネルの座標に直して余白にする）</summary>
        void ApplySafeArea()
        {
            var root = document.rootVisualElement;
            var size = new Vector2(root.layout.width, root.layout.height);
            var area = Screen.safeArea;
            if (float.IsNaN(size.x) || size.x <= 0 || Screen.width <= 0) return;
            if (area == _safeArea && size == _panelSize) return;
            _safeArea = area;
            _panelSize = size;

            float sx = size.x / Screen.width, sy = size.y / Screen.height;
            float left = area.xMin * sx, right = (Screen.width - area.xMax) * sx;
            float top = (Screen.height - area.yMax) * sy, bottom = area.yMin * sy;
            _safe.style.paddingLeft = left;
            _safe.style.paddingRight = right;
            _safe.style.paddingTop = top;
            _safe.style.paddingBottom = bottom;
            _sheet.style.paddingBottom = 20 + bottom;
        }

        void UpdateState()
        {
            string cls, text;
            if (!_voice.InSession)
            {
                bool offline = Time.realtimeSinceStartup - _offlineSince > OfflineAfterSeconds;
                cls = offline ? "state-offline" : "state-connecting";
                text = offline ? "つながりません・再接続しています" : "接続中";
            }
            else
            {
                _offlineSince = Time.realtimeSinceStartup;
                switch (_voice.State)
                {
                    case CompanionState.Listening: cls = "state-listening"; text = "聞いています"; break;
                    case CompanionState.Thinking: cls = "state-thinking"; text = "考えています"; break;
                    case CompanionState.Speaking: cls = "state-speaking"; text = "話しています"; break;
                    default: cls = "state-idle"; text = "話しかけてください"; break;
                }
            }
            if (cls == _stateClass) return;
            if (_stateClass != null) _pill.RemoveFromClassList(_stateClass);
            _pill.AddToClassList(cls);
            _stateClass = cls;
            _stateLabel.text = text;

            if (cls == "state-listening") _pulse.Resume();
            else
            {
                _pulse.Pause();
                _dot.RemoveFromClassList("is-pulse");
            }
        }

        void OnTranscript(string role, string text, bool final)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (role == "user")
            {
                SetCaption(_userCaption, text);
                SetCaption(_replyCaption, ""); // 新しい発話: 前の返事は消す
            }
            else
            {
                SetCaption(_replyCaption, text);
            }
            ShowCaptions(true);
            _hideCaptionsAt = -1;
        }

        /// <summary>会話が止んでしばらくしたら字幕を消す</summary>
        void UpdateCaptions()
        {
            if (!_captionsShown) return;
            bool quiet = !_voice.InSession || _voice.State == CompanionState.Idle;
            if (!quiet)
            {
                _hideCaptionsAt = -1;
                return;
            }
            if (_hideCaptionsAt < 0) _hideCaptionsAt = Time.realtimeSinceStartup + CaptionHoldSeconds;
            else if (Time.realtimeSinceStartup >= _hideCaptionsAt) ShowCaptions(false);
        }

        void ShowCaptions(bool show)
        {
            _captionsShown = show;
            _captions.EnableInClassList("is-hidden", !show);
        }

        static void SetCaption(Label label, string text)
        {
            label.text = text ?? "";
            label.EnableInClassList("is-empty", string.IsNullOrEmpty(text));
        }
    }
}
