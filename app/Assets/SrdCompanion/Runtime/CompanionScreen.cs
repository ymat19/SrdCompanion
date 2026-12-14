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
    // iPad と iPhone の画面（1 つめのディスプレイ）に、会話、状態、失敗を出す。見た目は Unity 公式の App UI の
    // 出来合いのコンポーネントと既定のテーマのまま使い、色、余白、大きさをこちらで決めない。確認用の値は、
    // ふだんは出さず、ボタンで開く Modal に置く。
    public sealed class CompanionScreen : MonoBehaviour
    {
        // 確認用の値を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;

        [SerializeField] UIDocument document;
        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] string avatarDisplayName;
        [SerializeField] string buildInfo;

        public CompanionState State { get; } = new();

        Panel panel;
        VisualElement safeArea;
        Text phaseText;
        CircularProgress thinking;
        ScrollView conversation;
        Text hearing;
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
                State.RaiseError($"返答を受け取れなかった（POST /chat）: {ex.Message}");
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
            State.RaiseError($"アバターを読み込めなかった: {text}");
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
                    State.RaiseError(e.text);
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
            panel = new Panel { pickingMode = PickingMode.Ignore };
            // App UI のサンプル（UI Kit Transparent）と同じく、パネルの背景を透かして、後ろのアバターを見せる。
            panel.style.width = Length.Percent(100);
            panel.style.height = Length.Percent(100);
            panel.style.backgroundColor = new Color(0, 0, 0, 0);
            document.rootVisualElement.Add(panel);

            safeArea = new VisualElement { pickingMode = PickingMode.Ignore };
            safeArea.style.flexGrow = 1;
            safeArea.style.justifyContent = Justify.SpaceBetween;
            panel.Add(safeArea);

            var header = new VisualElement { pickingMode = PickingMode.Ignore };
            header.style.flexDirection = FlexDirection.Row;
            header.style.justifyContent = Justify.SpaceBetween;
            header.style.alignItems = Align.Center;
            var phase = new VisualElement { pickingMode = PickingMode.Ignore };
            phase.style.flexDirection = FlexDirection.Row;
            phase.style.alignItems = Align.Center;
            thinking = new CircularProgress();
            phaseText = new Text();
            phase.Add(thinking);
            phase.Add(phaseText);
            header.Add(phase);
            header.Add(new ActionButton(OpenDiagnostics) { icon = "info", label = "確認用" });
            safeArea.Add(header);

            var bottom = new VisualElement { pickingMode = PickingMode.Ignore };
            // 会話は縦にだけ流す。横のスクロールバーは、中身の幅がわずかに欄を超えると出て、画面の下に帯が残った。
            conversation = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            hearing = new Text();
            bottom.Add(conversation);
            bottom.Add(hearing);
            safeArea.Add(bottom);
        }

        void Render()
        {
            if (panel == null) return;
            phaseText.text = State.Current switch
            {
                CompanionState.Phase.Listening => "聞いている",
                CompanionState.Phase.Thinking => "考えている",
                CompanionState.Phase.Speaking => "話している",
                _ => "準備している",
            };
            thinking.style.display = State.Current == CompanionState.Phase.Thinking ? DisplayStyle.Flex : DisplayStyle.None;

            var messages = conversation.Query<ThreadMessage>().ToList();
            for (var i = 0; i < State.Conversation.Count; i++)
            {
                var message = State.Conversation[i];
                if (i >= messages.Count)
                {
                    messages.Add(new ThreadMessage());
                    conversation.Add(messages[i]);
                }
                messages[i].authorName = message.Speaker == CompanionState.Speaker.User ? "あなた" : avatarDisplayName;
                messages[i].message = message.Text;
            }
            if (messages.Count > 0) conversation.ScrollTo(messages[^1]);

            hearing.text = hearingText;
            hearing.style.display = string.IsNullOrEmpty(hearingText) ? DisplayStyle.None : DisplayStyle.Flex;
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
