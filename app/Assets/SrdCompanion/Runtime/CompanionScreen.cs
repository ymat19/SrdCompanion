using System.Collections.Generic;
using System.Linq;
using ChatdollKit;
using ChatdollKit.Dialog;
using Unity.AppUI.UI;
using UnityEngine;
using UnityEngine.UIElements;
using Text = Unity.AppUI.UI.Text;

namespace SrdCompanion
{
    // iPad と iPhone の画面（1 つめのディスプレイ）。型は製品の画面 2 つに決め、どの部分が、どの画像
    // （ui-survey/products/ の画像）のどの要素に当たるかを、組み立ての各所に書く。
    //
    // アバターが端末の画面にいるとき（ELF-MN1 につないでいない）: 通話の画面の型（replika-2、characterai-2）。
    //   アバターを画面いっぱいに描き、UI をその上に重ねる。顔の上には何も置かず、字幕・状態・操作を下にまとめる。
    //   アバターの後ろは、App UI のテーマの背景色のまま（characterai-2 の、人物の後ろが無地に近い暗い色の型）。
    // ELF-MN1 につないでいるとき（アバターは ELF-MN1 だけに出す）: ChatGPT の音声会話の画面の型（chatgpt-1、chatgpt-ipad-1）。
    //   会話の一覧と、下の中央の状態と、操作の列。
    //
    // 部品は Unity 公式の App UI の出来合いのコンポーネント（Text、Heading、FloatingActionButton、Icon、Tray、Dialog）
    // と既定のテーマのまま使う。App UI 2.3.3 には会話の吹き出しのコンポーネントが無い（会話の部品は ThreadMessage
    // だけで、これは名前と本文を並べるコメント欄の行で、吹き出しではない）。吹き出しは VisualElement に Text を
    // 載せ、色、余白、角丸、文字の大きさは App UI のテーマのトークンだけで決める（UI/CompanionScreen.uss）。
    public sealed class CompanionScreen : MonoBehaviour
    {
        // 確認用の値を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;
        // 字幕の吹き出しの幅の上限。Apple の公式のサンプル FoundationModelsCoffeeGame の DialogBoxView が、
        // キャラクターの描画の上に出す会話の欄に使う .frame(maxWidth: 350) と同じ値。
        const float BubbleMaxWidth = 350f;

        [SerializeField] UIDocument document;
        [SerializeField] Camera screenCamera;
        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] string avatarDisplayName;
        [SerializeField] string buildInfo;

        public CompanionState State { get; } = new();

        Panel panel;
        VisualElement safeArea;
        Image avatarView;
        Text subtitle;
        VisualElement captions;
        ScrollView conversation;
        Text status;
        Rect appliedSafeArea;
        float nextSummaryAt;
        bool displayConnected;
        string hearingText = "";

        void Start()
        {
            Build();
            State.SetDiagnostic("ビルド", buildInfo);
            State.Changed += Render;
            listener.NativeEventReceived += Receive;
            // AIAvatar は自分の Awake で、エラーのときに声と表情を返す既定の処理を入れる。それを残したまま、ここでも受ける。
            var dialog = aiAvatar.DialogProcessor;
            var previous = dialog.OnErrorAsync;
            dialog.OnErrorAsync = async (text, payloads, ex, token) =>
            {
                State.RaiseError("返事を受け取れませんでした。通信の状態を確認して、もう一度話しかけてください。", $"POST /chat: {ex.Message}");
                if (previous != null) await previous(text, payloads, ex, token);
            };
            Render();
        }

        void OnDestroy()
        {
            listener.NativeEventReceived -= Receive;
        }

        void Update()
        {
            State.SetPhase(PhaseOf(aiAvatar.DialogProcessor.Status));
            ApplySafeArea();
            if (Time.realtimeSinceStartup >= nextSummaryAt)
            {
                nextSummaryAt = Time.realtimeSinceStartup + SummaryInterval;
                Debug.Log("[SpeechAnalyzer] summary: " + string.Join("  ", State.Diagnostics.Select(d => $"{d.Key} {d.Value}")));
            }
        }

        CompanionState.Phase PhaseOf(DialogProcessor.DialogStatus status)
        {
            switch (status)
            {
                case DialogProcessor.DialogStatus.Initializing:
                case DialogProcessor.DialogStatus.Routing:
                case DialogProcessor.DialogStatus.Processing:
                    return CompanionState.Phase.Thinking;
                case DialogProcessor.DialogStatus.Responding:
                case DialogProcessor.DialogStatus.Finalizing:
                    return CompanionState.Phase.Speaking;
                default:
                    return listener.IsRecording && State.Diagnostics.ContainsKey("マイク")
                        ? CompanionState.Phase.Listening
                        : CompanionState.Phase.Starting;
            }
        }

        // ChatdollKit の吹き出し（ScreenMessageWindow）から受ける。
        public void ShowUserMessage(string text)
        {
            hearingText = "";
            State.AddUserMessage(text);
        }

        public void ShowAvatarSentence(string text)
        {
            State.AddAvatarSentence(text);
        }

        public void ShowLoadError(string text)
        {
            State.RaiseError("アバターを読み込めませんでした。アプリを開き直してください。", $"VRM: {text}");
        }

        void Receive(SrdSpeechEvent e)
        {
            switch (e.kind)
            {
                case "permission":
                    State.SetDiagnostic("マイクの許可", e.text);
                    break;
                case "model":
                    State.SetDiagnostic("認識モデル", e.text);
                    break;
                case "session":
                    State.SetDiagnostic("音声のセッション", e.text);
                    break;
                case "format":
                    State.SetDiagnostic("形式", e.text);
                    break;
                case "engine":
                    State.SetDiagnostic("エンジン", e.text);
                    break;
                case "listening":
                    State.SetDiagnostic("マイク", $"{(e.listening ? "聞いている" : "止めている")}（{e.text}）");
                    // 返答の間は Swift が結果を送らないので、止める前の途中経過を残さない。
                    if (!e.listening) SetHearing("");
                    break;
                case "level":
                    State.SetDiagnostic("音量", $"{e.levelDb:F0} dB  エンジン {(e.engineRunning ? "running" : "stopped")}");
                    break;
                case "partial":
                    SetHearing(e.text);
                    break;
                case "final":
                    SetHearing("");
                    break;
                case "error":
                    State.RaiseError("声を聞き取れませんでした。もう一度話しかけてください。", $"SpeechAnalyzer: {e.text}");
                    break;
            }
        }

        public void SetHearing(string text)
        {
            if (hearingText == text) return;
            hearingText = text;
            Render();
        }

        void Build()
        {
            // モバイル向けの App UI の公式のサンプル（Navigation）と同じく、大きさのコンテキストを large にする。
            panel = new Panel { scale = "large" };
            panel.style.width = Length.Percent(100);
            panel.style.height = Length.Percent(100);
            document.rootVisualElement.Add(panel);

            // アバターは、カメラが描く RenderTexture を、Panel いっぱいの Image に出す（replika-2 の、人物が画面いっぱいの型）。
            // カメラの背景は透かし、後ろに App UI の Panel の背景色を見せる。
            avatarView = new Image();
            avatarView.style.position = Position.Absolute;
            avatarView.style.left = 0;
            avatarView.style.top = 0;
            avatarView.style.right = 0;
            avatarView.style.bottom = 0;
            avatarView.RegisterCallback<GeometryChangedEvent>(_ => ResizeAvatarTexture());
            panel.Add(avatarView);

            safeArea = new VisualElement();
            safeArea.style.flexGrow = 1;
            panel.Add(safeArea);

            // 上の中央に、キャラクターの名前（characterai-2 の上の中央の「(character.ai)」）。ELF-MN1 につないでいる
            // 間は、その下に表示先を出す（chatgpt-1 の型の画面の見出し）。
            // アバターの上でも読めるよう、下地のある札に載せる（replika-1 の、名前「Aurora」を下地のある丸い札に載せる形）。
            var header = new VisualElement();
            header.AddToClassList("companion-plate");
            header.style.alignSelf = Align.Center;
            header.style.flexShrink = 0;
            header.Add(new Heading(avatarDisplayName) { size = HeadingSize.S });
            subtitle = new Text("ELF-MN1 に表示しています") { size = TextSize.S };
            header.Add(subtitle);
            safeArea.Add(header);

            // アバターがいるとき: 顔の上を空け、字幕を下に寄せる（replika-2 の、体の下の方の字幕）。
            captions = new VisualElement();
            captions.style.flexGrow = 1;
            captions.style.justifyContent = Justify.FlexEnd;
            captions.AddToClassList("companion-messages");
            safeArea.Add(captions);

            // ELF-MN1 につないでいるとき: 会話の一覧（chatgpt-1 の、利用者が右、相手が左の一覧）。新しいものを下にする。
            conversation = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            conversation.style.flexGrow = 1;
            conversation.contentContainer.AddToClassList("companion-messages");
            // iPad では、一覧を画面の幅いっぱいに広げず、中央の列に収める（chatgpt-ipad-1 の、幅を抑えた会話の列）。
            // 列の幅の上限は、吹き出しの上限を 2 本並べた幅。
            conversation.contentContainer.style.maxWidth = BubbleMaxWidth * 2;
            conversation.contentContainer.style.width = Length.Percent(100);
            conversation.contentContainer.style.alignSelf = Align.Center;
            safeArea.Add(conversation);

            // 最下段に、ボタンと状態の列。characterai-2 の最下段（左に「Mute」、中央に声の状態、右に「End」の丸いボタン）
            // と同じく、状態を 2 つの丸いボタンの間の中央に置く。ボタンは App UI の丸い FloatingActionButton。
            // アイコンは App UI の既定のテーマに入っているもの（Icons - Minimal.uss）から選ぶ。
            var actions = new VisualElement();
            actions.style.flexDirection = FlexDirection.Row;
            actions.style.justifyContent = Justify.Center;
            actions.style.alignItems = Align.Center;
            actions.style.flexShrink = 0;
            actions.Add(Action("list", "これまでの会話", OpenHistory));
            var statusPlate = new VisualElement();
            statusPlate.AddToClassList("companion-plate");
            status = new Text { size = TextSize.L };
            statusPlate.Add(status);
            actions.Add(statusPlate);
            actions.Add(Action("info", "確認用", OpenDiagnostics));
            safeArea.Add(actions);
        }

        static FloatingActionButton Action(string icon, string label, System.Action clicked)
        {
            var button = new FloatingActionButton(clicked) { size = Size.L, tooltip = label };
            button.AddToClassList("companion-action");
            button.Add(new Icon { iconName = icon });
            return button;
        }

        // ELF-MN1 につないでいる間は、アバターは ELF-MN1 だけに出すので、画面は会話の一覧の型にする
        // （SrdDisplaySwitch.ConnectionChanged から受ける）。
        public void OnDisplayConnectionChanged(bool connected)
        {
            displayConnected = connected;
            Render();
        }

        void Render()
        {
            if (panel == null) return;
            status.text = State.Current switch
            {
                CompanionState.Phase.Listening => "聞いています…",
                CompanionState.Phase.Thinking => "考えています…",
                CompanionState.Phase.Speaking => "話しています…",
                _ => "準備しています…",
            };
            avatarView.style.display = displayConnected ? DisplayStyle.None : DisplayStyle.Flex;
            subtitle.style.display = displayConnected ? DisplayStyle.Flex : DisplayStyle.None;
            captions.style.display = displayConnected ? DisplayStyle.None : DisplayStyle.Flex;
            conversation.style.display = displayConnected ? DisplayStyle.Flex : DisplayStyle.None;

            var rows = State.Conversation.Select(m => (isUser: m.Speaker == CompanionState.Speaker.User, text: m.Text)).ToList();
            if (!string.IsNullOrEmpty(hearingText)) rows.Add((true, hearingText));
            var thinking = State.Current == CompanionState.Phase.Thinking;

            if (displayConnected)
            {
                Fill(conversation.contentContainer, rows, thinking);
                if (conversation.contentContainer.childCount > 0)
                    conversation.schedule.Execute(() => conversation.ScrollTo(conversation.contentContainer[conversation.contentContainer.childCount - 1]));
            }
            else
            {
                // 字幕は、いまのやりとりだけ（多くて 2 本。考えている間は利用者の発言と入力中の 1 本）。
                Fill(captions, rows.Skip(System.Math.Max(0, rows.Count - (thinking ? 1 : 2))).ToList(), thinking);
            }
        }

        void Fill(VisualElement container, List<(bool isUser, string text)> rows, bool thinking)
        {
            container.Clear();
            foreach (var (isUser, text) in rows) container.Add(Bubble(text, isUser ? "user" : null, isUser));
            if (thinking) container.Add(Bubble("…", null, false));
            if (State.ErrorMessage != null) container.Add(Bubble(State.ErrorMessage, "error", false));
        }

        // 吹き出し 1 本（見た目は UI/CompanionScreen.uss の companion-bubble とその変種 --user、--error）。
        // 並べ方は replika-1 の、相手が左、利用者が右。
        static VisualElement Bubble(string text, string variant, bool isUser)
        {
            var bubble = new VisualElement();
            bubble.AddToClassList("companion-bubble");
            if (variant != null) bubble.AddToClassList("companion-bubble--" + variant);
            bubble.style.alignSelf = isUser ? Align.FlexEnd : Align.FlexStart;
            bubble.style.maxWidth = BubbleMaxWidth;
            var message = new Text(text) { size = TextSize.L };
            message.AddToClassList("companion-bubble__text");
            bubble.Add(message);
            return bubble;
        }

        // アバターの領域の大きさに合わせて、カメラが描く RenderTexture を作り直す。CameraFraming はカメラの縦の画角で
        // 構図を決めるので、縦横の比が変わっても、頭の上から腰の下までが収まる。
        void ResizeAvatarTexture()
        {
            var size = avatarView.contentRect.size * avatarView.scaledPixelsPerPoint;
            var width = Mathf.RoundToInt(size.x);
            var height = Mathf.RoundToInt(size.y);
            if (width <= 0 || height <= 0) return;
            var current = screenCamera.targetTexture;
            if (current != null && current.width == width && current.height == height) return;
            screenCamera.targetTexture = null;
            if (current != null) current.Release();
            var texture = new RenderTexture(width, height, 24);
            screenCamera.targetTexture = texture;
            avatarView.image = texture;
        }

        void OpenHistory()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            foreach (var m in State.Conversation)
                list.Add(Bubble(m.Text, m.Speaker == CompanionState.Speaker.User ? "informative" : null, m.Speaker == CompanionState.Speaker.User));
            Tray.Build(panel, list).Show();
        }

        void OpenDiagnostics()
        {
            var dialog = new Dialog { title = "確認用", dismissable = true };
            foreach (var (name, value) in State.Diagnostics)
            {
                dialog.Add(new Text($"{name}: {value}"));
            }
            if (State.LastError != null) dialog.Add(new Text($"最後の失敗: {State.LastError}"));
            Modal.Build(panel, dialog).SetOutsideClickDismiss(true).Show();
        }

        // App UI にも UI Toolkit にもセーフエリアの部品が無いので、OS が返す Screen.safeArea を、パネルの座標に
        // 直して余白にする（Unity の Screen.safeArea の文書のとおり、UI Toolkit では上下を反転する）。
        void ApplySafeArea()
        {
            var area = Screen.safeArea;
            if (area == appliedSafeArea || safeArea.panel == null) return;
            appliedSafeArea = area;
            var topLeft = RuntimePanelUtils.ScreenToPanel(safeArea.panel, new Vector2(area.xMin, Screen.height - area.yMax));
            var bottomRight = RuntimePanelUtils.ScreenToPanel(safeArea.panel, new Vector2(area.xMax, Screen.height - area.yMin));
            var full = RuntimePanelUtils.ScreenToPanel(safeArea.panel, new Vector2(Screen.width, Screen.height));
            safeArea.style.paddingLeft = topLeft.x;
            safeArea.style.paddingTop = topLeft.y;
            safeArea.style.paddingRight = full.x - bottomRight.x;
            safeArea.style.paddingBottom = full.y - bottomRight.y;
        }
    }
}
