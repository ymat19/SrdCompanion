using System.Collections.Generic;
using System.Linq;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.LLM;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using Unity.AppUI.UI;
using UnityEngine;
using UnityEngine.UIElements;
using Divider = Unity.AppUI.UI.Divider;
using Text = Unity.AppUI.UI.Text;
using Toggle = Unity.AppUI.UI.Toggle;

namespace SrdCompanion
{
    // iPad と iPhone の画面（1 つめのディスプレイ）。外観は、アバターを出す間はライト、ELF-MN1 につないでいる間はダーク
    // にする（OnDisplayConnectionChanged）。型は製品の画面に決め、どの部分が、
    // どのスクリーンショット（製品の公開されているもの）のどの要素に当たるかを、組み立ての各所に書く。
    //
    // アバターが端末の画面にいるとき（ELF-MN1 につないでいない）: 通話の画面の型（replika-2、characterai-2）。
    //   アバターを画面いっぱいに描き、UI をその上に重ねる。顔の上には何も置かず、字幕・状態・操作を下にまとめる。
    // ELF-MN1 につないでいるとき（アバターは ELF-MN1 だけに出す）: ChatGPT の音声会話画面（Talk it out anytime）のパターン。
    //   会話の一覧と、下の中央の声の状態と、その左右の丸いボタン。
    //
    // UI は Unity 公式の App UI の出来合いのコンポーネント（Text、Heading、FloatingActionButton、Avatar、Icon、
    // IconButton、Tray）を使う。App UI 2.3.3 には会話の吹き出しのコンポーネントが無い（会話のコンポーネントは ThreadMessage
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
        // 横向きの iPhone の字幕の幅の上限。返事を受け取れなかったときのエラーの文が 2 行に収まる。
        const float CompactCaptionMaxWidth = 420f;
        // 接続中の一覧の段の幅の上限（吹き出し 2 本分）。
        const float ColumnMaxWidth = BubbleMaxWidth * 2;

        [SerializeField] UIDocument document;
        [SerializeField] Camera screenCamera;
        // 端末の画面のカメラが描く範囲の縦横比（ELF-MN1 のパネルと同じ）を読む（Item 74 の設計の 5 節）。
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] AIAvatar aiAvatar;
        // 「その他」のメニューの、ポモドーロを始める（終える）項目が呼ぶ（Item 82）。
        [SerializeField] AvatarRoutine routine;
        [SerializeField] WorkLog work;
        [SerializeField] AvatarTouch avatarTouch;
        // 接続中に、端末の画面のカメラを描く・描かないを切り替える（Item 89）。
        [SerializeField] SrdDisplaySwitch displaySwitch;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] string avatarDisplayName;
        [SerializeField] string buildInfo;
        [SerializeField] ReportingSpeechSynthesizer synthesizer;
        // 選べる声の一覧（Voices.json。アバターごとではないので IMERIS.json とは別）。
        [SerializeField] TextAsset voices;
        // 試し聞きの音声（素材リポジトリの voices/ から Assets/VoiceSamples に写した物）。Voices.json の sample と名前で引く。
        [SerializeField] AudioClip[] voiceSamples;
        // スピーカーオフを、相槌と一言（Item 94）にも適用する。
        [SerializeField] InterjectionVoice interjections;
        [SerializeField] AmbientAudio ambience;
        [SerializeField] AvatarDance dance;
        [SerializeField] Texture2D danceLicenseLogo;
        [SerializeField] AIAvatarKitService service;

        const string VoicePrefsKey = "SrdCompanion.VoiceId";
        const string VoiceSampleText = "おかえり。今日はどんな一日だった？";

        [System.Serializable]
        sealed class VoiceList
        {
            public string defaultVoice;
            public Voice[] voices;
        }

        [System.Serializable]
        sealed class Voice
        {
            public string id;
            public string name;
            // 声の特徴。Aniwaffle の声の一覧（https://aniwaffle.com/ja/voices）の説明から、声についての部分を抜き出したもの。
            public string description;
            public string sample;
        }

        VoiceList voiceList;
        System.Threading.CancellationTokenSource sampleCancel;

        const string OutfitPrefsKey = "SrdCompanion.OutfitId";
        // 服を選んだときの defaultOutfit。IMERIS.json の defaultOutfit を替えたとき、替える前の既定の服を保存しただけの利用者は新しい既定に
        // し、服を選び直した（既定と違う服を選んだ）利用者は保存した服のままにするため、選んだときの既定を覚える。
        const string OutfitDefaultPrefsKey = "SrdCompanion.OutfitDefault";
        GameObject avatar;
        AvatarProfile avatarProfile;
        AvatarProfile.Outfit[] outfits = System.Array.Empty<AvatarProfile.Outfit>();
        AvatarProfile.Outfit outfit;

        // 着ている服。OutfitGimmicks が、服のギミックを入れ替えるために読む。
        public AvatarProfile.Outfit Outfit => outfit;
        public event System.Action<AvatarProfile.Outfit> OutfitWorn;
        // 着ている服のスイッチ（OutfitToggles が、AvatarReady で自分を入れる）。
        public OutfitToggles Toggles { get; set; }
        // 胸の大きさ（BustSize が、AvatarReady で自分を入れる）。
        public BustSize Bust { get; set; }

        public CompanionState State { get; } = new();

        Panel panel;
        VisualElement safeArea;
        Image avatarView;
        VisualElement dock;
        Text subtitle;
        // ポモドーロの間だけ、右上に出す（Item 82）。円の進捗、何回目か、フェーズ、残り時間。
        VisualElement pomodoroWidget;
        VisualElement pomodoroColumn;
        // 左上の時刻。ポモドーロの間でなくても出す。
        Text clock;
        string clockShown;
        CircularProgress pomodoroRing;
        Text pomodoroCycle;
        Text pomodoroPhase;
        Text pomodoroTime;
        Text pomodoroTodo;
        string pomodoroShown;
        VisualElement body;
        VisualElement content;
        VisualElement captions;
        ExVisualElement captionPill;
        Text captionText;
        VisualElement listArea;
        ScrollView conversation;
        VisualElement listFade;
        Text status;
        Icon voiceIcon;
        // 開いている Tray。閉じる途中に次の Tray を開いても、下の欄を早く戻さない。数ではなく集合にするのは、App UI 2.3.3 の Tray は、
        // 閉じる途中にもう一度外側を押すと Dismiss が 2 回実行され、dismissed が 2 回届くおそれがあるため。
        readonly HashSet<Tray> openTrays = new();
        Icon muteIcon;
        Text muteLabel;
        Icon soundIcon;
        FloatingActionButton muteButton;
        FloatingActionButton soundButton;
        Text soundLabel;
        bool soundOff;
        bool microphoneSilent;
        Rect appliedSafeArea;
        float nextSummaryAt;
        string lastSummary;
        bool displayConnected;
        // 回転、ズーム、移動を、自動の構図に戻すボタン（Apple のマップのコンパスと同じく、変えた間だけ出す。Item 89）。
        IconButton viewReset;
        // 見出し。アバターを描く領域の上端が、見出しの下端より上にある分（ScreenTopInset）を、SrdViewSpaceFit に知らせるために持つ。
        VisualElement headerView;
        // 指 2 本のズームと移動。Input.touches の位置から求める（Item 89）。
        readonly TwoFingerViewGesture twoFingers = new TwoFingerViewGesture();
        // ダブルタップから続けて縦に動かす 1 本指のズーム（オーナーの指示）。
        readonly DoubleTapZoomGesture doubleTap = new DoubleTapZoomGesture();
        float doubleTapStartZoom;
        Vector2 rotatedSinceDown;
        // 2 本指の操作の 1 回ごとの診断（指を離したときに 1 行のログにする）。App UI の経路のどこで止まったかを知るため。
        int diagAppUiChangedFrames, diagPanelPinchEvents;
        string diagPinchTarget = "なし", diagPickedUnderFinger = "なし";
        float startZoom;
        bool twoFingersIgnored;
        // 指を置いてから、2 本目の指を置いたか。置いたなら、指を離したときにタップとして扱わない。
        bool multiTouchSinceDown;
        bool muted;
        // 接続中の会話の一覧を、最下部に合わせ続ける。
        EndFollower conversationEnd;
        // 開いている「これまでの会話」の一覧。
        ScrollView history;
        string hearingText = "";
        // 字幕に出す最後の文（利用者の確定した発話か、返答でいま鳴っている文）。返答の文かどうかと、その音声の長さも持つ。
        string captionSource = "";
        int captionId;
        bool captionIsAvatar;
        float captionClipLength = -1f;
        float captionClipStartedAt;
        string pagedText;
        float pagedWidth;
        float pagedFontSize;
        List<string> pages = new();

        void Start()
        {
            // 音を出さない設定は、アプリを開き直しても残す。Build が前の値でボタンを描くので、その前に読む。
            soundOff = PlayerPrefs.GetInt(SoundOffPrefsKey, 0) == 1;
            if (soundOff) ApplySoundOff();
            Build();
            State.SetDiagnostic("ビルド", buildInfo);
            voiceList = JsonUtility.FromJson<VoiceList>(voices.text);
            var saved = PlayerPrefs.GetString(VoicePrefsKey, "");
            var voice = voiceList.voices.FirstOrDefault(v => v.id == saved) ?? voiceList.voices.First(v => v.id == voiceList.defaultVoice);
            synthesizer.VoiceId = voice.id;
            Debug.Log($"[Voice] 選んでいる声: {voice.id}（{voice.name}）{(saved == voice.id ? "" : "。保存が無いか一覧に無いので既定")}");
            // 自分から話す発話、リマインダー、ポモドーロの合図の返答は、試し聞きの最中でも始まる（どれも Idling かだけを見る）。
            // 返答が始まると Say の StopSpeech が試し聞きの再生を止めるので、その前に出力を保存した設定に戻し、返答がスピーカーオフで鳴らないようにする。
            var speech = aiAvatar.ModelController.SpeechController;
            var previousSayStart = speech.OnSayStart;
            speech.OnSayStart = (voice, token) =>
            {
                ApplySoundOff();
                previousSayStart?.Invoke(voice, token);
            };
            // ReportingSpeechSynthesizer の DownloadAudioClipAsync で受けないのは、ChatdollKit が 2 文目から先の音声を、前の文が鳴っている間に
            // 取得し、鳴らすときはキャッシュから返すため。SpeechController.Say は、文を鳴らす直前にも、この関数を呼ぶ。
            var synthesize = speech.SpeechSynthesizerFunc;
            speech.SpeechSynthesizerFunc = async (text, parameters, token) =>
            {
                var clip = await synthesize(text, parameters, token);
                if (clip != null) NoteClipReady(text, clip.length);
                return clip;
            };
            State.Changed += Render;
            listener.NativeEventReceived += Receive;
            listener.WaitingForWakeWordChanged += Render;
            // Item 84: 返答を止めたら、聞いた範囲と取り消した発言を、次の要求の metadata でバックエンドに知らせる。
            listener.ReplyStopping += State.NoteReplyStopped;
            var previousPayloads = aiAvatar.GetPayloads;
            aiAvatar.GetPayloads = () =>
            {
                var payloads = previousPayloads?.Invoke();
                var metadata = State.TakeRequestMetadata();
                if (metadata == null) return payloads;
                payloads ??= new Dictionary<string, object>();
                payloads["Metadata"] = metadata;
                Debug.Log($"[Interruption] 要求の metadata: {string.Join("、", metadata.Select(m => $"{m.Key} {m.Value.Length} 文字"))}");
                return payloads;
            };
            // 渡した要求のストリームが成功して終わったら、metadata を消す。失敗とキャンセルでは残し、次の要求で送り直す。
            var streamingDialog = aiAvatar.DialogProcessor;
            var previousEnd = streamingDialog.LLMServiceExtensions.OnStreamingEnd;
            streamingDialog.LLMServiceExtensions.OnStreamingEnd = async (text, payloads, llmSession, token) =>
            {
                if (payloads != null && payloads.ContainsKey("Metadata") && !token.IsCancellationRequested
                    && llmSession.ResponseType != ResponseType.Error && llmSession.ResponseType != ResponseType.Timeout)
                {
                    State.CommitRequestMetadata();
                }
                if (previousEnd != null) await previousEnd(text, payloads, llmSession, token);
            };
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
            listener.WaitingForWakeWordChanged -= Render;
            listener.ReplyStopping -= State.NoteReplyStopped;
            if (fit != null) fit.ViewModifiedChanged -= RefreshViewReset;
        }

        void Update()
        {
            State.SetPhase(PhaseOf(aiAvatar.DialogProcessor.Status));
            ApplySafeArea();
            // 声を止めている間に、字幕のページだけが先に進まないようにする。
            if (listener.AudioOutputPaused) captionClipStartedAt += Time.deltaTime;
            UpdateCaption();
            UpdatePomodoroWidget();
            UpdateTwoFingerPan();
            if (Time.realtimeSinceStartup >= nextSummaryAt)
            {
                nextSummaryAt = Time.realtimeSinceStartup + SummaryInterval;
                // 前回と同じ内容は出さない（Sentry のログの量を減らす）。
                var summary = string.Join("  ", State.Diagnostics.Select(d => $"{d.Key} {d.Value}"));
                if (summary != lastSummary)
                {
                    lastSummary = summary;
                    Debug.Log("[SpeechAnalyzer] summary: " + summary);
                }
            }
        }

        // Chill with You の右上の円形のタイマー（円の進捗、「1/2」、「Working」、「00:05:58」）と同じ構成で、
        // 「集中」「休憩」「長い休憩」と mm:ss を出す。文字は秒が替わったときだけ書き換える。
        void UpdatePomodoroWidget()
        {
            if (clock != null)
            {
                var now = System.DateTime.Now.ToString("HH:mm");
                if (now != clockShown) clock.text = clockShown = now;
            }
            if (pomodoroWidget == null || routine == null) return;
            var active = routine.PomodoroActive;
            if (!active)
            {
                if (pomodoroShown == null) return;
                pomodoroShown = null;
                pomodoroWidget.style.display = DisplayStyle.None;
                return;
            }
            var left = Mathf.CeilToInt(routine.PomodoroSecondsLeft);
            var phase = PomodoroLabel(routine);
            pomodoroRing.value = routine.PomodoroProgress;
            var todo = work.Current?.Title ?? "";
            var text = $"{phase} {left / 60}:{left % 60:00} {routine.PomodoroCycle}/{routine.PomodoroCycles} {todo}";
            if (text == pomodoroShown) return;
            pomodoroShown = text;
            pomodoroCycle.text = $"{routine.PomodoroCycle}/{routine.PomodoroCycles}";
            pomodoroPhase.text = phase;
            pomodoroTime.text = $"{left / 60}:{left % 60:00}";
            pomodoroTodo.text = todo;
            pomodoroTodo.style.display = todo == "" ? DisplayStyle.None : DisplayStyle.Flex;
            pomodoroWidget.style.display = DisplayStyle.Flex;
        }

        public static string PomodoroLabel(AvatarRoutine routine) => routine.PomodoroPaused ? "一時停止中" : routine.PomodoroPhase switch
        {
            AvatarRoutine.PhaseKind.Focus => "集中",
            AvatarRoutine.PhaseKind.Break => "休憩",
            _ => "長い休憩",
        };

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
            captionSource = text;
            captionId++;
            captionIsAvatar = false;
            State.AddUserMessage(text);
        }

        // ProactiveSpeech が、自分から話す合図を送る直前に呼ぶ。次の返答の最初の文で、新しい吹き出しを作る。
        public void BeginAvatarMessage()
        {
            State.BeginAvatarMessage();
        }

        public void ShowAvatarSentence(string text)
        {
            // ScreenMessageWindow.ShowMessageAsync は OnSayStart（文の音声の再生開始）から呼ばれるので、最後に受けた文がいま鳴っている文である。
            // State.AddAvatarSentence が連結する全文は、字幕には使わない。
            captionSource = text;
            captionId++;
            captionIsAvatar = true;
            captionClipLength = -1f;
            State.AddAvatarSentence(text);
        }

        // 文の音声を取得したときに呼ぶ。長い文のページを、音声の長さで切り替える。同じ文が後にもあると、鳴っている間に先読みでも呼ばれる。
        public void NoteClipReady(string text, float seconds)
        {
            if (!captionIsAvatar || text != captionSource || captionClipLength > 0f) return;
            captionClipLength = seconds;
            captionClipStartedAt = Time.time;
        }

        // AvatarBootstrap が、VRM を読み込んで AvatarProfile を当てたあとに呼ぶ。保存した服が選べなければ、IMERIS.json の
        // defaultOutfit を着せる。
        public void SetOutfits(GameObject avatarObject, AvatarProfile profile)
        {
            avatar = avatarObject;
            avatarProfile = profile;
            outfits = profile.AvailableOutfits(avatarObject);
            if (outfits.Length == 0) return;
            var saved = PlayerPrefs.GetString(OutfitPrefsKey, "");
            // 保存した服は、選んだときの defaultOutfit が、いまの defaultOutfit と同じときだけ使う。違えば、defaultOutfit を替えたので、
            // 新しい既定を着せる（保存のキーが無い古い保存は、保存した服が、替える前の既定だったかを区別できないので、同じく既定にする）。
            if (PlayerPrefs.GetString(OutfitDefaultPrefsKey, "") != profile.defaultOutfit) saved = "";
            var chosen = outfits.FirstOrDefault(o => o.id == saved) ?? outfits.FirstOrDefault(o => o.id == profile.defaultOutfit) ?? outfits[0];
            Wear(chosen);
            Debug.Log($"[Outfit] 着ている服: {chosen.id}（{chosen.label}{chosen.note}）{(saved == chosen.id ? "" : "。保存が無いか選べないので既定")}。選べる服 {outfits.Length} 着");
        }

        void Wear(AvatarProfile.Outfit chosen)
        {
            avatarProfile.Wear(avatar, chosen, outfits);
            outfit = chosen;
            OutfitWorn?.Invoke(chosen);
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
                case "wakeFailed":
                    State.RaiseError("呼びかけを聞き取れないので、いつも聞き取る設定で動いています。", $"SrdWakeWord: {e.text}");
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
            // 外観は、アバターを出す間はライト（パステル調の REALITY、IRIAM の配信の画面）、ELF-MN1 につないでいる間は
            // ダーク（ELF-MN1 を見ている間に眩しくしないため）にする。切り替えは Render が Panel の theme で行う。
            panel = new Panel { scale = "large", theme = "light" };
            panel.style.width = Length.Percent(100);
            panel.style.height = Length.Percent(100);
            document.rootVisualElement.Add(panel);

            // アバターは、カメラが描く RenderTexture を、Panel いっぱいの Image に出す（replika-2 の、人物が画面いっぱいの型）。
            // カメラは ELF-MN1 のパネルと同じ縦横比で描く。Image の ScaleToFit で中ほどに置き、残りはパネルのバックグラウンド（App UI のテーマの
            // 色）の帯にする（Item 74 の設計の 5 節）。
            avatarView = new Image { scaleMode = ScaleMode.ScaleToFit };
            avatarView.AddToClassList("companion-fill");
            avatarView.RegisterCallback<GeometryChangedEvent>(_ => ResizeAvatarTexture());
            // タップは指を離した位置で判定する（1 本指のドラッグと同じ領域で受けるため）。
            avatarView.AddManipulator(new Draggable(() => { }, OnAvatarDrag, OnAvatarUp, OnAvatarDown));
            panel.RegisterCallback<PinchGestureEvent>(OnPanelPinch, TrickleDown.TrickleDown);
            fit.ViewModifiedChanged += RefreshViewReset;
            panel.Add(avatarView);

            safeArea = new VisualElement();
            safeArea.style.flexGrow = 1;
            // safeArea は画面いっぱいに重なるので、既定のままだと、アバターへのタップを safeArea が受けて avatarView に届かない。
            // 子（ボタン、一覧）は、それぞれ自分で受ける。
            safeArea.pickingMode = PickingMode.Ignore;
            safeArea.RegisterCallback<GeometryChangedEvent>(_ => LayOut());
            panel.Add(safeArea);

            // 上の中央に白い名前、右に「…」（その他）のボタン（characterai-2 の上の欄）。「…」から、これまでの会話、声、服装を開く。
            var header = new VisualElement();
            headerView = header;
            header.AddToClassList("companion-header");
            header.RegisterCallback<GeometryChangedEvent>(_ => ResizeAvatarTexture());
            var titles = new VisualElement();
            titles.AddToClassList("companion-header__titles");
            var name = new Heading(avatarDisplayName) { size = HeadingSize.M };
            name.AddToClassList("companion-header__name");
            titles.Add(name);
            subtitle = new Text("ELF-MN1 に表示しています") { size = TextSize.S };
            titles.Add(subtitle);
            header.Add(titles);
            IconButton more = null;
            more = new IconButton("dots-three", () => OpenMenu(more)) { quiet = true, tooltip = "その他" };
            // 右上のボタン。接続中だけ、会話の一覧とアバターを切り替えるボタンを「その他」の左に出す（ChatGPT の音声会話画面の、右上の
            // ビデオのボタンと同じ位置。Item 89）。
            var actions = new VisualElement();
            actions.AddToClassList("companion-header__action");
            actions.AddToClassList("companion-header__actions");
            viewReset = new IconButton("arrow-counter-clockwise", () => fit.ResetView()) { quiet = true, tooltip = "視点を戻す" };
            viewReset.AddToClassList("companion-header__button");
            viewReset.style.display = DisplayStyle.None;
            actions.Add(viewReset);
            more.AddToClassList("companion-header__button");
            actions.Add(more);
            header.Add(actions);
            // ポモドーロの表示。Chill with You と同じ、右上の円形のタイマー（円の進捗、「1/2」、「Working」、「00:05:58」）。「その他」の下に置く。
            // 会話の一覧を出す接続中の端末の画面にも出す。ELF-MN1 の中の時計とタイマーは、ElfInfo が出す。色は App UI のテーマの色のまま。
            // 時刻は左上、ポモドーロの残り時間は右上に分けて置く（Chill with You の、左上の時刻と右上の円形のタイマー。ELF-MN1 の中の時計
            // （ElfInfo）と、iPhone のステータスバーの時刻も左上）。右上の欄に縦に並べると、下地の形を直しても、同じ白い数字が 2 つ続き、
            // 違いが「集中」の文字だけになった。
            clock = new Text { size = TextSize.L };
            clock.AddToClassList("companion-header__clock");
            header.Add(clock);
            var rightColumn = new VisualElement();
            rightColumn.AddToClassList("companion-status");
            pomodoroWidget = new VisualElement();
            pomodoroWidget.AddToClassList("companion-pomodoro");
            // タップすると、一時停止（再開）と終了を選ぶメニューを開く（Chill with You の一時停止と停止のボタンを、会話の画面の型に合わせてメニューにまとめる）。
            pomodoroWidget.RegisterCallback<ClickEvent>(_ => OpenPomodoroMenu());
            pomodoroWidget.style.display = DisplayStyle.None;
            // 円の中に「1/4」を重ねるので、円と同じ大きさの入れ物に、円と文字を重ねて置く。
            var ringBox = new VisualElement();
            ringBox.AddToClassList("companion-pomodoro__ring");
            // 進捗の下に、薄い全周の線を出す（iPhone の「時計」のタイマーの円）。無いと、始めた直後は白い点しか見えず、円形のタイマーに見えない。
            // 線は App UI の Progress の buffer（値の下に描く帯）を全周にして描く。既定の
            // 濃さ（0.1）は、半透明の黒い地との差が小さいので、濃くする。
            pomodoroRing = new CircularProgress { variant = Unity.AppUI.UI.Progress.Variant.Determinate, size = Size.L, bufferValue = 1f, bufferOpacity = 0.3f };
            pomodoroRing.AddToClassList("companion-pomodoro__fill");
            pomodoroCycle = new Text { size = TextSize.S };
            pomodoroCycle.AddToClassList("companion-pomodoro__fill");
            pomodoroCycle.AddToClassList("companion-pomodoro__cycle");
            ringBox.Add(pomodoroRing);
            ringBox.Add(pomodoroCycle);
            pomodoroWidget.Add(ringBox);
            pomodoroPhase = new Text { size = TextSize.S };
            pomodoroWidget.Add(pomodoroPhase);
            pomodoroTime = new Text { size = TextSize.M };
            pomodoroWidget.Add(pomodoroTime);
            pomodoroTodo = new Text { size = TextSize.S };
            pomodoroTodo.AddToClassList("companion-pomodoro__todo");
            pomodoroWidget.Add(pomodoroTodo);
            rightColumn.Add(pomodoroWidget);
            header.Add(rightColumn);
            pomodoroColumn = rightColumn;
            safeArea.Add(header);

            // 見出しの下。縦長の画面と iPad では、字幕か一覧の下に操作の欄を並べ、iPhone の横向きでは横に並べる（LayOut）。
            body = new VisualElement { pickingMode = PickingMode.Ignore };
            body.AddToClassList("companion-body");
            content = new VisualElement { pickingMode = PickingMode.Ignore };
            content.AddToClassList("companion-content");
            body.Add(content);
            safeArea.Add(body);

            // アバターがいるとき: 顔の上を空け、字幕を下に寄せる（replika-1 の、胸から下の吹き出しの帯）。
            captions = new VisualElement();
            captions.AddToClassList("companion-messages");
            captions.AddToClassList("companion-captions");
            // 字幕の欄は、吹き出し 2 本分の幅を上限にして中央に寄せる。iPad で、相手の吹き出しは人物の左、利用者の吹き出しは
            // 右に互い違いに並び、胸の中央の線の上に重ならない（replika-ipad-1）。iPhone では画面の幅のほうが狭いので変わらない。
            captions.style.maxWidth = ColumnMaxWidth;
            captions.style.width = Length.Percent(100);
            captions.style.alignSelf = Align.Center;
            captions.pickingMode = PickingMode.Ignore;
            captions.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                UpdateCaption();
                // 文字の高さを固定しているので、回して幅が変わっても、文が同じなら captionText の GeometryChangedEvent は来ない。
                FitToText(captionText);
            });
            // Tolan の字幕の吹き出し（暗い半透明のピル、白い文字）1 本だけ。2 行を超える文はページに分けるので、高さは伸びない。
            captionPill = new ExVisualElement { pickingMode = PickingMode.Ignore };
            captionPill.AddToClassList("companion-caption");
            captionText = new Text("") { size = TextSize.L };
            captionText.AddToClassList("companion-caption__text");
            captionText.RegisterCallback<GeometryChangedEvent>(_ => FitToText(captionText));
            captionPill.Add(captionText);
            captions.Add(captionPill);
            content.Add(captions);

            // ELF-MN1 につないでいるとき: 会話の一覧（ChatGPT の音声会話画面（Talk it out anytime）の、相手は地の文字、利用者は右の青い吹き出し）。
            // iPad では、カラムの幅を吹き出し 2 本分（ColumnMaxWidth）までにして中央に寄せる。スクロールバーは出さない。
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
            conversation.contentContainer.RegisterCallback<GeometryChangedEvent>(evt => RefitOnWidthChange(evt, conversation.contentContainer));
            conversationEnd = new EndFollower(conversation);
            listArea.Add(conversation);
            // 一覧の上端は、見出しの下で地の色に溶かす（ChatGPT の音声会話画面（Talk it out anytime）の上端。切れた吹き出しの断片を見せない）。
            listFade = new VisualElement();
            listFade.AddToClassList("companion-conversation__fade");
            listArea.Add(listFade);
            listArea.RegisterCallback<GeometryChangedEvent>(_ => PaintListFade());
            content.Add(listArea);

            // 下の欄。characterai-2 の最下段と同じく、中央の上に状態の文字（「Listening...」）、中央に波形の付いた丸
            // （波形の付いた小さなアバター。ChatGPT の音声会話画面（Talk it out anytime）の下の中央の声の球の位置）、左右に文字のラベル付きの丸いボタン
            // （「Mute」と、赤い「End」）。
            dock = new VisualElement();
            dock.AddToClassList("companion-dock");
            status = new Text { size = TextSize.XL };
            status.AddToClassList("companion-dock__status");
            // 波形の記号は、押すボタンにせず、状態の文字の上の中央に置く（replika-2 の、下の中央の波形の記号）。
            // 押すボタンが 3 つ（ミュート、スピーカー、止める）の行には、中央に置けない。
            voiceIcon = new Icon { iconName = "waveform" };
            voiceIcon.AddToClassList("companion-dock__voice");
            dock.Add(voiceIcon);
            dock.Add(status);
            var row = new VisualElement();
            row.AddToClassList("companion-dock__row");
            var mute = DockButton("mic", "ミュート", ToggleMute, false);
            muteIcon = mute.Q<Icon>();
            muteLabel = mute.Q<Text>();
            muteButton = mute.Q<FloatingActionButton>();
            muteButton.EnableInClassList(OnClass, muted);
            LogMuteButtonClicks(mute.Q<FloatingActionButton>());
            row.Add(mute);
            var sound = DockButton(soundOff ? "speaker-slash" : "speaker-high", soundOff ? "スピーカーオフ" : "スピーカー", ToggleSoundOff, false);
            soundIcon = sound.Q<Icon>();
            soundLabel = sound.Q<Text>();
            soundButton = sound.Q<FloatingActionButton>();
            soundButton.EnableInClassList(OnClass, soundOff);
            row.Add(sound);
            row.Add(DockButton("x", "止める", () =>
            {
                // ChatdollKit は止めたときの取り消しを「Error at Say: The operation was canceled.」として出すが、
                // 呼び出し元を出さない。ほかの経路の取り消しと見分けられるよう、押したことを 1 行出す。
                Debug.Log($"[CompanionScreen] 「止める」ボタンが押された（会話の状態 {aiAvatar.DialogProcessor.Status}）");
                aiAvatar.StopChat();
            }, true));
            dock.Add(row);
            body.Add(dock);
        }

        // iPhone の横向き（iOS の高さの size class が compact の向き）では、操作のボタンを右端に縦に並べ、状態の文字を字幕の下に移す。縦向きと同じに
        // 下へ積むと、下の欄だけで高さの半分を超え、字幕の 2 行が切れる。並びは、Stream の通話の画面の横向き
        // （@stream-io/video-react-native-sdk 1.0.0 の CallContent が row、CallControls が column-reverse）をリファレンスにした。
        void LayOut()
        {
            var size = safeArea.layout.size;
            var compact = size.x > size.y && size.y < CompactHeight;
            // 接続中の縦向きと iPad では、会話の一覧が見出しのすぐ下から始まるので、タイマーを右上に重ねず、見出しと一覧の間に横長に置く
            // （iPhone のロック画面の、タイマーのライブアクティビティの 1 行）。
            var bar = displayConnected && !compact;
            if (pomodoroColumn.ClassListContains(BarClass) != bar)
            {
                pomodoroColumn.EnableInClassList(BarClass, bar);
                if (bar) safeArea.Insert(safeArea.IndexOf(headerView) + 1, pomodoroColumn);
                else headerView.Add(pomodoroColumn);
            }
            safeArea.EnableInClassList(SmallClass, !compact && size.x < SmallWidth);
            if (safeArea.ClassListContains(CompactClass) == compact) return;
            safeArea.EnableInClassList(CompactClass, compact);
            if (compact) content.Add(status);
            else dock.Insert(dock.IndexOf(voiceIcon) + 1, status);
        }

        // iPhone の横向きの高さ（320〜440pt）より大きく、iPad の横向きの高さ（744pt 以上）より小さい値。
        const float CompactHeight = 500f;
        const string CompactClass = "companion-compact";
        // iPhone の拡大表示の縦向きの幅（320pt）より大きく、拡大しない幅（375pt 以上）より小さい値。
        const float SmallWidth = 360f;
        const string SmallClass = "companion-small";
        const string BarClass = "companion-status--bar";

        // 吹き出しと字幕の幅の上限。iPhone の横向きの字幕だけ、幅を広げて 2 行に収める。幅 320 の縦向きの字幕は、欄の幅まで
        // 広げ、長いエラーの文が、右上のタイマーに重ならない高さにする。
        static float BubbleLimit(VisualElement bubble, float width)
        {
            if (bubble.ClassListContains("companion-caption"))
            {
                for (var e = bubble.parent; e != null; e = e.parent)
                {
                    if (e.ClassListContains(CompactClass)) return Mathf.Min(width, CompactCaptionMaxWidth);
                    if (e.ClassListContains(SmallClass)) return width;
                }
            }
            return Mathf.Min(width * BubbleMaxWidthRatio, BubbleMaxWidth);
        }

        static VisualElement DockButton(string icon, string label, System.Action clicked, bool accent)
        {
            var column = new VisualElement();
            column.AddToClassList("companion-dock__action");
            var button = new FloatingActionButton(clicked) { size = Size.L };
            if (accent) button.AddToClassList("companion-dock__end");
            // それ以外の丸いボタンは、replika-2、characterai-2 の、人物や空の上に直接置く暗い丸いボタンに合わせ、
            // App UI のダークのテーマのクラスを、そのボタンにだけ付ける（App UI.tss が読む、テーマを要素ごとに切り替えるクラス）。
            else button.AddToClassList("appui--dark");
            button.Add(new Icon { iconName = icon });
            column.Add(button);
            column.Add(new Text(label) { size = TextSize.S });
            return column;
        }

        // ミュートの間は、聞き取りを止める。再開してよいかは SpeechAnalyzerListener が 1 か所で判断する（対話中に
        // ミュートを解除しても、対話が終わるまで再開しない）。
        void ToggleMute()
        {
            muted = !muted;
            listener.SetMuted(muted);
            muteIcon.iconName = muted ? "microphone-slash" : "mic";
            muteLabel.text = muted ? "ミュート中" : "ミュート";
            muteButton.EnableInClassList(OnClass, muted);
            Render();
        }

        // 有効にしたボタンは、地の色を白に反転する（iOS の電話の通話中の画面で、ミュートとスピーカーがオンのボタン）。
        const string OnClass = "companion-dock__on";
        const string SoundOffPrefsKey = "SrdCompanion.SoundOff";

        // 音を出さない間も、会話、吹き出し、リップシンク、割り込みは変えない。uLipSync（リップシンクの既製品）の outputSoundGain を
        // 0 にして、口の解析に使った後の音だけを 0 にする。AudioSource.mute と AudioListener.volume は、どちらも uLipSync の
        // OnAudioFilterRead に渡る音が 0 になるので口が動かない（エディタでの計測。口のブレンドシェイプの重みの最大が、音を出す間は 100、
        // mute と volume 0 では 0）。AudioSource を止めたり、clip を鳴らさなかったりすると、SpeechController.Say が isPlaying を
        // 待つ間隔が変わり、次の文の再生が崩れる。試し聞きだけは、PlaySample が鳴らす間 1 に戻す。
        public bool SoundOff => soundOff;

        // DeviceHealth が、マイクの信号が変わったときに呼ぶ。USB の挿し直しを頼むアラートは出さない。挿し直しても 0 のサンプルのままの回が
        // あり（12-20 05:00）、アプリは入力の開き直しを続けるため（Item 92、96）。
        public void SetMicrophoneSilent(bool value)
        {
            if (microphoneSilent == value) return;
            microphoneSilent = value;
            Render();
        }

        void ApplySoundOff() => SetOutputGain(soundOff ? 0f : 1f);

        void SetOutputGain(float gain)
        {
            var lipSync = aiAvatar.GetComponent<uLipSync.uLipSync>();
            if (lipSync != null) lipSync.outputSoundGain = gain;
            interjections.SetOutputGain(gain);
        }

        void ToggleSoundOff()
        {
            soundOff = !soundOff;
            PlayerPrefs.SetInt(SoundOffPrefsKey, soundOff ? 1 : 0);
            PlayerPrefs.Save();
            ApplySoundOff();
            soundIcon.iconName = soundOff ? "speaker-slash" : "speaker-high";
            soundLabel.text = soundOff ? "スピーカーオフ" : "スピーカー";
            soundButton.EnableInClassList(OnClass, soundOff);
            Debug.Log($"[CompanionScreen] 音を出さない: {soundOff}（outputSoundGain {aiAvatar.GetComponent<uLipSync.uLipSync>()?.outputSoundGain}、接続 {displayConnected}）");
        }

        // Item 58: 利用者がタップしていないのにミュートになった（ビルド 454）。App UI 2.3.3 の Pressable が clicked を
        // 呼ぶ経路は、ボタンの中の PointerUp と、フォーカス中の KeyUp（Return、KeypadEnter、Space）の 2 つなので、
        // clicked のたびに、どちらの経路か、そのときの入力と画面の状態を 1 行出す。
        // App UI 2.3.3 の Pressable が clicked を呼ぶキーは Return、KeypadEnter、Space（IsSubmitType）だけだが、App UI の更新で変わっても、
        // 外部のキーボードで打ったほかのキーを Sentry に送らないよう、IsSubmitType のときだけ keyCode を出す。
        void LogMuteButtonClicks(FloatingActionButton button)
        {
            button.clickable.clickedWithEventInfo += evt =>
                Debug.Log($"[CompanionScreen] ミュートのボタンの clicked: {evt.GetType().Name}、ミュート {muted}、接続 {displayConnected}、"
                    + $"{DescribeInput(evt)}、{DescribeScreen(button)}");
        }

        string DescribeInput(EventBase evt) => evt switch
        {
            IPointerEvent p => $"pointerId {p.pointerId}、pointerType {p.pointerType}、position {p.position}、localPosition {p.localPosition}、"
                + $"clickCount {p.clickCount}、pressure {p.pressure:F2}、radius {p.radius}",
            IKeyboardEvent k => k.keyCode.IsSubmitType() ? $"keyCode {k.keyCode}、modifiers {k.modifiers}" : "submit 以外のキー",
            _ => "",
        };

        // Input.touches の position は、画面のピクセルで、原点が左下である。PointerEvent の position は Panel の座標で、
        // 原点が左上である。比べられるよう、RuntimePanelUtils.ScreenToPanel で Panel の座標に換算した値も出す
        // （ScreenToPanel は原点が左上の画面の座標を受けるので、y を Screen.height から引いてから渡す）。
        string DescribeScreen(VisualElement button)
        {
            var touches = string.Join("; ", Input.touches.Select(t =>
                $"fingerId {t.fingerId} {t.phase} 画面 {t.position} Panel {RuntimePanelUtils.ScreenToPanel(button.panel, new Vector2(t.position.x, Screen.height - t.position.y))} "
                + $"radius {t.radius:F1} {t.type} tapCount {t.tapCount}"));
            var displays = string.Join("、", System.Array.ConvertAll(Display.displays, d => d.active.ToString()));
            return $"Input.touchCount {Input.touchCount} [{touches}]、Screen {Screen.width}x{Screen.height}、ボタンの worldBound {button.worldBound}、"
                + $"Display.displays の active [{displays}]、realtimeSinceStartup {Time.realtimeSinceStartup:F3}";
        }

        // ELF-MN1 につないでいる間は、アバターは ELF-MN1 だけに出すので、画面は会話の一覧の型にする
        // （SrdDisplaySwitch.ConnectionChanged から受ける）。
        public void OnDisplayConnectionChanged(bool connected)
        {
            displayConnected = connected;
            // 接続している間、avatarView は、会話の一覧の上に重ねる透明な操作面にする（Apple TV Remote が iPhone の画面を操作面にして、
            // テレビを操作するのと同じ）。見出しより下の、会話の一覧の領域全体になる。
            if (avatarView != null)
            {
                if (connected) listArea.Add(avatarView);
                else panel.Insert(0, avatarView);
            }
            if (safeArea != null) LayOut();
            Render();
            if (connected) conversationEnd?.Restart();
            // 接続の有無で、カメラの描く範囲の縦横比（ELF-MN1 のパネルか、端末の画面の既定の箱）が替わる。
            // CompanionScreen.Start の前に、SrdDisplaySwitch が切断を知らせることがあるので、組み立ての前は何もしない。
            avatarView?.schedule.Execute(ResizeAvatarTexture);
        }

        // Item 68: ELF-MN1 の機種の情報を読めなかったプロセスでは、アプリを開きなおすまで立体表示に戻らないので、
        // 利用者に開きなおしを知らせる（SrdDisplaySwitch.DeviceModelUnreadable から受ける）。端末の画面への表示は続く。
        // Toast は時間で消えて読み落とすので、OK を押すまで残るアラートにする（Apple の Human Interface Guidelines の Alerts）。
        // App UI の AlertDialog にしない理由は、SrdAlert.mm に書いた。
        public void OnDeviceModelUnreadable()
        {
            const string title = "ELF-MN1 に接続できません";
            const string message = "ELF-MN1 に接続できませんでした。アプリを終了して、開きなおしてください。";
#if UNITY_IOS && !UNITY_EDITOR
            SrdAlert_Show(title, message, 0);
            Debug.Log("[CompanionScreen] ELF-MN1 に接続できないことを、UIAlertController で知らせた");
#else
            Debug.Log($"[CompanionScreen] ELF-MN1 に接続できない（UIAlertController は iOS だけで出す）: {title} / {message}");
#endif
        }

        // ELF-MN1 の画面が低い解像度でつながり、リトライでも直らないときに、挿し直しを知らせる（SrdDisplaySwitch.LowResolutionChanged から受ける）。
        // 抜いたか、つながったら閉じる。
        public void OnLowResolutionChanged(bool low)
        {
            Debug.Log($"[CompanionScreen] ELF-MN1 のケーブルの挿し直しの知らせを{(low ? "出す" : "閉じる")}");
#if UNITY_IOS && !UNITY_EDITOR
            if (low) SrdAlert_Show("ELF-MN1 に接続できません", "ELF-MN1 のケーブルを、挿し直してください。アプリは、開いたままで接続し直します。", 1);
            else SrdAlert_Hide();
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void SrdAlert_Show(string title, string message, int closable);

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void SrdAlert_Hide();
#endif

        void Render()
        {
            if (panel == null) return;
            // 考えている状態は、吹き出しの「…」ではなく、この状態の文字に一本化する（characterai-2 の「Listening...」の位置）。
            // 声を作れなかったときは、返答の文を吹き出しに出すので、エラーの文に替えず、ミュートと同じ状態の文字で知らせる。
            status.text = muted ? "ミュートしています" : microphoneSilent ? "マイクから音が入っていません" : VoiceFailed ? "声を作れませんでした" : State.Current switch
            {
                // iOS の Siri の案内と同じく、呼びかけの言葉をそのまま見せる。
                CompanionState.Phase.Listening when listener.WaitingForWakeWord => $"「{listener.WakePhrase}」と呼んでください",
                CompanionState.Phase.Listening => "聞いています…",
                CompanionState.Phase.Thinking => "考えています…",
                CompanionState.Phase.Speaking => "話しています…",
                _ => "準備しています…",
            };
            // 呼びかけを待つ間は、波形を出さない。波形は聞き取り中の合図なので、呼ばずに話しかけてしまう（iPhone の Siri も、
            // 待機中は何も出さず、呼ばれてから聞き取りの表示を出す）。呼ばれたときに下の欄の位置が動かないよう、場所は残す。
            var waiting = State.Current == CompanionState.Phase.Listening && listener.WaitingForWakeWord && !muted && !microphoneSilent && !VoiceFailed;
            // Visible ではなく Null にする。Visible を書くと、親の dock を隠しても（ShowInTray）、波形だけが残る。
            voiceIcon.style.visibility = waiting ? Visibility.Hidden : StyleKeyword.Null;
            var list = displayConnected;
            // 接続中は、avatarView は絵を持たない透明な操作面になる（ResizeAvatarTexture）。
            avatarView.style.display = DisplayStyle.Flex;
            // アバターを出している間は、見出しの下の文字（「ELF-MN1 に表示しています」）を出さない。アバターを描く領域の上端に重なるため。
            subtitle.style.display = list ? DisplayStyle.Flex : DisplayStyle.None;
            captions.style.display = list ? DisplayStyle.None : DisplayStyle.Flex;
            listArea.style.display = list ? DisplayStyle.Flex : DisplayStyle.None;
            panel.EnableInClassList("companion--connected", list);
            // 会話の一覧を出している間は、ELF-MN1 を見ている間の端末の画面を眩しくしないよう、App UI のダークのテーマにする。
            panel.theme = list ? "dark" : "light";
            // 接続中は Panel の地の色が変わるので、一覧の上端のフェードを、変わった後の地の色で塗り直す。
            panel.schedule.Execute(PaintListFade);

            if (history != null) Patch(history.contentContainer, Rows(true));
            if (list)
            {
                var column = conversation.contentContainer;
                // 最下部への追従は、column の GeometryChangedEvent（EndFollower）が行う。
                Patch(column, Rows(false));
            }
            else
            {
                UpdateCaption();
            }
        }

        // 声を作れなかった失敗で、返答の文を出せている間。吹き出しは返答の全文を出し、失敗は状態の文字（Render）で知らせる。
        bool VoiceFailed => State.ErrorMessage != null && State.ErrorKeepsReply && captionIsAvatar && !string.IsNullOrEmpty(captionSource);

        public enum CaptionKind
        {
            // 認識の途中の文。
            Hearing,
            User,
            Avatar,
            // 声の無い文（失敗の文と、声を作れなかった返答の全文）。
            Silent,
        }

        public readonly struct Caption
        {
            // Id は、発言と返答の文ごとに増える。同じ文が続いても、別の字幕だと分かる。Progress は、文の音声が鳴った割合。
            public readonly int Id;
            public readonly CaptionKind Kind;
            public readonly string Text;
            public readonly float Progress;

            public Caption(int id, CaptionKind kind, string text, float progress) => (Id, Kind, Text, Progress) = (id, kind, text, progress);
        }

        // 字幕に出す文。端末の画面の吹き出しと、ELF-MN1 の中の字幕（ElfInfo）が読む。
        //   失敗の文があればそれ、利用者が話している間は認識中の文、そうでなければ最後の文。
        public Caption CurrentCaption()
        {
            // 声を作れなかった失敗は、返答の文を出せるので、エラーの文に替えず、返答の文を出す（返事は文字で表示する）。
            // 返答の文は OnSayStart（声の合成の前）で受けているので、声が作れなくても captionSource に入っている。
            var voiceFailed = VoiceFailed;
            var failed = State.ErrorMessage != null && !voiceFailed;
            var listening = !string.IsNullOrEmpty(hearingText);
            // 声が無いと、文が次々に置き換わり、各文が一瞬しか出ないので、声を作れないときは、ここまでの返答の全文を出す。
            var lastMessage = State.Conversation.Count > 0 ? State.Conversation[^1] : null;
            var fullReply = voiceFailed && lastMessage != null && lastMessage.Speaker == CompanionState.Speaker.Avatar ? lastMessage.Text : captionSource;
            var source = failed ? State.ErrorMessage : listening ? hearingText : voiceFailed ? fullReply : captionSource;
            var kind = failed ? CaptionKind.Silent : listening ? CaptionKind.Hearing : voiceFailed ? CaptionKind.Silent : captionIsAvatar ? CaptionKind.Avatar : CaptionKind.User;
            return new Caption(captionId, kind, source, captionClipLength > 0f ? (Time.time - captionClipStartedAt) / captionClipLength : 0f);
        }

        // 字幕の吹き出し 1 本の中身を決める。認識中の文は末尾 2 行、失敗の文は全文を出す。
        //   返答の文は 2 行ずつのページに分け、その文の音声の長さを文字数で割り振って順に切り替える。
        //   音声の長さが来るまでは先頭のページを出す。
        void UpdateCaption()
        {
            if (displayConnected || captionPill == null) return;
            var caption = CurrentCaption();
            var source = caption.Text;
            var failed = State.ErrorMessage != null && !VoiceFailed;
            captionPill.style.display = string.IsNullOrEmpty(source) ? DisplayStyle.None : DisplayStyle.Flex;
            captionPill.EnableInClassList("companion-caption--error", failed);
            if (string.IsNullOrEmpty(source)) return;
            var width = captions.contentRect.width;
            if (width <= 0) return;
            var limit = BubbleLimit(captionPill, width);
            var inner = limit - captionPill.resolvedStyle.paddingLeft - captionPill.resolvedStyle.paddingRight;
            string shown;
            if (caption.Kind == CaptionKind.Avatar)
            {
                if (pagedText != source || !Mathf.Approximately(pagedWidth, inner) || !Mathf.Approximately(pagedFontSize, captionText.resolvedStyle.fontSize))
                {
                    pages = SplitPages(source, inner);
                    pagedText = source;
                    pagedWidth = inner;
                    pagedFontSize = captionText.resolvedStyle.fontSize;
                }
                var page = 0;
                if (pages.Count > 1 && captionClipLength > 0f)
                {
                    var progress = caption.Progress * source.Length;
                    var end = 0;
                    for (; page < pages.Count - 1; page++)
                    {
                        end += pages[page].Length;
                        if (progress < end) break;
                    }
                }
                shown = pages[page];
            }
            else if (caption.Kind == CaptionKind.Silent)
            {
                // 失敗の文は何が失敗したかを伝えるので、末尾 2 行に切らず、全文を出す。声が無いので、返答の文もページを切り替える
                // 音声の長さが無い。全文を出す。
                shown = source;
            }
            else
            {
                shown = Tail(source, inner);
            }
            if (captionText.text != shown)
            {
                captionText.text = shown;
                FitToText(captionText);
            }
            captionPill.style.maxWidth = limit;
            if (caption.Kind == CaptionKind.Silent) captionText.style.maxHeight = StyleKeyword.None;
            else captionText.style.maxHeight = CaptionHeight(inner);
        }

        float CaptionHeight(float inner) => LineHeight(inner) * 2f + 1f;

        float LineHeight(float inner)
        {
            return captionText.MeasureTextSize("あ", inner, VisualElement.MeasureMode.AtMost, 0, VisualElement.MeasureMode.Undefined).y;
        }

        // MeasureTextSize は、行の頭に置けない文字かどうかを、前に測った別の文の文字で判断することがある（Unity 6000.3.30f1 の
        // TextGenerator.CalculatePreferredValues が、まだ書いていない次の文字を読む）。描くときより行が少なくなり、文の上下が切れる。
        // 同じ文を先に 1 度測ると、次の文字が正しくなる。
        static Vector2 Measure(TextElement element, string text, float width, VisualElement.MeasureMode mode)
        {
            element.MeasureTextSize(text, 0, VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined);
            return element.MeasureTextSize(text, width, mode, 0, VisualElement.MeasureMode.Undefined);
        }

        bool FitsInTwoLines(string text, float inner)
        {
            var height = Measure(captionText, text, inner, VisualElement.MeasureMode.AtMost).y;
            return height <= CaptionHeight(inner);
        }

        // 末尾の 2 行に収まる最長の接尾辞（Apple のライブキャプションと同じ）。
        string Tail(string text, float inner)
        {
            var low = 0;
            var high = text.Length - 1;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (FitsInTwoLines(text.Substring(mid), inner)) high = mid;
                else low = mid + 1;
            }
            return text.Substring(low).TrimStart();
        }

        // UI Toolkit の禁則処理は 1 つの Text の中の改行にしか効かないので、ページの境目は、TextMesh Pro が公開している同じ禁則の文字で決める。
        // その表は「…」「‥」「—」を行の末尾に来ない文字に入れているので、そのまま使うと「…」の前まで戻り、次のページが「…」から始まる。
        // この 3 字は、前の文字から離さず、後ろで分ける。
        // end から前に戻り、次のページの先頭に「。」や「」」が来ず、このページの末尾に「「」が来ない位置を返す。無ければ end のままにする。
        static int LineBreakBefore(string text, int start, int end)
        {
            var rules = TMPro.TMP_Settings.linebreakingRules;
            for (var i = end; i > start && i < text.Length; i--)
                if (!IsDash(text[i]) && !rules.followingCharacters.Contains(text[i])
                    && (IsDash(text[i - 1]) || !rules.leadingCharacters.Contains(text[i - 1]))) return i;
            return end;

            static bool IsDash(char c) => c is '…' or '‥' or '—';
        }

        List<string> SplitPages(string text, float inner)
        {
            var result = new List<string>();
            var start = 0;
            while (start < text.Length)
            {
                var low = 1;
                var high = text.Length - start;
                while (low < high)
                {
                    var mid = (low + high + 1) / 2;
                    if (FitsInTwoLines(text.Substring(start, mid), inner)) low = mid;
                    else high = mid - 1;
                }
                low = LineBreakBefore(text, start, start + low) - start;
                result.Add(text.Substring(start, low));
                start += low;
            }
            return result;
        }

        // 会話の一覧の行。「これまでの会話」では、最初の会話、前の会話から 15 分以上あいた会話、日付が替わった会話の上に、日付と時刻を
        // 中央に出す（iPhone の「メッセージ」のレイアウト）。
        List<(string variant, string text)> Rows(bool times)
        {
            var rows = new List<(string variant, string text)>();
            System.DateTime? last = null;
            foreach (var m in State.Conversation)
            {
                if (times && (last is not { } before || m.At - before >= System.TimeSpan.FromMinutes(15) || m.At.Date != before.Date)) rows.Add(("time", TimeLabel(m.At)));
                last = m.At;
                rows.Add((m.Speaker == CompanionState.Speaker.User ? "user" : null, m.Text));
            }
            if (!string.IsNullOrEmpty(hearingText)) rows.Add(("user", hearingText));
            if (State.ErrorMessage != null) rows.Add(("error", State.ErrorMessage));
            return rows;
        }

        static string TimeLabel(System.DateTime at)
        {
            var days = (System.DateTime.Today - at.Date).Days;
            return $"{(days == 0 ? "今日" : days == 1 ? "昨日" : $"{at.Month}月{at.Day}日")} {at:H:mm}";
        }

        // 接続中の一覧は件数に上限が無いので、Fill のように全部を作り直すと、途中経過 1 回の処理量が件数に比例する。
        // 変わった行だけを書き換える。行の種類（Bubble の variant）は吹き出しの userData に持たせて比べる。
        bool Patch(VisualElement container, List<(string variant, string text)> wanted)
        {
            var changed = false;
            for (var i = 0; i < wanted.Count; i++)
            {
                var (variant, text) = wanted[i];
                if (i < container.childCount && (string)container[i].userData == variant)
                {
                    var message = container[i].Q<Text>();
                    if (message.text == text) continue;
                    message.text = text;
                    // 前の文で設定した minWidth が残るので、文が短くなって要素の大きさが変わらないと GeometryChangedEvent が
                    // 来ず、吹き出しの幅が、前の文に合わせた値のまま残る。
                    FitToText(message);
                }
                else
                {
                    if (i < container.childCount) container.RemoveAt(i);
                    container.Insert(i, Bubble(text, variant));
                }
                changed = true;
            }
            while (container.childCount > wanted.Count)
            {
                container.RemoveAt(container.childCount - 1);
                changed = true;
            }
            return changed;
        }

        // 吹き出し 1 本（見た目は UI/CompanionScreen.uss の companion-bubble とその変種 --user、--error）。
        // 並べ方は replika-1 の、相手が左、利用者が右。
        static VisualElement Bubble(string text, string variant)
        {
            // 影は付けない。App UI の elevation の影は角丸に沿わず、明るい地の上で四角い帯に見える。
            // App UI の ExVisualElement は使わない。影と縁取りを使わなくても、1 つにつき 1 枚の RenderTexture を確保し、パネルから外すまで
            // 解放しないためである。接続中の一覧は、件数に上限が無く、隠しても外さないので、話すたびに描画のメモリが増え続けた（PC のエディターで、
            // 会話 1 回に約 0.9 MB）。角丸、地の色、縁は、UI Toolkit の標準のスタイルだけで描ける。
            var bubble = new VisualElement { userData = variant };
            bubble.AddToClassList("companion-bubble");
            if (variant != null) bubble.AddToClassList("companion-bubble--" + variant);
            bubble.style.alignSelf = variant == "user" ? Align.FlexEnd : variant == "time" ? Align.Center : Align.FlexStart;
            // 文字の大きさは、製品の吹き出しの文字（replika-1、replika-ipad-1 で約 20pt）にいちばん近い App UI の大きさ。
            var message = new Text(text) { size = variant == "time" ? TextSize.M : TextSize.XXL };
            message.AddToClassList("companion-bubble__text");
            message.RegisterCallback<GeometryChangedEvent>(_ => FitToText(message));
            bubble.Add(message);
            return bubble;
        }

        // UI Toolkit は、文字の幅を測った値（MeasureTextSize）を画素の格子に丸めて要素の幅にする。丸めた幅は、
        // 行を組むときに要る幅より最大 1 画素狭くなりうるので、1 行に収まる短い文でも最後の 1 文字が次の行に落ちた
        // （「いいね、それにする。」が、測った幅 160.50、割り当てた幅 160.50 で 2 行になった）。測った幅に 1 画素を
        // 足した幅を、吹き出しの内側の上限を超えない範囲で、文字の最小の幅にする。
        // 幅は、内側の上限を渡して AtMost で測る。Undefined で測ると、折り返さない 1 行の幅が返るので、折り返す文では
        // 最小の幅が上限の値になり、吹き出しが折り返した行の幅まで縮まなかった（文字の右に 1 文字分以上の空きが残った）。
        // あわせて、吹き出しに maxWidth を当てる。値は、欄の幅の 8 割と 350pt で、小さいほうを使う。接続中の一覧では、
        // 相手の返答（variant が null）を地の文字としてカラムの幅いっぱいに置くので、maxWidth を当てない。
        static void FitToText(TextElement message)
        {
            var bubble = message.parent;
            // 欄は bubble.parent ではなく hierarchy.parent で読む。ScrollView の中の要素の parent（論理的な親）は、
            // ScrollView 自身になることがあり、欄（contentContainer）の左右の padding を含まない幅になる（iPhone 14 Plus の履歴で、
            // 上限が欄の幅 364pt の 8 割ではなく、428pt の 8 割になった）。
            var column = bubble.hierarchy.parent;
            // Patch は、レイアウトの前（display: none から戻した直後）にも呼ぶ。幅が 0 の間は計算せず、そのあとの
            // GeometryChangedEvent で計算する。
            if (column == null || column.contentRect.width <= 0) return;
            // 接続中の一覧の相手の返答は、吹き出しの上限を当てず、欄の幅いっぱいで折り返す。
            var plain = bubble.userData == null && column.ClassListContains("companion-conversation__column");
            var limit = plain ? column.contentRect.width : BubbleLimit(bubble, column.contentRect.width);
            if (!plain && !Mathf.Approximately(bubble.resolvedStyle.maxWidth.value, limit)) bubble.style.maxWidth = limit;
            var inner = limit - bubble.resolvedStyle.paddingLeft - bubble.resolvedStyle.paddingRight;
            var measured = Measure(message, message.text, inner, VisualElement.MeasureMode.AtMost);
            var width = Mathf.Min(measured.x + 1f / message.scaledPixelsPerPoint, inner);
            // レイアウトの計算も Measure に書いた誤りを含み、行を多く数えることも少なく数えることもあるので、高さを決めて渡す。
            message.style.height = measured.y;
            if (Mathf.Approximately(message.resolvedStyle.minWidth.value, width)) return;
            message.style.minWidth = width;
        }

        // アバターのタップを、カメラの映像の中の位置（左下が原点の 0〜1）にして AvatarTouch に渡す。映像は ScaleToFit で
        // 領域の中ほどに置かれるので、帯の部分のタップは無視する。話している間と考えている間は、身振りが返答のものと重なるので反応しない。
        void OnAvatarDown(Draggable draggable)
        {
            multiTouchSinceDown = TouchCount >= 2;
            rotatedSinceDown = Vector2.zero;
            if (multiTouchSinceDown)
            {
                ConfirmUnfinishedTap();
                return;
            }
            var now = Time.realtimeSinceStartup;
            if (doubleTap.Down(draggable.position, now) == DoubleTapZoomGesture.DownResult.DoubleTapDown)
            {
                doubleTapStartZoom = fit.Zoom;
                return;
            }
            // 1 回目のタップの確定待ちで、ダブルタップに収まらない指なら、先のタップをここで確定する。
            FlushPendingTap(true);
        }

        // 1 本指のドラッグ。横で左右に回し、縦で上下に傾ける（three.js の OrbitControls の rotateSpeed の既定値 1 と同じ、
        // 指の動きの距離 ÷ 領域の高さ × 360 度）。2 本目の指を置いたあとは、指を離すまで、ズームと移動に任せる。
        // ダブルタップから続けたドラッグは、回さずにズームする（上へ動かすとズームイン）。
        void OnAvatarDrag(Draggable draggable)
        {
            if (multiTouchSinceDown || TouchCount >= 2 || fit == null) return;
            var height = avatarView.contentRect.height;
            if (height <= 0f) return;
            if (doubleTap.Active)
            {
                switch (doubleTap.Move(draggable.position, height, out var ratio))
                {
                    case DoubleTapZoomGesture.MoveResult.Zoom:
                        fit.Zoom = doubleTapStartZoom * ratio;
                        break;
                    case DoubleTapZoomGesture.MoveResult.Abandoned:
                        // 横へ動かした。ダブルタップではないので、1 回目のタップを確定し、ここまでの動きも含めて回す。
                        ConfirmTap(doubleTap.PendingTapPosition);
                        rotatedSinceDown = draggable.deltaStartPos;
                        fit.Orbit(-360f * draggable.deltaStartPos.x / height);
                        fit.Tilt(360f * draggable.deltaStartPos.y / height);
                        break;
                }
                return;
            }
            rotatedSinceDown += draggable.deltaPos;
            fit.Orbit(-360f * draggable.deltaPos.x / height);
            fit.Tilt(360f * draggable.deltaPos.y / height);
        }

        // 動かさずに指を離したら、タップとして扱う（Draggable の threshold を超えて動くと hasMoved になる）。
        // ダブルタップの 1 回目かを見分けるため、タップの確定を DoubleTapZoomGesture.DoubleTapTimeout（300 ms）待つ。
        void OnAvatarUp(Draggable draggable)
        {
            fit.EndViewGesture();
            if (multiTouchSinceDown)
            {
                ConfirmUnfinishedTap();
                return;
            }
            var now = Time.realtimeSinceStartup;
            var wasZooming = doubleTap.Active;
            switch (doubleTap.Up(draggable.position, now, draggable.hasMoved))
            {
                case DoubleTapZoomGesture.UpResult.Tapped:
                    avatarView.schedule.Execute(() => FlushPendingTap(false)).StartingIn((long)(DoubleTapZoomGesture.DoubleTapTimeout * 1000f) + 20);
                    break;
                case DoubleTapZoomGesture.UpResult.DoubleTapWithoutDrag:
                    Debug.Log("[CompanionScreen] 1 本指の操作: ダブルタップ（動かさず離した）。2 回目をタップとして扱う");
                    OnAvatarTap(draggable.position);
                    break;
                case DoubleTapZoomGesture.UpResult.ZoomEnded:
                    Debug.Log($"[CompanionScreen] 1 本指の操作: ダブルタップのズーム、ズーム {doubleTapStartZoom:F2}→{fit.Zoom:F2}");
                    break;
                default:
                    if (draggable.hasMoved && !wasZooming)
                        Debug.Log($"[CompanionScreen] 1 本指の操作: 回転、指の動き ({rotatedSinceDown.x:F0}, {rotatedSinceDown.y:F0}) pt");
                    break;
            }
        }

        // 確定待ちのタップを確定する。force でなければ、ダブルタップの待ち時間が過ぎているときだけ。
        void FlushPendingTap(bool force)
        {
            if (fit == null || !doubleTap.Flush(Time.realtimeSinceStartup, force, out var position)) return;
            ConfirmTap(position);
        }

        void ConfirmTap(Vector2 position)
        {
            Debug.Log("[CompanionScreen] 1 本指の操作: タップ");
            OnAvatarTap(position);
        }

        // 指が 2 本になった。ダブルタップを取り消し、確定していなかった 1 回目のタップは、ここで確定する（消さない）。
        void ConfirmUnfinishedTap()
        {
            if (doubleTap.Cancel(out var position)) ConfirmTap(position);
        }

        // App UI の Panel が PinchGestureEvent を送った回数と、送った先の要素を数える（ズームは TwoFingerViewGesture が行う）。
        // 実機（ビルド 627）では、この出来事が avatarView に届かなかった。どこで止まったかを、2 本指の操作の終わりのログで決める。
        void OnPanelPinch(PinchGestureEvent evt)
        {
            diagPanelPinchEvents++;
            diagPinchTarget = Describe(evt.target as VisualElement);
        }

        static string Describe(VisualElement element)
        {
            if (element == null) return "なし";
            return string.IsNullOrEmpty(element.name) ? element.GetType().Name : $"{element.GetType().Name}#{element.name}";
        }

        // Input.touches の位置を渡して、ズームと移動を適用する。App UI 2.3.3 には移動のジェスチャーの認識が無く、PinchGestureEvent は
        // ビルド 627 の実機で一度も来なかった（Sentry のログ）ので、どちらも自前で求める。
        void UpdateTwoFingerPan()
        {
            if (injectedTouches != null)
            {
                ApplyTouches(injectedTouches);
                return;
            }
            var touches = Input.touches;
            var positions = new Vector2[touches.Length];
            for (var i = 0; i < touches.Length; i++) positions[i] = touches[i].position;
            ApplyTouches(positions);
        }

        // エディタでは実機のタッチを出せないので、検証が指の位置の列を毎フレームここへ入れる。null なら Input.touches を読む。
        internal IReadOnlyList<Vector2> injectedTouches;
        int TouchCount => injectedTouches?.Count ?? Input.touchCount;

        // 指の位置（画面のピクセル、原点は左下）の列を受けて、視点を動かす。
        internal void ApplyTouches(IReadOnlyList<Vector2> positions)
        {
            var was = twoFingers.HasTwoFingers;
            var usable = fit != null && avatarView != null && avatarView.resolvedStyle.display != DisplayStyle.None;
            var has = twoFingers.Update(usable ? positions : null);
            if (!has)
            {
                if (was && !twoFingersIgnored && fit != null) FinishTwoFingers();
                twoFingersIgnored = false;
                return;
            }
            if (!was) BeginTwoFingers(positions);
            if (twoFingersIgnored) return;
            multiTouchSinceDown = true;
            if (Unity.AppUI.Core.AppUIInput.pinchGestureChangedThisFrame) diagAppUiChangedFrames++;
            if (twoFingers.CurrentMode == TwoFingerViewGesture.Mode.Pinch) fit.Zoom = startZoom * twoFingers.Ratio;
            else if (twoFingers.PanDelta != Vector2.zero)
            {
                // 画面の座標は上が正なので、Panel の座標（下が正）に直す。
                var delta = twoFingers.PanDelta / avatarView.scaledPixelsPerPoint;
                fit.Pan(delta.x, -delta.y, avatarView.contentRect.height);
            }
        }

        Vector2 ToPanelPoint(Vector2 screen) => RuntimePanelUtils.ScreenToPanel(panel.panel, new Vector2(screen.x, Screen.height - screen.y));

        // 指が 2 本になったフレーム。どちらかの指の下が avatarView でなければ（ヘッダー、下の欄のボタン、アバターの上に重なる Tray）、
        // この操作は無視する。avatarView は Panel いっぱいに置くので、領域の中かでは見分けられず、Pick で選ばれる要素を見る。
        void BeginTwoFingers(IReadOnlyList<Vector2> positions)
        {
            (diagAppUiChangedFrames, diagPanelPinchEvents, diagPinchTarget) = (0, 0, "なし");
            startZoom = fit.Zoom;
            var pickedFirst = panel.panel.Pick(ToPanelPoint(positions[0]));
            diagPickedUnderFinger = Describe(pickedFirst);
            twoFingersIgnored = pickedFirst != avatarView || panel.panel.Pick(ToPanelPoint(positions[1])) != avatarView;
            if (!twoFingersIgnored) ConfirmUnfinishedTap();
        }

        // 指が 2 本でなくなったフレーム。操作を終えて、App UI の経路の診断を 1 行で出す。会話の本文と認識した文字は含まない。
        void FinishTwoFingers()
        {
            fit.EndViewGesture();
            var mode = twoFingers.CurrentMode switch { TwoFingerViewGesture.Mode.Pinch => "ピンチ", TwoFingerViewGesture.Mode.Pan => "移動", _ => "未定" };
            Debug.Log($"[CompanionScreen] 2 本指の操作: {mode}、{twoFingers.Frames} フレーム、指の間隔 {twoFingers.StartDistanceValue:F0}→{twoFingers.Distance:F0} px、"
                + $"ズーム {startZoom:F2}→{fit.Zoom:F2}、指の下の要素 {diagPickedUnderFinger}、App UI のピンチの変化 {diagAppUiChangedFrames} フレーム、"
                + $"PinchGestureEvent {diagPanelPinchEvents} 回（送られた要素 {diagPinchTarget}）");
        }

        void RefreshViewReset()
        {
            if (viewReset != null) viewReset.style.display = fit.ViewModified ? DisplayStyle.Flex : DisplayStyle.None;
        }

        void OnAvatarTap(Vector2 position)
        {
            if (avatarTouch == null || State.Current != CompanionState.Phase.Listening || !string.IsNullOrEmpty(hearingText)) return;
            var area = avatarView.contentRect;
            if (displayConnected)
            {
                // 接続中は、操作面の全体を ELF-MN1 のパネルに伸ばして当てる（端末の画面のカメラは、ELF-MN1 のパネルと同じ構図で置いてある）。
                if (area.width <= 0f || area.height <= 0f) return;
                var point = (Vector2)avatarView.WorldToLocal(position);
                if (!area.Contains(point)) return;
                avatarTouch.Tap(new Vector2(point.x / area.width, 1f - point.y / area.height));
                return;
            }
            var texture = avatarView.image;
            if (texture == null) return;
            var scale = Mathf.Min(area.width / texture.width, area.height / texture.height);
            var size = new Vector2(texture.width, texture.height) * scale;
            var shown = new Rect(area.center - size / 2f, size);
            var local = (Vector2)avatarView.WorldToLocal(position);
            if (!shown.Contains(local)) return;
            var viewport = new Vector2((local.x - shown.x) / shown.width, 1f - (local.y - shown.y) / shown.height);
            avatarTouch.Tap(viewport);
        }

        // アバターの領域に収まる、パネルと同じ縦横比の大きさで、カメラが描く RenderTexture を作り直す。
        void ResizeAvatarTexture()
        {
            // RenderTexture は領域いっぱいの大きさにし、カメラの視野を領域の縦横比へ広げる（SrdViewSpaceFit.ScreenViewAspect）。パネルの縦横比で
            // 作ると、領域が横に広いとき、左右に灰色の余白ができた。
            if (displayConnected)
            {
                // 接続中は描かない。端末の画面のカメラは、タップを当てる向きのために、ELF-MN1 のパネルと同じ縦横比（0）の視野で置く。
                fit.ScreenViewAspect = 0f;
                fit.ScreenTopInset = 0f;
                avatarView.image = null;
                return;
            }
            var size = avatarView.contentRect.size * avatarView.scaledPixelsPerPoint;
            var width = Mathf.RoundToInt(size.x);
            var height = Mathf.RoundToInt(size.y);
            if (width <= 0 || height <= 0) return;
            fit.ScreenViewAspect = (float)width / height;
            // 見出しの下端が、アバターを描く領域の上端から何割下にあるか（SrdViewSpaceFit が、頭の上端の位置を、見出しの下端から測るため）。
            // 領域は画面いっぱいで、見出しがその上に重なる。
            fit.ScreenTopInset = headerView != null && headerView.layout.height > 0f && avatarView.layout.height > 0f
                ? Mathf.Clamp01((headerView.worldBound.yMax - avatarView.worldBound.yMin) / avatarView.worldBound.height) : 0f;
            var current = screenCamera.targetTexture;
            if (current != null && current.width == width && current.height == height) return;
            screenCamera.targetTexture = null;
            if (current != null)
            {
                current.Release();
                Destroy(current);
            }
            var texture = new RenderTexture(width, height, 24);
            screenCamera.targetTexture = texture;
            avatarView.image = texture;
        }

        // 欄の幅が変わったとき（端末を回したとき）に、吹き出しの幅の上限を付け直す。
        static void FitBubbles(VisualElement container)
        {
            foreach (var bubble in container.Children()) FitToText(bubble.Q<Text>());
        }

        // 一覧の高さは吹き出しを足すたびに変わり、そのたびにこの出来事が来る。幅を比べないと、1 本足すたびに全部の
        // 吹き出しを測り直し、Patch で件数に比例する処理を避けた目的に反する。
        static void RefitOnWidthChange(GeometryChangedEvent evt, VisualElement container)
        {
            if (evt.oldRect.width == evt.newRect.width) return;
            FitBubbles(container);
        }

        // 「ポモドーロを始める」で開く設定。Chill with You の始める前の画面（Loop、Work、Break を上下の矢印で選ぶ）と同じ 3 つを、App UI の
        // AlertDialog に、Stepper（上下で増減する）と値の文字を並べて置く。長い休憩は固定にする。
        void OpenPomodoroSettings()
        {
            if (routine == null) return;
            var (focus, rest, cycles) = routine.PomodoroSetting;
            var dialog = new AlertDialog { title = "ポモドーロを始める", variant = AlertSemantic.Default };
            // 取り組む項目を選ぶ（Todoist の Pomodoro の連携と Focus To-Do の、項目を選んで始める方式）。決めずに始めると、アバターが何をするかを尋ねる。
            var todos = work.Todos.ToArray();
            var choices = todos.Select(t => t.Title).Prepend("決めない").ToArray();
            var todo = System.Array.IndexOf(todos, work.Current) + 1;
            if (todos.Length > 0)
            {
                var dropdown = new Dropdown(choices, (item, i) => item.label = choices[i], defaultIndices: new[] { todo });
                dropdown.AddToClassList("companion-setting__choice");
                dropdown.RegisterValueChangedCallback(e => todo = e.newValue.First());
                var name = new Text("やること") { size = TextSize.M };
                name.AddToClassList("companion-setting__name");
                var row = new VisualElement();
                row.AddToClassList("companion-setting");
                row.Add(name);
                row.Add(dropdown);
                dialog.Add(row);
            }
            dialog.Add(SettingRow("集中（分）", focus, AvatarRoutine.FocusRange, v => focus = v));
            dialog.Add(SettingRow("休憩（分）", rest, AvatarRoutine.BreakRange, v => rest = v));
            dialog.Add(SettingRow("回数", cycles, AvatarRoutine.CycleRange, v => cycles = v));
            dialog.SetPrimaryAction(1, "始める", () =>
            {
                work.SetCurrent(todo == 0 ? null : todos[todo - 1].Id);
                routine.StartPomodoro((focus, rest, cycles));
            });
            dialog.SetCancelAction(2, "キャンセル");
            Modal.Build(panel, dialog).Show();
        }

        static VisualElement SettingRow(string label, int initial, (int min, int max) range, System.Action<int> onChanged)
        {
            var row = new VisualElement();
            row.AddToClassList("companion-setting");
            var name = new Text(label) { size = TextSize.M };
            name.AddToClassList("companion-setting__name");
            var number = new Text(initial.ToString()) { size = TextSize.M };
            number.AddToClassList("companion-setting__value");
            // App UI の Stepper の value は、いまの値ではなく、押した向き（増やすなら 1、減らすなら -1）なので、いまの値はここで数える。
            var current = initial;
            var stepper = new Stepper();
            stepper.RegisterValueChangedCallback(evt =>
            {
                current = Mathf.Clamp(current + evt.newValue, range.min, range.max);
                number.text = current.ToString();
                onChanged(current);
            });
            row.Add(name);
            row.Add(number);
            row.Add(stepper);
            return row;
        }

        void OpenPomodoroMenu()
        {
            if (routine == null || !routine.PomodoroActive) return;
            // 右端をそろえる理由は、OpenMenu と同じ。
            var menu = MenuBuilder.Build(pomodoroWidget).SetPlacement(PopoverPlacement.BottomEnd);
            menu.AddAction(0, routine.PomodoroPaused ? "再開" : "一時停止", routine.PomodoroPaused ? "play" : "pause", _ => routine.TogglePause());
            menu.AddAction(1, "ポモドーロを終える", "stop", _ => routine.TogglePomodoro());
            menu.Show();
        }

        void OpenMenu(VisualElement anchor)
        {
            // メニューの右端を「…」のボタンの右端にそろえる。App UI の既定の配置（ボタンの左端から右へ広げ、画面の端の
            // 8px 手前に収める）は、セーフエリアを見ないので、iPhone の横向きで、メニューの右端のスクロールバーが Dynamic Island に隠れる。
            var menu = MenuBuilder.Build(anchor).SetPlacement(PopoverPlacement.BottomEnd);
            // 関連する項目ごとに区切り線で分ける（Apple の HIG の Menus の Organization と、iPhone の「メモ」の「…」のメニュー。区切りは App UI の
            // MenuDivider）。上から、読み返すもの、一緒に過ごすもの、設定。
            // 接続中の会話の一覧は、触れても動かさず最新に追従するので、過去の会話は、ここから開く。
            menu.AddAction(0, "これまでの会話", "chat-circle-text", _ => OpenHistory());
            menu.AddAction(6, "日記", "book-open", _ => OpenDiary());
            menu.AddAction(7, "やることと成長", "list-checks", _ => ShowInTray(new WorkView(work, panel, ColumnMaxWidth)));
            menu.AddDivider();
            menu.AddAction(4, "音楽と環境音", "music-notes", _ => OpenAmbience());
            menu.AddAction(7, dance.Active ? "ダンスをやめる" : "ダンス", "person-arms-spread", _ => { if (dance.Active) dance.Stop("メニュー"); else OpenDance(); });
            // 始めるのも終えるのも利用者（VPet-Simulator の WorkTimer.Start と Stop、Focus Friend の「Focus!」と同じ）。モードの間は、同じ位置の項目を替える。
            if (routine != null) menu.AddAction(3, routine.PomodoroActive ? "ポモドーロを終える" : "ポモドーロを始める", "timer", _ => { if (routine.PomodoroActive) routine.TogglePomodoro(); else OpenPomodoroSettings(); });
            menu.AddDivider();
            menu.AddAction(1, "声", "user-sound", _ => OpenVoices());
            if (listener.WakeWordAvailable) menu.AddAction(8, "聞き取り方", "ear", _ => OpenListeningMode());
            if (outfits.Length >= 2) menu.AddAction(2, "服装", "t-shirt", _ => OpenOutfits());
            menu.AddAction(5, "ELF-MN1 の時計と字幕", "clock", _ => OpenElfInfo());
            // App UI の Menu は高さの上限を持たず、iPhone を横向きにすると、下の項目が画面の外に出る。中身は ScrollView なので、ボタンの下から
            // セーフエリアの下端までに収め、残りはスクロールで出す。引く値は、Popover と Menu の余白（上下で 24px）と、端との間隔。開いている
            // 間に端末を回したときも計算し直す（合図を dock で受ける理由は ShowInTray に書いた）。
            void Fit() => menu.currentMenu.style.maxHeight = safeArea.worldBound.yMax - safeArea.resolvedStyle.paddingBottom - anchor.worldBound.yMax - 32f;
            EventCallback<GeometryChangedEvent> refit = _ => Fit();
            Fit();
            dock.RegisterCallback(refit);
            menu.dismissed += (_, _) => dock.UnregisterCallback(refit);
            menu.Show();
        }

        // 服の一覧。声の一覧と同じく、Tray に RadioGroup と Radio で出す。行を押したら、その場で着せ替えて保存する。
        // 服の表示を変えるだけで音声に関わらないので、返答と聞き取りは止めない。ルームウェアを着ている間は、一覧の下に、見た目の
        // スイッチ（へそ出し、短パンおろし、メガネ。OutfitToggles）を、App UI の Toggle で出す（iOS の設定の、一覧とスイッチを並べる形）。
        // いちばん下に、胸の大きさ（BustSize）のスライダーを出す。
        void OpenOutfits()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            // 子孫セレクターの照合は VisualElement.parent でたどり、一覧に足した要素の parent は contentContainer ではなく ScrollView になるので、
            // ScrollView に付ける。
            list.AddToClassList("companion-choices");
            var switches = new VisualElement();
            void RebuildSwitches()
            {
                switches.Clear();
                var items = Toggles?.Items;
                if (items == null || items.Count == 0) return;
                switches.Add(new Divider());
                foreach (var item in items)
                {
                    var toggle = new Toggle { label = item.label };
                    // Toggle の label は、幅の計算が内容より狭くなり、「短パンを下ろす」の最後の 1 字が折り返して、次の行に重なった。
                    // 折り返さないようにし、行の高さは Radio の行と同じにする。
                    toggle.Q(Toggle.labelUssClassName).style.whiteSpace = WhiteSpace.NoWrap;
                    toggle.style.minHeight = 40;
                    toggle.SetValueWithoutNotify(item.value);
                    toggle.RegisterValueChangedCallback(e => Toggles.Set(item.id, e.newValue ? 1f : 0f));
                    switches.Add(toggle);
                }
            }
            // 行が多いので、Tray が高くなりすぎないよう、行の高さは Radio の既定（Size.M、40px）にする。
            var group = new RadioGroup();
            foreach (var item in outfits)
            {
                var unlock = string.IsNullOrEmpty(item.unlock) ? null : WorkLevel.Find(item.unlock);
                var locked = unlock != null && unlock.Level > work.Level;
                var note = string.Join("　", new[] { item.note, locked ? $"レベル {unlock.Level} で使えます" : null }.Where(n => !string.IsNullOrEmpty(n)));
                var radio = ChoiceRow(item.label, item.id, note, Size.M);
                radio.SetEnabled(!locked);
                radio.clickable.clicked += () =>
                {
                    SelectOutfit(item);
                    RebuildSwitches();
                };
                group.Add(radio);
            }
            group.SetValueWithoutNotify(outfit?.id);
            list.Add(group);
            list.Add(switches);
            RebuildSwitches();
            if (Bust == null)
            {
                ShowInTray(list);
                return;
            }
            list.Add(new Divider());
            list.Add(BustRow());
            // スライダーの上から一覧をスクロールしたときなど、SliderFloat が ChangeEvent を送らずに値だけを変えることがあるので、閉じたときにも保存する。
            ShowInTray(list).dismissed += (_, _) => Bust.Save();
        }

        // 名前とスライダーの行。音楽と環境音の、環境音の行（OpenAmbience。Chill with You の「環境」）と同じ、名前が左、スライダーが右のレイアウトにする。
        // 環境音の行と違って、左にアイコンのボタンが無いので、名前の左の余白を無くし、区切り線とスイッチのある左端にそろえる。
        VisualElement BustRow()
        {
            var row = new VisualElement();
            row.AddToClassList("companion-sound");
            row.style.minHeight = 40;
            var name = new Text("胸の大きさ") { size = TextSize.M };
            name.AddToClassList("companion-sound__name");
            name.style.marginLeft = 0;
            var slider = new SliderFloat { lowValue = Percent(Bust.Min), highValue = Percent(Bust.Max), track = TrackDisplayType.On };
            slider.AddToClassList("companion-sound__slider");
            // 元の大きさ（100%）にちょうど戻せるよう、値を刻む。倍率のまま刻むと、float の誤差で、SliderFloat が最後の刻みを落とす。
            (slider.step, slider.restrictedValues) = (5f, RestrictedValuesPolicy.Step);
            // いまの値は、いつも行の右端に出す（ChatGPT の設定の行、Amazon Music の再生位置と同じ）。つまみの吹き出しだけでは、指を離すと値が消え、
            // 元の 100% に戻したかが分からない。
            var value = new Text { size = TextSize.M };
            // 幅は、2 桁と 3 桁で文字の幅が変わっても、操作中にスライダーが伸び縮みしない値にする。companion-setting__value は、右に Stepper が
            // 続く行のもので、右の余白が付き、値が行の右端からずれるので使わない。
            (value.style.minWidth, value.style.unityTextAlign, value.style.flexShrink) = (56, TextAnchor.MiddleRight, 0);
            void Show() => value.text = $"{Percent(Bust.Value):F0}%";
            Show();
            slider.SetValueWithoutNotify(Percent(Bust.Value));
            slider.RegisterValueChangingCallback(e =>
            {
                Bust.Set(e.newValue / 100f);
                Show();
            });
            slider.RegisterValueChangedCallback(e =>
            {
                Bust.Set(e.newValue / 100f);
                Show();
                Bust.Save();
            });
            row.Add(name);
            row.Add(slider);
            row.Add(value);
            return row;

            static float Percent(float size) => Mathf.Round(size * 100f);
        }

        // 音楽と環境音。上に、Spirit City の画面の下のプレーヤー（曲名と作者、前へ、再生と一時停止、次へ、音量）、下に、Chill with You の
        // 「環境」の一覧（丸いアイコンの入切と、音ごとの音量）を、App UI の IconButton、ActionButton、SliderFloat で並べる。曲の一覧は、
        // Chill with You の「プレイリスト」（1 曲ずつのカードに、再生のアイコン、曲名、作者）を、App UI の ListViewItem で並べる。
        void OpenAmbience()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");

            var player = new VisualElement();
            player.AddToClassList("companion-sound");
            var titles = new VisualElement();
            titles.AddToClassList("companion-sound__titles");
            var title = new Text { size = TextSize.L, primary = true };
            var artist = new Text { size = TextSize.S, primary = false };
            titles.Add(title);
            titles.Add(artist);
            var play = new IconButton("play", ambience.ToggleMusic) { primary = true };
            var tracks = new VisualElement();
            tracks.AddToClassList("companion-tracks");
            var rows = ambience.Tracks.Select(track =>
            {
                var row = new ListViewItem { title = track.title, subtitle = track.artist };
                row.AddToClassList("companion-track");
                row.optionsButton.style.display = DisplayStyle.None;
                var state = new Icon { iconName = "play", pickingMode = PickingMode.Ignore };
                row.leadingContainer.Add(state);
                row.AddManipulator(new Pressable(() => ambience.Play(track)));
                tracks.Add(row);
                return (track, row, state);
            }).ToArray();
            tracks.style.display = DisplayStyle.None;
            var open = new ActionButton { icon = "playlist", quiet = true, tooltip = "曲の一覧" };
            open.clicked += () =>
            {
                open.selected = !open.selected;
                tracks.style.display = open.selected ? DisplayStyle.Flex : DisplayStyle.None;
            };
            player.Add(open);
            player.Add(titles);
            player.Add(new IconButton("skip-back", () => ambience.Skip(-1)) { quiet = true, tooltip = "前の曲" });
            player.Add(play);
            player.Add(new IconButton("skip-forward", () => ambience.Skip(1)) { quiet = true, tooltip = "次の曲" });
            list.Add(player);
            var volume = new VisualElement();
            volume.AddToClassList("companion-sound");
            volume.Add(new Icon { iconName = "speaker-high" });
            volume.Add(VolumeSlider(ambience.MusicVolume, ambience.SetMusicVolume));
            list.Add(volume);
            list.Add(tracks);
            list.Add(new Divider());

            foreach (var sound in ambience.Sounds)
            {
                var row = new VisualElement();
                row.AddToClassList("companion-sound");
                var slider = VolumeSlider(ambience.VolumeOf(sound), v => ambience.SetVolume(sound, v));
                slider.SetEnabled(ambience.IsOn(sound));
                var toggle = new ActionButton { icon = sound.icon, accent = true, selected = ambience.IsOn(sound), tooltip = sound.label };
                toggle.AddToClassList("companion-sound__toggle");
                toggle.clicked += () =>
                {
                    ambience.SetOn(sound, !ambience.IsOn(sound));
                    toggle.selected = ambience.IsOn(sound);
                    slider.SetEnabled(ambience.IsOn(sound));
                };
                var name = new Text(sound.label) { size = TextSize.M };
                name.AddToClassList("companion-sound__name");
                row.Add(toggle);
                row.Add(name);
                row.Add(slider);
                list.Add(row);
            }

            void ShowMusic()
            {
                title.text = ambience.CurrentTrack.title;
                artist.text = ambience.CurrentTrack.artist;
                foreach (var (track, row, state) in rows)
                {
                    var current = track == ambience.CurrentTrack;
                    row.EnableInClassList("companion-track--current", current);
                    state.iconName = current && ambience.MusicPlaying ? "equalizer" : "play";
                }
                play.icon = ambience.MusicPlaying ? "pause" : "play";
                play.tooltip = ambience.MusicPlaying ? "一時停止" : "再生";
            }
            ShowMusic();
            ambience.MusicChanged += ShowMusic;
            ShowInTray(list).dismissed += (_, _) =>
            {
                ambience.MusicChanged -= ShowMusic;
                ambience.SaveVolumes();
            };
        }

        // 踊る曲の一覧。音楽の曲の一覧（OpenAmbience）と同じ行で並べ、選んだら閉じる。
        void OpenDance()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            var tracks = new VisualElement();
            tracks.AddToClassList("companion-tracks");
            Tray tray = null;
            foreach (var song in dance.Songs)
            {
                var row = new ListViewItem { title = song.title, subtitle = song.artist };
                row.AddToClassList("companion-track");
                row.optionsButton.style.display = DisplayStyle.None;
                row.leadingContainer.Add(new Icon { iconName = "play", pickingMode = PickingMode.Ignore });
                row.AddManipulator(new Pressable(() =>
                {
                    dance.Request(song);
                    tray.Dismiss();
                }));
                tracks.Add(row);
            }
            list.Add(tracks);
            // 声と服装の一覧と同じく、RadioGroup と Radio で 1 つ選ぶ。
            var framing = new RadioGroup();
            framing.AddToClassList("companion-choices");
            foreach (var (label, wide) in new[] { ("いまの大きさ", false), ("引いた構図", true) })
            {
                var radio = ChoiceRow(label, label);
                radio.clickable.clicked += () => AvatarDance.WideOn = wide;
                framing.Add(radio);
            }
            framing.SetValueWithoutNotify(AvatarDance.WideOn ? "引いた構図" : "いまの大きさ");
            list.Add(new Divider());
            list.Add(new Heading("踊る間の構図") { size = HeadingSize.XS });
            list.Add(framing);
            // ユニティちゃんライセンスの素材には、ライセンスのロゴを表示する。
            var logo = new Image { image = danceLicenseLogo, scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
            logo.AddToClassList("companion-license-logo");
            list.Add(logo);
            tray = ShowInTray(list);
        }

        void OpenElfInfo()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            Toggle Row(string label, bool on, System.Action<bool> changed)
            {
                var toggle = new Toggle { label = label };
                toggle.style.minHeight = 40;
                toggle.SetValueWithoutNotify(on);
                toggle.RegisterValueChangedCallback(e => changed(e.newValue));
                return toggle;
            }
            list.Add(Row("時計", ElfInfo.ClockOn, on => ElfInfo.ClockOn = on));
            list.Add(Row("字幕", ElfInfo.CaptionOn, on => ElfInfo.CaptionOn = on));
            ShowInTray(list);
        }

        SliderFloat VolumeSlider(float initial, System.Action<float> onChanging)
        {
            var slider = new SliderFloat { lowValue = 0f, highValue = 1f, track = TrackDisplayType.On };
            slider.AddToClassList("companion-sound__slider");
            slider.SetValueWithoutNotify(initial);
            slider.RegisterValueChangingCallback(e => onChanging(e.newValue));
            slider.RegisterValueChangedCallback(e =>
            {
                onChanging(e.newValue);
                ambience.SaveVolumes();
            });
            return slider;
        }

        void SelectOutfit(AvatarProfile.Outfit chosen)
        {
            if (outfit == chosen) return;
            Wear(chosen);
            PlayerPrefs.SetString(OutfitPrefsKey, chosen.id);
            PlayerPrefs.SetString(OutfitDefaultPrefsKey, avatarProfile.defaultOutfit);
            PlayerPrefs.Save();
            Debug.Log($"[Outfit] 服を選んだ: {chosen.id}（{chosen.label}{chosen.note}）");
        }

        // 声の一覧（ChatGPT の Settings > Voice、iPhone の設定 > Siri > 声 の、縦の一覧から 1 つ選ぶ型）を、履歴と同じ Tray に、
        // App UI の RadioGroup と Radio で出す（App UI の Navigation のサンプルの設定の画面と同じ組み方）。
        void OpenVoices()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            // 左右の余白と、縦のスクロールバーを出さないことは、履歴の Tray と同じ（App UI の sizing のトークン）。
            list.contentContainer.AddToClassList("companion-messages");
            list.Add(new Heading("声") { size = HeadingSize.M });
            var group = new RadioGroup();
            group.AddToClassList("companion-choices");
            foreach (var voice in voiceList.voices)
            {
                var radio = ChoiceRow(voice.name, voice.id, voice.description);
                // 選んでいる行をもう一度押しても値は変わらず ChangeEvent が来ないので、押すたびの知らせで試し聞きする。
                radio.clickable.clicked += () => SelectVoice(voice);
                group.Add(radio);
            }
            group.SetValueWithoutNotify(synthesizer.VoiceId);
            list.Add(group);
            ShowInTray(list);
        }

        // 1 つ選ぶ一覧の行。note があれば、iOS の一覧の行（UIListContentConfiguration.subtitleCell。題名の下に小さい説明）と同じく、label の
        // 下に出す。App UI の Radio には label しか無い（ListViewItem には title と subtitle があるが、選択の印が無い）ので、Radio の中で
        // label の下に Text を足す。
        static Radio ChoiceRow(string label, string key, string note = null, Size size = Size.L)
        {
            var radio = new Radio { label = label, key = key, size = size };
            if (string.IsNullOrEmpty(note)) return radio;
            radio.AddToClassList("companion-choices__row--note");
            var titles = new VisualElement { pickingMode = PickingMode.Ignore };
            titles.AddToClassList("companion-choices__titles");
            titles.Add(radio.Q(Radio.labelUssClassName));
            titles.Add(new Text(note) { size = TextSize.M, pickingMode = PickingMode.Ignore });
            radio.hierarchy.Add(titles);
            return radio;
        }

        // 聞き取り方の一覧。iPhone の設定 > Siri > リクエストの、題名、縦の一覧から 1 つ選ぶ行、下の説明の並びを、声の一覧（OpenVoices）と
        // 同じ Tray、RadioGroup、Radio で出す（https://support.apple.com/ja-jp/105037）。
        void OpenListeningMode()
        {
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            list.Add(new Heading("聞き取り方") { size = HeadingSize.M });
            var group = new RadioGroup();
            group.AddToClassList("companion-choices");
            foreach (var (key, label, wakeWord) in new[] { ("always", "いつも聞き取る", false), ("wakeWord", $"「{listener.WakePhrase}」と呼んだら聞き取る", true) })
            {
                var radio = new Radio { label = label, key = key, size = Size.L };
                radio.clickable.clicked += () =>
                {
                    if (listener.WakeWordMode != wakeWord) listener.SetWakeWordMode(wakeWord);
                };
                group.Add(radio);
            }
            group.SetValueWithoutNotify(listener.WakeWordMode ? "wakeWord" : "always");
            list.Add(group);
            var note = new Text("一度呼ぶと、会話が続く間は呼ばずに話せます。") { size = TextSize.M, primary = false };
            note.AddToClassList("companion-choices__note");
            list.Add(note);
            ShowInTray(list);
        }

        // App UI の Tray は Panel のポップアップの層に出るので、ApplySafeArea が safeArea の要素に当てた余白を受けず、
        // 最後の行がホームインジケーターの下に入る（App UI にはセーフエリアを扱う所が無い）。safeArea の要素に当てた
        // 下の余白を、そのまま一覧の中身の下に足し、開いている間は端末を回すたびに付け直す。付け直しの合図を safeArea
        // ではなく dock の GeometryChangedEvent で受けるのは、safeArea 自身は padding が変わっても大きさが変わらず、
        // この出来事が出ないため（エディタで 21pt → 34pt に変えて、safeArea は 0 回、その下端の dock は 1 回）。
        // title を渡すと、一覧の上に、動かない見出しと閉じるボタンを置く（iPhone の標準のシートの、中央の題名と右上の閉じるボタン）。最新から見せる
        // 一覧では、一覧の中に置いた見出しが、上へ隠れて見えないため。
        Tray ShowInTray(ScrollView list, string title = null)
        {
            // App UI の Tray は、指を置いた時点でポインターを確保し、自分のドラッグ（下へ引いて閉じる）に使う。そのため、先にポインターを確保する行
            // （Radio など）の上を除いて、指の動きが一覧に届かず、スクロールできない（PC の Unity で、「これまでの会話」と服装の一覧の余白で確認）。
            // 一覧の中に置いた指は、Tray に伝えない。
            // 全部が見えていてスクロールの要らない一覧では伝え、一覧を下へ引いて閉じる操作を残す（iOS のシートと同じ）。
            list.RegisterCallback<PointerDownEvent>(e =>
            {
                if (list.verticalScroller.highValue > 0f) e.StopPropagation();
            });
            Tray tray = null;
            VisualElement view = list;
            if (title != null)
            {
                view = new VisualElement();
                view.AddToClassList("companion-sheet");
                var header = new VisualElement();
                header.AddToClassList("companion-sheet__header");
                header.Add(new Heading(title) { size = HeadingSize.M });
                var close = new IconButton("x", () => tray.Dismiss()) { quiet = true, tooltip = "閉じる" };
                close.AddToClassList("companion-sheet__close");
                header.Add(close);
                view.Add(header);
                view.Add(new Divider());
                view.Add(list);
            }
            tray = Tray.Build(panel, view);
            EventCallback<GeometryChangedEvent> repad = _ => FitToSafeArea(tray, list);
            FitToSafeArea(tray, list);
            dock.RegisterCallback(repad);
            // 一覧の高さによって、波形や丸いボタンが Tray の端で切れて見えるので、開いている間は下の欄を隠す（ChatGPT の、シートの周りに
            // 操作のボタンが出ない画面）。visibility なので場所は残り、上の GeometryChangedEvent も変わらず届く。
            openTrays.Add(tray);
            dock.style.visibility = status.style.visibility = Visibility.Hidden;
            tray.dismissed += (_, _) =>
            {
                dock.UnregisterCallback(repad);
                openTrays.Remove(tray);
                if (openTrays.Count == 0) dock.style.visibility = status.style.visibility = StyleKeyword.Null;
            };
            tray.Show();
            return tray;
        }

        // 高さの上限も、セーフエリアの上端までにする。App UI の既定は画面の高さの 100% なので、長い一覧の上端とつまみが Dynamic Island に隠れる。
        // Tray と Popup の公開のメソッドに、高さの設定は無い（App UI 2.3.3 のソースで確認）。SetContainerView は、外側の暗い幕まで小さくなる。
        void FitToSafeArea(Tray tray, ScrollView list)
        {
            list.contentContainer.style.paddingBottom = safeArea.resolvedStyle.paddingBottom;
            tray.view.Q(className: "appui-tray__tray").style.maxHeight = safeArea.layout.height - safeArea.resolvedStyle.paddingTop;
        }

        void SelectVoice(Voice voice)
        {
            if (synthesizer.VoiceId != voice.id)
            {
                synthesizer.VoiceId = voice.id;
                PlayerPrefs.SetString(VoicePrefsKey, voice.id);
                PlayerPrefs.Save();
                Debug.Log($"[Voice] 声を選んだ: {voice.id}（{voice.name}）");
            }
            PlaySample(voice).Forget();
        }

        // 試し聞き。返答の途中なら「止める」と同じく返答を止め、1 つの返答の中で声が変わらないようにする。鳴らす間は、
        // 試し聞きの声をマイクが拾って会話が始まらないよう、試し聞きの間は聞き取りを止める。
        // 前の試し聞きの合成や再生は、新しい行を押したら止める。
        async UniTaskVoid PlaySample(Voice voice)
        {
            sampleCancel?.Cancel();
            var cancel = sampleCancel = new System.Threading.CancellationTokenSource();
            var audio = aiAvatar.GetComponent<AudioSource>();
            audio.Stop();
            listener.SetPreviewing(true);
            // 試し聞きは、声を選ぶために利用者が押す操作なので、スピーカーオフでも鳴らす。
            SetOutputGain(1f);
            try
            {
                // StopChat は止める処理を待たずに返り、その中の OnStopAsync が同じ AudioSource を Stop する。合成が先に返ると
                // 試し聞きがすぐ消されたので（ローカルのモックで合成の遅れを 0 秒にしたとき）、止める処理が終わってから合成する。
                if (aiAvatar.DialogProcessor.Status != DialogProcessor.DialogStatus.Idling) await aiAvatar.StopChatAsync();
                if (cancel.IsCancellationRequested) return;
                var sampleName = System.IO.Path.GetFileNameWithoutExtension(voice.sample ?? "");
                var bundled = voiceSamples?.FirstOrDefault(c => c != null && c.name == sampleName);
                var clip = bundled ?? await synthesizer.SynthesizeSampleAsync(VoiceSampleText, voice.id, cancel.Token);
                if (clip == null || cancel.IsCancellationRequested) return;
                audio.clip = clip;
                audio.Play();
                Debug.Log($"[Voice] 試し聞きを鳴らした: {voice.id}（{voice.name}）{clip.length:F1} 秒、{(bundled != null ? "アプリの音声" : "合成")}");
                await UniTask.WaitWhile(() => audio.isPlaying, cancellationToken: cancel.Token);
            }
            catch (System.OperationCanceledException)
            {
            }
            finally
            {
                if (sampleCancel == cancel)
                {
                    sampleCancel = null;
                    listener.SetPreviewing(false);
                    ApplySoundOff();
                }
            }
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
            var previous = listFade.style.backgroundImage.value.texture;
            listFade.style.backgroundImage = texture;
            if (previous != null) Destroy(previous);
        }

        Color listFadeColor;

        void OpenHistory()
        {
            // 縦のスクロールバーは出さない（ChatGPT の音声会話画面（Talk it out anytime）の会話の一覧と同じ）。UI Toolkit の既定（Auto）では、
            // 一覧が Tray に収まらないと、iOS の製品に無い常設のバーが右端に出る。タッチのドラッグとホイールの処理は、
            // バーの表示の設定を参照しない（UIElementsModule の ScrollView.OnPointerMove、ComputeTouchScrolling、OnScrollWheel）。
            var list = new ScrollView(ScrollViewMode.Vertical) { horizontalScrollerVisibility = ScrollerVisibility.Hidden, verticalScrollerVisibility = ScrollerVisibility.Hidden };
            list.contentContainer.AddToClassList("companion-messages");
            list.contentContainer.RegisterCallback<GeometryChangedEvent>(evt => RefitOnWidthChange(evt, list.contentContainer));
            // 開いたときは最新の会話を見せ、開いている間に増えた会話も足す（ChatGPT の会話の画面と同じ）。
            // 認識の途中の文と失敗の文も、接続中の一覧と同じに出す。
            _ = new EndFollower(list);
            history = list;
            Render();
            ShowInTray(list, "これまでの会話").dismissed += (_, _) => { if (history == list) history = null; };
        }

        void OpenDiary()
        {
            var view = new DiaryView(avatarDisplayName, ColumnMaxWidth);
            var closed = new System.Threading.CancellationTokenSource();
            ShowInTray(view).dismissed += (_, _) => closed.Cancel();
            view.LoadAsync(service.BaseUrl, service.ApiKey, closed.Token).Forget();
        }

        // App UI にも UI Toolkit にもセーフエリアのコンポーネントが無いので、OS が返す Screen.safeArea を、パネルの座標に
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
