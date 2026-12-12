// 画面の表示（UI Toolkit）。文字の看板は置かず、アイコンと吹き出しで伝える。
// ・マイク（左下）: 声を拾っている大きさを 3 本の棒で常に出す。色で状態（待ち・拾っている・つながっていない）
// ・利用者の吹き出し（右下）: 端末の音声認識の途中経過をすぐ薄く出し、確定したら濃くする（バックエンドの返事を待たない）
// ・イメリスの吹き出し: 端末の画面にキャラがいるときは頭の横、ELF-MN1 に出しているときは左上。考えている間は「…」が動き、返事が来たら文字にする
// 見た目は Assets/UI の UXML・USS が持つ。UIDocument と Panel Settings アセットは BuildIOS がシーンに置く。
// 話した内容・返事はログに出さない。
using UnityEngine;
using UnityEngine.UIElements;

namespace SrdCompanion
{
    [RequireComponent(typeof(CompanionApp))]
    public class CompanionHud : MonoBehaviour
    {
        // 会話が止んでから吹き出しを消すまで
        const float BubbleHoldSeconds = 8f;
        // つながらない状態がこれだけ続いたらマイクを「つながっていない」にする（それまでは接続中）
        const float OfflineAfterSeconds = 8f;
        // これより大きい入力なら「声を拾っている」色にする（SrdcVoice の 0..1 の値）
        const float HearingLevel = 0.12f;

        [Tooltip("画面の表示（BuildIOS が設定する）")]
        public UIDocument document;

        [Tooltip("アバターのクレジット（BuildIOS がアバター設定か VRM のメタから設定する）。クレジットの先頭に出す")]
        public string avatarCredit;

        CompanionApp _app;
        VoiceSession _voice;

        VisualElement _safe, _mic, _userBubble, _replyBubble, _thinking, _credits, _sheet;
        VisualElement[] _bars, _dots;
        Label _userText, _replyText;
        Transform _head;

        string _micClass;
        Rect _safeArea;
        Vector2 _panelSize;
        float _offlineSince, _level, _hideAt = -1;
        int _dotIndex;
        bool _interimNoted;
        readonly System.Collections.Generic.Dictionary<string, float> _shownSince = new System.Collections.Generic.Dictionary<string, float>();

        /// <summary>e2e 用: 吹き出しが見えているか（文字が入っていて、隠しておらず、画面に置かれている）と、その文字</summary>
        public bool UserBubbleShown => Shown(_userBubble, _userText);
        public bool ReplyBubbleShown => Shown(_replyBubble, _replyText);
        public bool ThinkingShown => _replyBubble != null && !_replyBubble.ClassListContains("is-hidden") && !_thinking.ClassListContains("is-hidden") && OnPanel(_replyBubble);
        public string UserBubbleText => _userText?.text ?? "";
        public string ReplyText => _replyText?.text ?? "";
        public string MicState => _micClass ?? "";

        // UIDocument は OnEnable で UI を作るので、出そろった Start で組み立てる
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

            var root = document.rootVisualElement;
            _safe = root.Q("safe");
            _mic = root.Q("mic");
            _bars = new[] { root.Q("mic-bar-0"), root.Q("mic-bar-1"), root.Q("mic-bar-2") };
            _userBubble = root.Q("user-bubble");
            _userText = root.Q<Label>("user-text");
            _replyBubble = root.Q("reply-bubble");
            _replyText = root.Q<Label>("reply-text");
            _thinking = root.Q("thinking");
            _dots = _thinking.Query(className: "thinking__dot").ToList().ToArray();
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

            // 考え中の点を順に跳ねさせる（表示中だけ意味がある。止めても安い処理なので回しっぱなし）
            _thinking.schedule.Execute(StepDots).Every(220);
            SetReply(null, false);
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
            ApplySafeArea();
            UpdateMic();
            PlaceReplyBubble();
            HideWhenQuiet();
            ReportLayout("user", _userBubble, _userText);
            ReportLayout("reply", _replyBubble, _replyText);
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

        /// <summary>マイクの色と入力の棒。棒は声の大きさにすぐ追い、ゆっくり下がる</summary>
        void UpdateMic()
        {
            float input = _voice.InSession ? Mathf.Clamp01(_voice.InputLevel) : 0f;
            _level = input > _level ? input : Mathf.MoveTowards(_level, input, Time.unscaledDeltaTime * 2.5f);

            string cls;
            if (!_voice.InSession)
            {
                bool offline = Time.realtimeSinceStartup - _offlineSince > OfflineAfterSeconds;
                cls = offline ? "mic--offline" : "mic--connecting";
            }
            else
            {
                _offlineSince = Time.realtimeSinceStartup;
                cls = _voice.State == CompanionState.Listening || _level > HearingLevel ? "mic--hearing" : "mic--idle";
            }
            if (cls != _micClass)
            {
                if (_micClass != null) _mic.RemoveFromClassList(_micClass);
                _mic.AddToClassList(cls);
                _micClass = cls;
            }

            // 真ん中の棒が一番よく動く。無音でも点は残す
            for (int i = 0; i < _bars.Length; i++)
            {
                float gain = i == 1 ? 1f : 0.65f;
                _bars[i].style.height = 4f + 24f * Mathf.Clamp01(_level * gain);
            }
        }

        void OnUserTranscript(string text, bool final)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // 途中経過は発話ごとに最初の 1 回だけ残す（ブレッドクラムは 100 件までなので、途中経過で埋めない）
            if (final || !_interimNoted) HudDiagnostics.Transcript(final ? "user_final" : "user_interim", text.Length);
            _interimNoted = !final;
            _userText.text = text;
            _userBubble.EnableInClassList("is-interim", !final);
            _userBubble.RemoveFromClassList("is-hidden");
            // 新しい発話: 前の返事の吹き出しはしまう
            SetReply(null, false);
            _hideAt = -1;
        }

        void OnStateChanged(CompanionState state)
        {
            if (state == CompanionState.Thinking) SetReply(null, true);
            _hideAt = -1;
        }

        void OnTranscript(string role, string text, bool final)
        {
            // 利用者の側は端末の認識（UserTranscript）をそのまま出す。ここはイメリスの返事だけ
            if (role == "user" || string.IsNullOrWhiteSpace(text)) return;
            HudDiagnostics.Transcript(final ? "reply_final" : "reply_partial", text.Length);
            SetReply(text, false);
            _hideAt = -1;
        }

        void SetReply(string text, bool thinking)
        {
            bool hasText = !string.IsNullOrEmpty(text);
            _replyText.text = text ?? "";
            _replyText.EnableInClassList("is-empty", !hasText);
            _thinking.EnableInClassList("is-hidden", !thinking || hasText);
            _replyBubble.EnableInClassList("is-hidden", !thinking && !hasText);
        }

        void StepDots()
        {
            for (int i = 0; i < _dots.Length; i++) _dots[i].EnableInClassList("is-up", i == _dotIndex);
            _dotIndex = (_dotIndex + 1) % (_dots.Length + 1); // 1 拍休む
        }

        /// <summary>
        /// 端末の画面にキャラを出しているときは、頭の右横に吹き出しを置く（頭の位置をパネルの座標に直す）。
        /// ELF-MN1 に出しているときは端末の画面にキャラがいないので、左上の決まった位置に置く。
        /// </summary>
        void PlaceReplyBubble()
        {
            var root = document.rootVisualElement;
            var panelSize = new Vector2(root.layout.width, root.layout.height);
            if (float.IsNaN(panelSize.x) || panelSize.x <= 0) return;
            var safe = _safe.resolvedStyle;
            float minX = safe.paddingLeft + 12f, minY = safe.paddingTop + 56f;

            var mode = _app.displayMode;
            var cam = mode != null ? mode.phoneCamera : null;
            if (mode == null || mode.Mode != DisplayMode.Phone || cam == null || _head == null || root.panel == null)
            {
                _replyBubble.style.left = minX;
                _replyBubble.style.top = minY;
                return;
            }

            var screen = cam.WorldToScreenPoint(_head.position);
            if (screen.z <= 0) return;
            // Unity の画面座標は左下が原点、パネルは左上が原点
            var p = RuntimePanelUtils.ScreenToPanel(root.panel, new Vector2(screen.x, Screen.height - screen.y));
            float w = _replyBubble.resolvedStyle.width, h = _replyBubble.resolvedStyle.height;
            if (float.IsNaN(w)) w = 0;
            if (float.IsNaN(h)) h = 0;
            float maxX = panelSize.x - safe.paddingRight - 12f - w;
            float maxY = panelSize.y * 0.5f - h;
            // 顔にかからないよう、頭の中心から右へずらし、少し上に
            _replyBubble.style.left = Mathf.Clamp(p.x + panelSize.x * 0.12f, minX, Mathf.Max(minX, maxX));
            _replyBubble.style.top = Mathf.Clamp(p.y - h * 0.5f - 24f, minY, Mathf.Max(minY, maxY));
        }

        /// <summary>会話が止んでしばらくしたら吹き出しを両方しまう</summary>
        void HideWhenQuiet()
        {
            bool quiet = !_voice.InSession || _voice.State == CompanionState.Idle;
            bool anyShown = !_userBubble.ClassListContains("is-hidden") || !_replyBubble.ClassListContains("is-hidden");
            if (!quiet || !anyShown)
            {
                _hideAt = -1;
                return;
            }
            if (_hideAt < 0) _hideAt = Time.realtimeSinceStartup + BubbleHoldSeconds;
            else if (Time.realtimeSinceStartup >= _hideAt)
            {
                _userBubble.AddToClassList("is-hidden");
                SetReply(null, false);
            }
        }

        /// <summary>吹き出しに文字が入って配置が決まったら、その配置を診断に残す（HudDiagnostics が吹き出しごとに 1 回に絞る）</summary>
        void ReportLayout(string name, VisualElement bubble, Label text)
        {
            if (bubble.ClassListContains("is-hidden") || string.IsNullOrEmpty(text.text))
            {
                _shownSince.Remove(name);
                return;
            }
            // レイアウトは次のフレーム以降に決まる。0.5 秒たっても大きさが無いなら、それ自体が不具合なのでそのまま記録する
            if (!_shownSince.TryGetValue(name, out var since)) _shownSince[name] = since = Time.realtimeSinceStartup;
            var b = bubble.worldBound;
            bool laidOut = !float.IsNaN(b.width) && b.width > 0;
            if (!laidOut && Time.realtimeSinceStartup - since < 0.5f) return;
            var root = document.rootVisualElement.layout;
            var panelSettings = document.panelSettings;
            HudDiagnostics.BubbleLayout(name, bubble.panel != null && bubble.resolvedStyle.display != DisplayStyle.None && bubble.resolvedStyle.opacity > 0f,
                b, OnPanel(bubble), new Vector2(root.width, root.height),
                panelSettings != null ? panelSettings.targetDisplay : -1,
                _app.displayMode != null ? _app.displayMode.Mode.ToString() : "none");
        }

        /// <summary>e2e 用: 吹き出しの配置の中身（文字は含めず長さだけ）。見えない原因を CI のログで切り分ける</summary>
        public string LayoutDetail(bool reply)
        {
            var bubble = reply ? _replyBubble : _userBubble;
            var text = reply ? _replyText : _userText;
            if (bubble == null) return "not-started";
            var panel = bubble.panel;
            var rs = bubble.resolvedStyle;
            var ps = document.panelSettings;
            return $"panel={(panel != null ? "ok" : "null")} chars={text.text?.Length ?? 0} classes=[{string.Join(" ", bubble.GetClasses())}] " +
                   $"world={bubble.worldBound} layout={bubble.layout} display={rs.display} opacity={rs.opacity:0.00} " +
                   $"root={document.rootVisualElement.layout} tree={(panel != null ? panel.visualTree.layout.ToString() : "-")} " +
                   $"settings={(ps != null ? ps.name : "null")} target={(ps != null ? ps.targetDisplay : -1)} screen={Screen.width}x{Screen.height}";
        }

        static bool Shown(VisualElement bubble, Label text) =>
            bubble != null && !bubble.ClassListContains("is-hidden") && !string.IsNullOrEmpty(text.text) && OnPanel(bubble);

        // パネルに載り、大きさがあり、画面の内側にある
        static bool OnPanel(VisualElement e)
        {
            if (e.panel == null || e.resolvedStyle.display == DisplayStyle.None) return false;
            var b = e.worldBound;
            var root = e.panel.visualTree.layout;
            return b.width > 1 && b.height > 1 && !float.IsNaN(b.x) && b.xMin >= -1 && b.yMin >= -1 && b.xMax <= root.width + 1 && b.yMax <= root.height + 1;
        }
    }
}
