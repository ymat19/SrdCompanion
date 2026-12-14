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
    // iPad と iPhone の画面（1 つめのディスプレイ）。外観はダークに固定する。型は製品の画面に決め、どの部分が、
    // どの画像（ui-survey/products/ の画像）のどの要素に当たるかを、組み立ての各所に書く。
    //
    // アバターが端末の画面にいるとき（ELF-MN1 につないでいない）: 通話の画面の型（replika-2、characterai-2）。
    //   アバターを画面いっぱいに描き、UI をその上に重ねる。顔の上には何も置かず、字幕・状態・操作を下にまとめる。
    // ELF-MN1 につないでいるとき（アバターは ELF-MN1 だけに出す）: ChatGPT の音声会話の画面の型（chatgpt-1、chatgpt-ipad-1）。
    //   会話の一覧と、下の中央の声の状態と、その左右の丸いボタン。
    //
    // 部品は Unity 公式の App UI の出来合いのコンポーネント（Text、Heading、FloatingActionButton、Avatar、Icon、
    // IconButton、Tray）を使う。App UI 2.3.3 には会話の吹き出しのコンポーネントが無い（会話の部品は ThreadMessage
    // だけで、これは名前と本文を並べるコメント欄の行で、吹き出しではない）。吹き出し・下の欄・見出しの見た目は
    // UI/CompanionScreen.uss に、合わせた製品の画面と一緒に書く。
    public sealed class CompanionScreen : MonoBehaviour
    {
        // 確認用の値を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;
        // 吹き出しの幅の上限（並べる欄の幅に対する割合）。replika-1 の吹き出しの最大の幅が、画面の幅の約 7〜8 割。
        const float BubbleMaxWidthRatio = 0.8f;
        // 吹き出し 1 本の幅の上限。Apple の公式のサンプル FoundationModelsCoffeeGame の DialogBoxView が、キャラクターの
        // 描画の上の会話の欄に使う .frame(maxWidth: 350) と同じ。iPad で画面の幅の約 3 分の 1 になり、replika-ipad-1 の
        // 吹き出しの最大の幅（画面の約 4 分の 1〜3 分の 1）に収まる。
        const float BubbleMaxWidth = 350f;
        // 接続中の一覧の段の幅の上限（吹き出し 2 本分）。
        const float ColumnMaxWidth = BubbleMaxWidth * 2;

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
        VisualElement scrim;
        VisualElement dock;
        Text subtitle;
        VisualElement historyButton;
        VisualElement captions;
        VisualElement listArea;
        ScrollView conversation;
        VisualElement listFade;
        Text status;
        Icon muteIcon;
        Text muteLabel;
        Rect appliedSafeArea;
        float nextSummaryAt;
        bool displayConnected;
        bool muted;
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
                    // DialogProcessor は、LLM のストリーミングを始めた時点（最初の文が届く前）で Responding にするので、
                    // Processing は 1 フレームにも満たない。利用者の発言のあと、アバターの文がまだ届いていない間は考え中にする。
                    var last = State.Conversation.Count > 0 ? State.Conversation[^1] : null;
                    return last != null && last.Speaker == CompanionState.Speaker.User
                        ? CompanionState.Phase.Thinking
                        : CompanionState.Phase.Speaking;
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
            // 外観はライトに固定する（パステル調の REALITY、IRIAM の配信の画面に合わせる）。
            panel = new Panel { scale = "large", theme = "light" };
            panel.style.width = Length.Percent(100);
            panel.style.height = Length.Percent(100);
            document.rootVisualElement.Add(panel);

            // アバターは、カメラが描く RenderTexture を、Panel いっぱいの Image に出す（replika-2 の、人物が画面いっぱいの型）。
            avatarView = new Image();
            avatarView.AddToClassList("companion-fill");
            avatarView.RegisterCallback<GeometryChangedEvent>(_ => ResizeAvatarTexture());
            panel.Add(avatarView);

            // 下の操作の欄の後ろに、下に向かって白くなる帯を敷く（reality-5 の下の欄の、白に近い半透明の帯）。
            scrim = new VisualElement();
            scrim.AddToClassList("companion-scrim");
            panel.Add(scrim);

            safeArea = new VisualElement();
            safeArea.style.flexGrow = 1;
            panel.Add(safeArea);

            // 上の中央に白い名前、右に「…」（その他）のボタン（characterai-2 の上の欄）。「…」から、これまでの会話を開く。
            var header = new VisualElement();
            header.AddToClassList("companion-header");
            var titles = new VisualElement();
            titles.AddToClassList("companion-header__titles");
            var name = new Heading(avatarDisplayName) { size = HeadingSize.M };
            name.AddToClassList("companion-header__name");
            titles.Add(name);
            subtitle = new Text("ELF-MN1 に表示しています") { size = TextSize.S };
            titles.Add(subtitle);
            header.Add(titles);
            IconButton history = null;
            history = new IconButton("dots-three", () => OpenMenu(history)) { quiet = true, tooltip = "その他" };
            history.AddToClassList("companion-header__action");
            historyButton = history;
            header.Add(history);
            safeArea.Add(header);

            // アバターがいるとき: 顔の上を空け、字幕を下に寄せる（replika-1 の、胸から下の吹き出しの帯）。
            captions = new VisualElement();
            captions.AddToClassList("companion-messages");
            captions.AddToClassList("companion-captions");
            // 字幕の欄は、吹き出し 2 本分の幅を上限にして中央に寄せる。iPad で、相手の吹き出しは人物の左、利用者の吹き出しは
            // 右に互い違いに並び、胸の中央の線の上に重ならない（replika-ipad-1）。iPhone では画面の幅のほうが狭いので変わらない。
            captions.style.maxWidth = ColumnMaxWidth;
            captions.style.width = Length.Percent(100);
            captions.style.alignSelf = Align.Center;
            captions.style.overflow = Overflow.Hidden;
            captions.RegisterCallback<GeometryChangedEvent>(_ => FitCaptions());
            safeArea.Add(captions);

            // ELF-MN1 につないでいるとき: 会話の一覧（chatgpt-1 の、相手は地の文字、利用者は右の青い吹き出し）。
            // iPad では本文の読みやすい幅の中央の段にする（chatgpt-ipad-1）。スクロールバーは出さない。
            conversation = new ScrollView(ScrollViewMode.Vertical)
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Hidden,
            };
            listArea = new VisualElement();
            listArea.AddToClassList("companion-conversation");
            conversation.style.flexGrow = 1;
            conversation.contentContainer.AddToClassList("companion-messages");
            conversation.contentContainer.AddToClassList("companion-conversation__column");
            conversation.contentContainer.style.maxWidth = ColumnMaxWidth;
            listArea.Add(conversation);
            // 一覧の上端は、見出しの下で地の色に溶かす（chatgpt-1 の上端。切れた吹き出しの断片を見せない）。
            listFade = new VisualElement();
            listFade.AddToClassList("companion-conversation__fade");
            listArea.Add(listFade);
            listArea.RegisterCallback<GeometryChangedEvent>(_ => PaintListFade());
            safeArea.Add(listArea);

            // 下の欄。characterai-2 の最下段と同じく、中央の上に状態の文字（「Listening...」）、中央に波形の付いた丸
            // （波形の付いた小さなアバター。chatgpt-1 の下の中央の声の球の位置）、左右に文字のラベル付きの丸いボタン
            // （「Mute」と、赤い「End」）。
            dock = new VisualElement();
            dock.AddToClassList("companion-dock");
            status = new Text { size = TextSize.XL };
            status.AddToClassList("companion-dock__status");
            dock.Add(status);
            var row = new VisualElement();
            row.AddToClassList("companion-dock__row");
            var mute = DockButton("microphone", "ミュート", ToggleMute, false);
            muteIcon = mute.Q<Icon>();
            muteLabel = mute.Q<Text>();
            row.Add(mute);
            // 中央は押すボタンにせず、白い波形の記号だけを置く（replika-2 の、下の中央の波形の記号）。
            var voice = new Icon { iconName = "waveform" };
            voice.AddToClassList("companion-dock__voice");
            row.Add(voice);
            row.Add(DockButton("x", "止める", () => aiAvatar.StopChat(), true));
            dock.Add(row);
            safeArea.Add(dock);
            dock.RegisterCallback<GeometryChangedEvent>(_ => PlaceScrim());
        }

        // 帯は、下の欄（状態の文字とボタン）の高さぶん上から不透明にし、その上の、下の欄の半分の高さで透明に消す。
        // 下の欄のすぐ上の人物の細部（服のボタン）は、フェードの途中に置くと閉じるボタンのように浮いて見えるので、
        // 不透明の所に入れ、フェードはそれより上の短い区間にとどめる。
        void PlaceScrim()
        {
            var solidTop = dock.worldBound.yMin - dock.worldBound.height;
            var fade = dock.worldBound.height / 2f;
            var top = solidTop - fade;
            scrim.style.top = top - panel.worldBound.yMin;
            var previous = scrim.style.backgroundImage.value.texture;
            scrim.style.backgroundImage = Whitening(fade / (panel.worldBound.yMax - top));
            if (previous != null) Destroy(previous);
        }

        // reality-5 の下の欄の帯は、下のアバターがほとんど見えない。UI Toolkit には後ろをぼかす手段がなく、レビュー
        // ui-gatep の 0.85 では服のボタンが薄い灰色の丸として透けるので、濃い部分は不透明にする。
        const float RealityBandAlpha = 1f;

        // 上端から fadeFraction の割合までは透明から RealityBandAlpha へ、その下は RealityBandAlpha の、白の縦の濃淡。
        static Texture2D Whitening(float fadeFraction)
        {
            const int steps = 64;
            var texture = new Texture2D(1, steps, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (var i = 0; i < steps; i++)
            {
                // Texture2D の y は下から数えるので、y = 0（下端）がいちばん濃い。
                texture.SetPixel(0, i, new Color(1f, 1f, 1f, RealityBandAlpha * Mathf.Clamp01((1f - i / (steps - 1f)) / fadeFraction)));
            }
            texture.Apply();
            return texture;
        }

        static VisualElement DockButton(string icon, string label, System.Action clicked, bool accent)
        {
            var column = new VisualElement();
            column.AddToClassList("companion-dock__action");
            var button = new FloatingActionButton(clicked) { size = Size.L };
            if (accent) button.AddToClassList("companion-dock__end");
            button.Add(new Icon { iconName = icon });
            column.Add(button);
            column.Add(new Text(label) { size = TextSize.M });
            return column;
        }

        // ミュートの間は、聞き取りを止め、ChatdollKit が返答のあとに聞き取りを戻しても戻さない（ISpeechListener.IsEnabled）。
        void ToggleMute()
        {
            muted = !muted;
            listener.IsEnabled = !muted;
            if (muted) listener.StopListening();
            else listener.StartListening();
            muteIcon.iconName = muted ? "microphone-slash" : "microphone";
            muteLabel.text = muted ? "ミュート中" : "ミュート";
            Render();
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
            // 考えている状態は、吹き出しの「…」ではなく、この状態の文字に一本化する（characterai-2 の「Listening...」の位置）。
            status.text = muted ? "ミュートしています" : State.Current switch
            {
                CompanionState.Phase.Listening => "聞いています…",
                CompanionState.Phase.Thinking => "考えています…",
                CompanionState.Phase.Speaking => "話しています…",
                _ => "準備しています…",
            };
            avatarView.style.display = displayConnected ? DisplayStyle.None : DisplayStyle.Flex;
            subtitle.style.display = displayConnected ? DisplayStyle.Flex : DisplayStyle.None;
            // つないでいる間は、画面そのものが会話の一覧なので、履歴を開くボタンは置かない。
            historyButton.style.visibility = displayConnected ? Visibility.Hidden : Visibility.Visible;
            captions.style.display = displayConnected ? DisplayStyle.None : DisplayStyle.Flex;
            listArea.style.display = displayConnected ? DisplayStyle.Flex : DisplayStyle.None;
            panel.EnableInClassList("companion--connected", displayConnected);
            // 接続中は Panel の地の色が変わるので、一覧の上端のフェードを、変わった後の地の色で塗り直す。
            panel.schedule.Execute(PaintListFade);

            var rows = State.Conversation.Select(m => (isUser: m.Speaker == CompanionState.Speaker.User, text: m.Text)).ToList();
            if (!string.IsNullOrEmpty(hearingText)) rows.Add((true, hearingText));

            if (displayConnected)
            {
                Fill(conversation.contentContainer, rows);
                if (conversation.contentContainer.childCount > 0)
                    conversation.schedule.Execute(() => conversation.ScrollTo(conversation.contentContainer[conversation.contentContainer.childCount - 1]));
            }
            else
            {
                // 字幕は、いまのやりとり（多くて 2 本と失敗の 1 本）。顎の線を越える分は FitCaptions が古いものから出さない。
                Fill(captions, rows.Skip(System.Math.Max(0, rows.Count - 2)).ToList());
            }
        }

        void Fill(VisualElement container, List<(bool isUser, string text)> rows)
        {
            container.Clear();
            foreach (var (isUser, text) in rows) container.Add(Bubble(text, isUser ? "user" : null, isUser));
            if (State.ErrorMessage != null) container.Add(Bubble(State.ErrorMessage, "error", false));
        }

        // 吹き出し 1 本（見た目は UI/CompanionScreen.uss の companion-bubble とその変種 --user、--error）。
        // 並べ方は replika-1 の、相手が左、利用者が右。
        static VisualElement Bubble(string text, string variant, bool isUser)
        {
            // 影は付けない。App UI の elevation の影は角丸に沿わず、明るい地の上で四角い帯に見える。
            var bubble = new ExVisualElement();
            bubble.AddToClassList("companion-bubble");
            if (variant != null) bubble.AddToClassList("companion-bubble--" + variant);
            bubble.style.alignSelf = isUser ? Align.FlexEnd : Align.FlexStart;
            // 文字の大きさは、製品の吹き出しの文字（replika-1、replika-ipad-1 で約 20pt）にいちばん近い App UI の大きさ。
            var message = new Text(text) { size = TextSize.XXL };
            message.AddToClassList("companion-bubble__text");
            message.RegisterCallback<GeometryChangedEvent>(_ => FitToText(message));
            bubble.Add(message);
            return bubble;
        }

        // UI Toolkit は、文字の幅を測った値（MeasureTextSize）を画素の格子に丸めて要素の幅にする。丸めた幅は、
        // 行を組むときに要る幅より最大 1 画素狭くなりうるので、1 行に収まる短い文でも最後の 1 文字が次の行に落ちた
        // （「いいね、それにする。」が、測った幅 160.50、割り当てた幅 160.50 で 2 行になった）。測った幅に 1 画素を
        // 足した幅を、吹き出しの内側の上限を超えない範囲で、文字の最小の幅にする。
        static void FitToText(TextElement message)
        {
            var bubble = message.parent;
            if (bubble.parent == null) return;
            var inner = Mathf.Min(bubble.parent.contentRect.width * BubbleMaxWidthRatio, BubbleMaxWidth) - bubble.resolvedStyle.paddingLeft - bubble.resolvedStyle.paddingRight;
            var measured = message.MeasureTextSize(message.text, 0, VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined).x;
            var width = Mathf.Min(measured + 1f / message.scaledPixelsPerPoint, inner);
            if (Mathf.Approximately(message.resolvedStyle.minWidth.value, width)) return;
            message.style.minWidth = width;
        }

        // アバターの領域の大きさに合わせて、カメラが描く RenderTexture を作り直す。CameraFraming はカメラの縦の画角で
        // 構図を決めるので、縦横の比が変わっても、頭の上から胸の下までが収まる。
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

        // 字幕の帯を、顎の線より下に収める（replika-2 の顔の下の字幕の帯、replika-1 の胸から下の吹き出しの帯）。
        // 吹き出しは下から積むので、いちばん上（いちばん古い）の吹き出しが顎の線を越える間、古いものから出さない。
        // 顎の線は、アバターの Neck の骨（顎の下の首）をカメラで画面に写した高さ。Head の骨は顎の関節のあたりにあり、
        // それを線にすると吹き出しが唇の下までかかった。あわせて、吹き出しの幅の上限を、欄の幅の 8 割と
        // 350pt の小さいほうにする。
        void FitCaptions()
        {
            var width = Mathf.Min(captions.contentRect.width * BubbleMaxWidthRatio, BubbleMaxWidth);
            foreach (var bubble in captions.Children())
            {
                if (!Mathf.Approximately(bubble.resolvedStyle.maxWidth.value, width)) bubble.style.maxWidth = width;
            }
            var avatar = aiAvatar.ModelController.AvatarModel;
            if (displayConnected || avatar == null || screenCamera.targetTexture == null) return;
            var neck = avatar.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Neck).position;
            var viewport = screenCamera.WorldToViewportPoint(neck);
            var chin = avatarView.worldBound.yMin + (1f - viewport.y) * avatarView.worldBound.height;
            var visible = captions.Children().Where(c => c.resolvedStyle.display == DisplayStyle.Flex).ToList();
            // 吹き出しは下に寄せて積むので、上の吹き出しを出さなくしても、残りの位置は変わらず、欄の GeometryChangedEvent も
            // 来ない。越えるものを 1 回で古い順にすべて出さなくする。いちばん新しい 1 本は、越えても残す（欄の外は切り取られる）。
            for (var i = 0; i < visible.Count - 1; i++)
            {
                if (visible[i].worldBound.yMin < chin) visible[i].style.display = DisplayStyle.None;
            }
        }

        void OpenMenu(VisualElement anchor)
        {
            MenuBuilder.Build(anchor).AddAction(0, "これまでの会話", "chat-circle-text", _ => OpenHistory()).Show();
        }

        // 一覧の上端のフェードを、Panel の地の色から透明への縦の濃淡で塗る。
        void PaintListFade()
        {
            var color = panel.resolvedStyle.backgroundColor;
            if (listFade.style.backgroundImage.value.texture != null && listFadeColor == color) return;
            listFadeColor = color;
            const int steps = 32;
            var texture = new Texture2D(1, steps, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (var i = 0; i < steps; i++)
            {
                // Texture2D の y は下から数えるので、上端（y = steps - 1）を地の色、下端を透明にする。
                texture.SetPixel(0, i, new Color(color.r, color.g, color.b, i / (steps - 1f)));
            }
            texture.Apply();
            listFade.style.backgroundImage = texture;
        }

        Color listFadeColor;

        void OpenHistory()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            foreach (var m in State.Conversation)
                list.Add(Bubble(m.Text, m.Speaker == CompanionState.Speaker.User ? "informative" : null, m.Speaker == CompanionState.Speaker.User));
            Tray.Build(panel, list).Show();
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
