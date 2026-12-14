using System.Linq;
using ChatdollKit;
using ChatdollKit.Dialog;
using Unity.AppUI.Core;
using Unity.AppUI.UI;
using UnityEngine;
using UnityEngine.UIElements;
using Text = Unity.AppUI.UI.Text;

namespace SrdCompanion
{
    // iPad と iPhone の画面（1 つめのディスプレイ）に、上にアバター、下に会話、上端の AppBar に状態を出し、失敗は
    // Toast で出す。見た目は Unity 公式の App UI の出来合いのコンポーネントと既定のテーマのまま使い、色、余白、
    // 大きさをこちらで決めない。確認用の値は、ふだんは出さず、AppBar のボタンで開く Modal に置く。
    // App UI には、背景を持って画面の下に常に出しておくパネルの部品が無い。文字をアバターの上に重ねないよう、
    // アバターはカメラの映像を RenderTexture に描いて UI Toolkit の Image に出し、Panel の既定の背景の上に並べる。
    public sealed class CompanionScreen : MonoBehaviour
    {
        // 確認用の値を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;

        [SerializeField] UIDocument document;
        [SerializeField] Camera screenCamera;
        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] string avatarDisplayName;
        [SerializeField] string buildInfo;

        public CompanionState State { get; } = new();

        Panel panel;
        VisualElement safeArea;
        AppBar appBar;
        Image avatarView;
        ScrollView conversation;
        ThreadMessage hearingMessage;
        Rect appliedSafeArea;
        float nextSummaryAt;

        void Start()
        {
            Build();
            State.SetDiagnostic("ビルド", buildInfo);
            State.Changed += Render;
            State.ErrorRaised += ShowError;
            listener.NativeEventReceived += Receive;
            // AIAvatar は自分の Awake で、エラーのときに声と表情を返す既定の処理を入れる。それを残したまま、ここでも受ける。
            var dialog = aiAvatar.DialogProcessor;
            var previous = dialog.OnErrorAsync;
            dialog.OnErrorAsync = async (text, payloads, ex, token) =>
            {
                State.RaiseError("返事を受け取れませんでした", $"POST /chat: {ex.Message}");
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
            State.RaiseError("アバターを読み込めませんでした", $"VRM: {text}");
        }

        string hearingText = "";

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
                    State.RaiseError("音声認識でエラーが起きました", $"SpeechAnalyzer: {e.text}");
                    break;
            }
        }

        void SetHearing(string text)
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

            safeArea = new VisualElement();
            safeArea.style.flexGrow = 1;
            panel.Add(safeArea);

            appBar = new AppBar();
            appBar.AddAction(new ActionButton(OpenDiagnostics) { icon = "info", label = "確認用" });
            safeArea.Add(appBar);

            // アバターと会話の領域は、中身の量によらず同じ割合で分ける（flex-basis を 0 にしないと、会話が増えるたびに
            // アバターの領域が縮み、構図が変わった）。
            avatarView = new Image();
            avatarView.style.flexGrow = 1;
            avatarView.style.flexBasis = 0;
            avatarView.RegisterCallback<GeometryChangedEvent>(_ => ResizeAvatarTexture());
            safeArea.Add(avatarView);

            // 会話は縦にだけ流す。横のスクロールバーは、中身の幅がわずかに欄を超えると出て、画面の下に帯が残った。
            conversation = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            conversation.style.flexGrow = 1;
            conversation.style.flexBasis = 0;
            safeArea.Add(conversation);
            hearingMessage = new ThreadMessage { authorName = "あなた" };
        }

        // ELF-MN1 につないでいる間は、アバターは ELF-MN1 だけに出すので、端末の画面のアバターの領域を畳み、会話が
        // AppBar の下の全体を使う（SrdDisplaySwitch.ConnectionChanged から受ける）。
        public void OnDisplayConnectionChanged(bool connected)
        {
            avatarView.style.display = connected ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // アバターの領域の大きさに合わせて、カメラが描く RenderTexture を作り直す。CameraFraming はカメラの縦の画角で
        // 構図を決めるので、領域の縦横の比が変わっても、頭の上から腰までが収まる。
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

        void Render()
        {
            if (panel == null) return;
            appBar.title = State.Current switch
            {
                CompanionState.Phase.Listening => "聞いています",
                CompanionState.Phase.Thinking => "考えています",
                CompanionState.Phase.Speaking => "話しています",
                _ => "準備しています",
            };

            var messages = conversation.Query<ThreadMessage>().ToList();
            messages.Remove(hearingMessage);
            for (var i = 0; i < State.Conversation.Count; i++)
            {
                var message = State.Conversation[i];
                if (i >= messages.Count)
                {
                    messages.Add(new ThreadMessage());
                    conversation.Insert(i, messages[i]);
                }
                messages[i].authorName = message.Speaker == CompanionState.Speaker.User ? "あなた" : avatarDisplayName;
                messages[i].message = message.Text;
            }
            // 認識の途中の文字は、会話の最後に、利用者の発言として書き換え続ける（App UI の ThreadMessage には
            // 入力中を表す状態が無い。Sending と Draft は本文を隠す）。
            if (string.IsNullOrEmpty(hearingText))
            {
                hearingMessage.RemoveFromHierarchy();
            }
            else
            {
                hearingMessage.message = hearingText;
                if (hearingMessage.parent == null) conversation.Add(hearingMessage);
            }
            var last = string.IsNullOrEmpty(hearingText) ? (messages.Count > 0 ? messages[^1] : null) : hearingMessage;
            if (last != null) conversation.ScrollTo(last);
        }

        void ShowError(string text)
        {
            Debug.LogWarning($"[CompanionScreen] 画面に出した失敗: {text}");
            Toast.Build(panel, text, NotificationDuration.Long).SetStyle(NotificationStyle.Negative).Show();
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
