// 会話の組み立て。ChatdollKit のデモの Main と同じ役割（ChatdollKit の部品の設定、アニメーションの登録、アバターの有効化）。
// 部品（AIAvatar、ModelController、AIAvatarKitService ほか）はビルド時に BuildIOS がこのオブジェクトに付ける。
// - 会話: 家のバックエンド（AIAvatarKit）に ChatdollKit の AIAvatarKitService（の派生の CompanionAIAvatarKitService）でつなぐ（LLM と鍵はバックエンドにだけある。ApiKey はアプリ専用トークン）。
//   システムプロンプトはバックエンドが持ち、このアバターの表情・身振り・服の一覧を system_prompt_params（faces, animations, outfits）で渡す。
//   利用者が返事を遮ったら、読み上げ終えた文（SpokenReply）をバックエンドの /interrupted に渡してから次の発話を送る
// - TTS: AIAvatarKitSpeechSynthesizer（の派生の CompanionSpeechSynthesizer）でバックエンドの /synthesize へ（バックエンドが Aniwaffle を呼ぶ）。
//   合成の失敗も会話の失敗と同じく LastError（画面の接続の表示）と失敗の顔にする
// - STT: AppleSpeechListener（端末内の SpeechAnalyzer）。マイクは ChatdollKit のネイティブマイク（回り込み除去つき）
// - 表情・口・まばたき: VRM 1.0 用の部品（このフォルダ）。体: AGIA の Animator（ChatdollKit の AGIARegistry）
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ChatdollKit;
using ChatdollKit.Demo;
using ChatdollKit.Dialog;
using ChatdollKit.LLM;
using ChatdollKit.LLM.AIAvatarKit;
using ChatdollKit.Model;
using ChatdollKit.SpeechListener;
using ChatdollKit.SpeechSynthesizer;
using Cysharp.Threading.Tasks;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    // ChatdollKit の部品の Awake（AIAvatar がリスナーや合成器を選ぶ）より前に設定を入れる
    [DefaultExecutionOrder(-1000)]
    public class CompanionConversation : MonoBehaviour
    {
        // キャラクターごとの設定（アバター設定の conversation。BuildIOS が入れる）
        [Tooltip("待機の動き（AGIARegistry の名前）")]
        public List<string> idleAnimations = new();
        [Tooltip("待機の動きを切り替える間隔（秒）")]
        public float idleSeconds;
        [Tooltip("返事を待つ間の顔（ChatdollKit の ProcessingPresentation）。空なら変えない")]
        public string thinkingFace;
        [Tooltip("返事を待つ間の動き（AGIARegistry の名前）。空なら変えない")]
        public string thinkingAnimation;
        [Tooltip("返事や声に失敗したときの顔（アバター設定の conversation.errorFace。ChatdollKit の AIAvatar.ErrorFace と同じ値）")]
        public string errorFace;
        [Tooltip("Aniwaffle の音タグ（[laughing] の形）。ChatdollKit の文の分解で消えないように退避する")]
        public List<string> soundTags = new() { "laughing", "gasping", "sighing", "sniffing", "groaning", "crying", "coughing" };

        /// <summary>LLM が [outfit:id] を書いた（着替え）</summary>
        public event Action<string> OutfitRequested;

        public AIAvatar AIAvatar { get; private set; }
        public ModelController Model { get; private set; }
        public DialogProcessor Dialog { get; private set; }
        public MicrophoneManager Microphone { get; private set; }
        public AppleSpeechListener Listener { get; private set; }

        CompanionAIAvatarKitService _llm;
        CompanionSpeechSynthesizer _tts;
        readonly WaffleSpanTags _spans = new();
        string _speechError;
        readonly SpokenReply _spoken = new();
        string _requestText;
        bool _replyPending; // 発話を送り、返事をまだ出し終えていない（この間に止めたら遮った）
        Vrm10FaceExpressionProxy _faces;

        Regex _soundTags;

        void Awake()
        {
            AIAvatar = GetComponent<AIAvatar>();
            Model = GetComponent<ModelController>();
            Dialog = GetComponent<DialogProcessor>();
            Microphone = GetComponent<MicrophoneManager>();
            Listener = GetComponent<AppleSpeechListener>();
            _llm = GetComponent<CompanionAIAvatarKitService>();
            _faces = GetComponent<Vrm10FaceExpressionProxy>();
            var tts = _tts = GetComponent<CompanionSpeechSynthesizer>();
            _soundTags = soundTags.Count > 0 ? new Regex(@"\[(" + string.Join("|", soundTags.Select(Regex.Escape)) + @")\]") : null;

            // 文は句点などでだけ区切る。ChatdollKit の既定は読点（、）でも区切るので、<happy>…</happy> などの囲みのタグが
            // 途中で切れ、/synthesize の呼び出しも増える（LLMContentProcessor の公開設定 OptionalSplitChars を空にする）
            GetComponent<LLMContentProcessor>().OptionalSplitChars.Clear();
            _llm.IsEnabled = true;
            _llm.User = AppSettings.EndUserId;
            tts.IsEnabled = true;
            tts.Language = "ja-JP";
            ApplyBackend();
            // Waffle の音タグ [laughing] は ChatdollKit の文の分解で角括弧として捨てられるので、分解の前に {laughing} に退避し、
            // 合成の直前に戻す（LLMContentProcessor と SpeechSynthesizer の公式の差し込み口）
            tts.PreprocessText = (text, _, _) => UniTask.FromResult(RestoreSoundTags(text));
            Listener.IsEnabled = true;
            Listener.Language = "ja-JP";


            // 何を話しかけても会話を始める（ChatdollKit の Wake Length）。回り込み除去があるので話している間もマイクを止めない（割り込み）
            AIAvatar.WakeLength = 1;
            AIAvatar.MicrophoneMuteBy = AIAvatar.MicrophoneMuteStrategy.None;
#if UNITY_IOS && !UNITY_EDITOR && !SRDC_E2E
            // 端末のエコー除去つきのネイティブマイク。e2e 用のシミュレータ版は実機用のライブラリを外すので、Unity 標準のマイクのまま
            Microphone.MicrophoneProvider = new IOSMicrophoneProvider();
#endif
        }

        void Start()
        {
            // AIAvatar.Awake が入れた文の分解の後始末の前に、音タグを退避する
            var processor = GetComponent<LLMContentProcessor>();
            var original = processor.HandleSplittedText;
            processor.HandleSplittedText = item =>
            {
                var text = item.Text; // /chat で受け取ったままの文（タグを含む）。/interrupted に渡す
                if (_soundTags != null) item.Text = _soundTags.Replace(item.Text, "{$1}");
                original?.Invoke(item);
                // Waffle の囲みタグを、ChatdollKit が分けた声の単位（文、さらに [face:] などのタグの位置）ごとに閉じ、次で開き直す
                if (item.IsFirstItem)
                {
                    _spans.Reset();
                    _speechError = null; // 声の失敗は返事ごとに数える
                }
                var voices = item.Data is AnimatedVoiceRequest request ? request.AnimatedVoices.SelectMany(a => a.Voices).ToList() : new List<Voice>();
                foreach (var voice in voices) voice.Text = _spans.Balance(voice.Text);
                _spoken.AddSentence(text, voices);
            };
            var onSayStart = Model.SpeechController.OnSayStart;
            Model.SpeechController.OnSayStart = (voice, token) =>
            {
                _spoken.OnSayStart(voice);
                onSayStart?.Invoke(voice, token);
            };
            // 認識した発話を AIAvatar に渡す（AIAvatar.Awake が入れた OnSpeechListenerRecognized）。AIAvatar はモードが Disabled のときや
            // 空の文字列を何も出さずに捨て、DialogProcessor.StartDialogAsync を待たずに投げるので、/chat まで進んだかを記録で確かめる
            var onRecognized = Listener.OnRecognized;
            Listener.OnRecognized = async text =>
            {
                AppleSpeechListener.Trace($"認識結果を会話へ渡す（{text?.Length ?? 0} 文字、AIAvatar のモード {AIAvatar.Mode}、会話の状態 {Dialog.Status}）");
                int before = _requestCount;
                if (onRecognized != null) await onRecognized(text);
                if (!string.IsNullOrEmpty(text)) WatchRequestAsync(before).Forget();
            };
            // 発話を送る（DialogProcessor は前の会話を止めて OnStopAsync を待ってから、ここを呼ぶ）
            var onRequest = Dialog.OnRequestRecievedAsync;
            Dialog.OnRequestRecievedAsync = async (text, payloads, token) =>
            {
                _requestCount++;
                AppleSpeechListener.Trace($"/chat に送る（{text?.Length ?? 0} 文字）");
                _requestText = text;
                _replyPending = true;
                _spoken.Reset();
                if (onRequest != null) await onRequest(text, payloads, token);
            };
            // 会話を止めた（次の発話が来た、または止める操作）。返事を出し終える前なら遮ったので、どこまで話したかをバックエンドに知らせる。
            // DialogProcessor.StartDialogAsync はこれを待ってから次の /chat を送るので、知らせは次の発話より先に届く
            var onStop = Dialog.OnStopAsync;
            Dialog.OnStopAsync = async forSuccessiveDialog =>
            {
                _spoken.Observe(Model.SpeechController.AudioSource.isPlaying);
                var spoken = _spoken.Text();
                if (onStop != null) await onStop(forSuccessiveDialog); // 声をすぐ止める
                // 失敗の後始末（DialogProcessor は失敗のときも止める）は遮りではない
                bool interrupted = _replyPending && Dialog.Status != DialogProcessor.DialogStatus.Error;
                _replyPending = false;
                if (interrupted) await _llm.NotifyInterruptedAsync(_requestText, spoken);
            };
            Dialog.LLMServiceExtensions.HandleExtractedTags = (tags, _) =>
            {
                if (tags.TryGetValue("outfit", out var id)) OutfitRequested?.Invoke(id);
            };
            // 接続先の候補（srdcompanion.local、固定 IP）: 返事が返れば覚え、失敗したら次の候補へ
            var onError = Dialog.OnErrorAsync;
            Dialog.OnErrorAsync = async (text, payloads, ex, token) =>
            {
                LastError = ex?.Message;
                AppSettings.NextCandidate();
                ApplyBackend();
                if (onError != null) await onError(text, payloads, ex, token);
            };
            // 声の合成の失敗: 文字は出ているので会話は続けるが、つながっている表示のままにせず、失敗の顔を出す。
            // 失敗の一言（ErrorVoice）は声の合成そのものが失敗しているので出さない（吹き出しの文字は ChatdollKit がそのまま出す）
            _tts.Failed += reason =>
            {
                _speechError = LastError = reason;
                if (!string.IsNullOrEmpty(errorFace))
                    Model.FaceController.SetFace(new List<FaceExpression> { new FaceExpression(errorFace, 5f) });
            };
            // 返事を最後まで出し終えた（DialogProcessor が成功のときだけ呼ぶ）。その返事の声が作れなかったなら失敗を残す
            var onShown = Dialog.OnResponseShownAsync;
            Dialog.OnResponseShownAsync = async (text, payloads, session, token) =>
            {
                _replyPending = false;
                LastError = _speechError;
                AppSettings.MarkConnected();
                if (onShown != null) await onShown(text, payloads, session, token);
            };
        }

        void Update() => _spoken.Observe(Model.SpeechController.AudioSource.isPlaying);

        /// <summary>認識した発話が /chat に進んだと見なすまでの秒数（DialogProcessor は前の会話を止めてから送る）</summary>
        const float RequestAfterRecognitionSeconds = 5f;
        int _requestCount;

        async UniTaskVoid WatchRequestAsync(int before)
        {
            if (await UniTask.Delay(TimeSpan.FromSeconds(RequestAfterRecognitionSeconds), cancellationToken: this.GetCancellationTokenOnDestroy())
                    .SuppressCancellationThrow()) return;
            if (_requestCount == before)
                AppleSpeechListener.TraceError($"認識した発話が {RequestAfterRecognitionSeconds:0} 秒たっても /chat に進まない（AIAvatar のモード {AIAvatar.Mode}、会話の状態 {Dialog.Status}）");
        }

        /// <summary>直近の会話の失敗（返事が出れば null）。画面の接続の状態に出す。失敗の報告は ChatdollKit の Debug.LogError を Sentry が拾う</summary>
        public string LastError { get; private set; }

        void ApplyBackend()
        {
            var baseUrl = AppSettings.BackendUrl;
            var token = AppSettings.SharedToken;
            _llm.BaseUrl = baseUrl;
            _llm.ApiKey = token;
            _tts.EndpointUrl = baseUrl + "/synthesize";
            _tts.ApiKey = token;
        }

        string RestoreSoundTags(string text) => _soundTags == null ? text : Regex.Replace(text, @"\{([a-z]+)\}", "[$1]");

        /// <summary>アバターを有効にする（起動時に1回）。outfits は [outfit:id] で着られる服</summary>
        public void Attach(Vrm10Instance avatar, IEnumerable<string> outfits)
        {
            Model.ActivateAvatar(avatar.gameObject, configureViseme: true);
            Model.RegisterAnimations(AGIARegistry.GetAnimations(AGIARegistry.AnimationCollection.AGIA));
            // 名前は BuildIOS が AGIARegistry と照らしてある（無い名前は ChatdollKit が KeyNotFoundException で止める）
            foreach (var name in idleAnimations) Model.AddIdleAnimation(name, idleSeconds);
            Model.StartIdling();
            // 返事を待つ間の顔と動き（ChatdollKit 標準の ProcessingPresentation）
            if (!string.IsNullOrEmpty(thinkingFace) || !string.IsNullOrEmpty(thinkingAnimation))
            {
                var animations = new List<ChatdollKit.Model.Animation>();
                if (!string.IsNullOrEmpty(thinkingAnimation)) animations.Add(Model.GetRegisteredAnimation(thinkingAnimation, 30f));
                var faces = new List<FaceExpression>();
                if (!string.IsNullOrEmpty(thinkingFace)) faces.Add(new FaceExpression(thinkingFace, 30f));
                AIAvatar.AddProcessingPresentaion(animations, faces);
            }
            _llm.SystemPromptParams = new Dictionary<string, object>
            {
                ["faces"] = string.Join(", ", _faces.FaceNames),
                ["animations"] = string.Join(", ", AGIARegistry.GetAnimations(AGIARegistry.AnimationCollection.AGIA).Keys),
                ["outfits"] = string.Join(", ", outfits ?? Enumerable.Empty<string>()),
            };
        }
    }
}
