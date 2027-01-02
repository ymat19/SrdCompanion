using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using SRD.Core;
using SRD.Utils;
using UnityEngine;

namespace SrdCompanion
{
    // 実機でしか動作が分からない機能が、動いている事実（信号）を確認して、[Health] の行でログに出す。信号の名前とコードの対応と、
    // ログの集計は、.github/scripts/ios/device-health.py にある。
    // エラーを数えて判断しないのは、想定していない失敗が数えられないため。ビルド 672〜683 では、マイクが 1 度も開かない間、
    // 失敗の側のコードが「待っている」とみなし続け、エラーが 1 件も出なかった。
    // マイクの方式は、ここでは覚えない。SrdSpeech.swift が、USB の挿し直しと前面への復帰のあとに RemoteIO を試し直すので、アプリの終了まで
    // 固定したり、次の起動に残したりすると、その処理が効かなくなる。
    public sealed class DeviceHealth : MonoBehaviour
    {
        [SerializeField] string buildInfo;
        [SerializeField] PortraitSRDManager manager;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] CompanionScreen screen;

        // Swift は、解析器に渡した音声が無いときと、0 のサンプルだけのときに、levelDb を -160 で送る。
        const float SilentDb = -159f;
        // 最初の起動では認識モデルのダウンロードを待つことがあるので、長く待つ。
        const float AnalyzerWaitSeconds = 60;
        const string ElfRoute = "ELF-MN1";
        // ここから下の数は、どれも、こちらで決めた値。2026-12-14 から 12-23 の実機のログで、動いていた起動が ng にならない値にした。
        // 発話区間だけを数えないのは、物音だけの区間が 475 回続いた起動があるため（638）。その区間の近くには、分類器の speech が
        // 0.1 以上の結果が 1 件も無かった。
        const float SpeechConfidence = 0.1f;
        const float SpeechNearSeconds = 10;
        const int UnrecognizedSpeech = 3;
        const float UnrecognizedWindowSeconds = 300;
        // partial の回数で判断しないのは、1 つの発話の間に何度も来るため。8 回で ng にすると、VAD が検出した発話でも、
        // 長く話すだけで ng になる。turn ごとに 1〜3 点を付け、合計で判断する。VAD は、物音からの短い認識も、離れた声も検出しないので、
        // 1 つの短い発話では ng にしない。10 文字以上で speech もある発話は、ほとんどを VAD が検出していたので、1 つで ng にする。
        const int MissedVoiceLength = 4;
        const int LongMissedVoiceLength = 10;
        const int MissedVoicePoints = 3;
        const float MissedVoiceWindowSeconds = 3600;
        // partial が 3 回以上出たのに区切られなかった発話は、14 日の間に 4 回で、続けては起きていない。
        const int PartialsPerUtterance = 3;
        const float TurnWaitSeconds = 20;
        const int UnfinishedUtterances = 2;
        // 返答の間のマイクの音量が、返答の無い間の平均より、これだけ大きければ、スピーカーから出た声が届いたとみなす。
        const float SpeakerRiseDb = 10;
        // SpeechAnalyzerListener が StartAudioOutput をリトライしている間に始まることがあるので、長く待つ。
        const float OutputStoppedSeconds = 40;
        // 返答の文と重なる発話は、エコーとして破棄するのが正しいことがあるので、1 回では判断しない。
        const int UndeliveredTurns = 3;
        // level は 0.25 秒ごとに来る。
        const float SoundGapSeconds = 2;
        const float QuietSmoothing = 0.1f;
        const float MaxStepSeconds = 1f;
        const float FirstAliveSeconds = 15;
        // 使っている途中で落ちたことを、集計が、行の途切れで判断する。device-health.py は、この値をビルドのソースから読む。
        const float MaxAliveIntervalSeconds = 600;

        enum State
        {
            Unknown,
            Ok,
            Ng,
        }

        sealed class Signal
        {
            public string Name;
            // 動いているはずの間、信号が来なくても待つ秒数。
            public float GraceSeconds;
            // true なら、Expected が途切れても、待った秒数を 0 に戻さない。
            public bool Cumulative;
            public Func<bool> Expected;
            public Func<bool> Observed;
            // 待たずに ng にする条件。
            public Func<bool> Failed = () => false;
            // ng の原因が無くなったが、動いたことは確認できていないときに true を返す。true なら、ng を unknown に戻す。
            public Func<bool> Recovered = () => false;
            public Func<State, string> Detail = _ => "";
            public State State;
            public string Reported;
            public float Waited;
        }

        static readonly Regex SpeechResult = new(@"speech ([0-9.]+)");
        readonly Queue<float> unrecognized = new();
        // VAD が検出しなかった発話の点数。1 点につき、turn の時刻を 1 つ入れる。
        readonly Queue<float> missedVoice = new();
        List<Signal> signals;
        Signal microphone;
        AudioSource replyAudio;
        AIAvatar avatar;
        DialogProcessor dialog;
        SrdSpeechEvent level;
        float analyzerWaited;
        bool inputSounded, zeroSeen;
        bool wakeWordRan, wakeWordFailed;
        bool recognized, vadStarted, vadModelMissing, turned, speakerHeard;
        // v6.2.1 が最後に検出したあとに、v6.3 だけが検出した回数。
        int fineStarts;
        // 前の turn のあとに、v6.2.1 が発話区間の開始か終わりを返したか。
        bool vadSinceTurn;
        float lastVadStartAt = float.MinValue, lastSpeechAt = float.MinValue, lastPartialAt;
        int missedVoiceLength, partials, unfinished;
        float? quietDb;
        bool replyFailed;
        int replyWaitCount;
        int undelivered, undeliveredLength, messageCount;
        bool delivered, replied;
        double outputTime;
        float outputStopped;
        Signal voiceOutput;
        // voiceOutput を ng にした原因が、POST /synthesize の失敗だけか。アプリの出力が止まった ng と、音が出なかった ng には使わない。
        bool voiceNgBySynthesis;
        float foregroundSeconds;
        float nextAliveSeconds = FirstAliveSeconds;

        bool OnElf => level?.inputRoute == ElfRoute;

        // ELF-MN1 を外して使っているのか、つないでいるのに経路が違うのかを、集計で区別する。
        string Route => level == null ? "経路は不明" : OnElf || SRDApplicationContext.ConnectedDeviceCount > 0 ? level.inputRoute : $"{level.inputRoute} 接続なし";

        void Start()
        {
            replyAudio = listener.GetComponent<SpeechController>().AudioSource;
            avatar = listener.GetComponent<AIAvatar>();
            dialog = avatar.DialogProcessor;
            var previousError = dialog.OnErrorAsync;
            dialog.OnErrorAsync = async (text, payloads, error, token) =>
            {
                replyFailed = true;
                if (previousError != null) await previousError(text, payloads, error, token);
            };
            // 例外にならない失敗（返答が空のまま終わるなど）は、OnErrorAsync に来ない。
            var previousEnd = dialog.OnEndAsync;
            dialog.OnEndAsync = async (endConversation, token) =>
            {
                if (!token.IsCancellationRequested && LastSpeaker() == CompanionState.Speaker.User) replyFailed = true;
                if (previousEnd != null) await previousEnd(endConversation, token);
            };
            // 内蔵マイクやイヤホンで動いた結果を、ELF-MN1 で動いたと集計しないよう、経路を付ける。
            Func<State, string> route = _ => Route;
            microphone = new Signal
            {
                // Swift は、音が 3 秒続くまで inputSound を true にしない。入力が 0 のときは、画面の接続を 8 秒まで待ってから、音を戻す操作を始める。
                Name = "microphone", GraceSeconds = 20,
                // エディタでは Swift のプラグインが動かない。
                Expected = () => !Application.isEditor && !(level != null && level.inputZero && level.zeroIsNormal),
                Observed = () => Take(ref inputSounded),
                Detail = MicrophoneDetail,
            };
            signals = new List<Signal>
            {
                microphone,
                new()
                {
                    // SpeechAnalyzer は VAD と別に音声を受け取るので、turn を、VAD が発話を検出するはずだった証拠に使う。
                    // device-health.py は、「文字」も「モデル」も無い ng を、partial の回数で判断していたビルドの結果とみなす。
                    Name = "voiceDetection", GraceSeconds = 0,
                    Detail = next => next != State.Ng ? Route : vadModelMissing ? $"{Route} モデルが無い" : $"{Route} 最後の発話は {missedVoiceLength} 文字。v6.3 は {fineStarts} 回検出した",
                    Expected = () => missedVoice.Count >= MissedVoicePoints,
                    Observed = () => Take(ref vadStarted),
                    Failed = () => vadModelMissing,
                },
                new()
                {
                    Name = "speechRecognition", GraceSeconds = 0, Detail = route,
                    Expected = () => unrecognized.Count >= UnrecognizedSpeech,
                    Observed = () => Take(ref recognized),
                    Failed = () => analyzerWaited >= AnalyzerWaitSeconds,
                },
                new()
                {
                    Name = "turnEnd", GraceSeconds = 0, Detail = route,
                    Expected = () => unfinished >= UnfinishedUtterances,
                    Observed = () => Take(ref turned),
                },
                new()
                {
                    // SpeechAnalyzerListener が発話をエコーと判断すると、対話が始まらず、利用者からは反応が無いように見える。
                    Name = "turnDelivery", GraceSeconds = 5,
                    Detail = next => next == State.Ng ? $"{Route} 最後の発話は {undeliveredLength} 文字" : Route,
                    Expected = () => undelivered >= UndeliveredTurns,
                    Observed = () => Take(ref delivered),
                },
                new()
                {
                    // バックエンドは検索してから返答することがあるので、長く待つ。
                    Name = "reply", GraceSeconds = 60, Detail = route,
                    Expected = () => WaitingForReply(),
                    Observed = () => Take(ref replied),
                    Failed = () => replyFailed,
                },
                (voiceOutput = new()
                {
                    Name = "voiceOutput", GraceSeconds = 3, Detail = route,
                    Expected = () => replyAudio.isPlaying && !screen.SoundOff && !listener.AudioOutputPaused,
                    Observed = OutputSounds,
                    // 返答の再生中だけ見ると、マイクが動かず返答が無い間に、アプリの音声が止まったままでも分からない。
                    Failed = () => outputStopped >= OutputStoppedSeconds || SynthesisFailed,
                    // スピーカーオフの間は、声の音が出ないので、Observed が true にならない。POST /synthesize の失敗で ng にしたあと、
                    // スピーカーオフのまま次の返答の合成が成功しても、ng が残っていた（ビルド 845 で、2027-01-02 11:28 の失敗から、
                    // 17:54 に 4 文の合成が成功したあとの 18:54 まで）。
                    // 次の発話が始まり（SynthesisFailed が false）、SpeechController が AudioClip を再生していれば、失敗した合成の
                    // あとに再生できる文がある。音が出たことは確認できていないので、ok ではなく unknown に戻す。キャッシュにある文と、
                    // 試し聞きに使うアプリ同梱の音声の再生でも unknown に戻る。後続の文の合成が失敗すれば、ng に戻る。
                    Recovered = () => voiceNgBySynthesis && replyAudio.isPlaying,
                }),
                new()
                {
                    // voiceOutput は Unity のミキサーの値なので、iOS の出力の経路の故障が分からない。ELF-MN1 のマイクに声が届いたことを見る。
                    // 内蔵の経路で見ないのは、voice processing が返答の声を消すため。
                    Name = "speaker", GraceSeconds = 30, Cumulative = true, Detail = route,
                    Expected = () => replyAudio.isPlaying && !screen.SoundOff && !listener.AudioOutputPaused && OnElf && microphone.State == State.Ok && quietDb != null,
                    Observed = () => Take(ref speakerHeard),
                },
                new()
                {
                    // 機器の台数だけで判断しないのは、SRD プラグインが機器を検出しない故障を見落とすため。
                    // 切断に失敗すると、描画が止まっても IsConnectionActive は true のままになる。SrdDisplaySwitch は、そのときマネージャーを
                    // 無効にする。長く待つのは、SrdDisplaySwitch が、マイクの確認が終わるまで接続を最長 20 秒待たせるため。
                    Name = "stereoDisplay", GraceSeconds = 45,
                    Expected = () => SRDApplicationContext.ConnectedDeviceCount > 0 || OnElf,
                    Observed = () => manager.IsConnectionActive && manager.gameObject.activeSelf,
                },
                new()
                {
                    // ウェイクワードを待つ間だけ見る。推論が動いていれば、音声 60 秒ごとに obsWake が届く（SrdWakeWord.swift）。
                    Name = "wakeWord", GraceSeconds = 150, Cumulative = true, Detail = route,
                    Expected = () => listener.WaitingForWakeWord && listener.IsEnabled && microphone.State == State.Ok,
                    Observed = () => Take(ref wakeWordRan),
                    Failed = () => Take(ref wakeWordFailed),
                },
            };
            listener.NativeEventReceived += OnNativeEvent;
            listener.RequestAwaited += OnTurnKept;
            listener.NoiseTurnDropped += OnTurnKept;
        }

        void OnDestroy()
        {
            if (listener == null) return;
            listener.NativeEventReceived -= OnNativeEvent;
            listener.RequestAwaited -= OnTurnKept;
            listener.NoiseTurnDropped -= OnTurnKept;
        }

        // 呼びかけだけの発話と、返答を待つ間の物音の文は、AIAvatar に渡さないのが正常な動作なので、OnNativeEvent が数えた分を戻す。
        void OnTurnKept() => undelivered = Mathf.Max(0, undelivered - 1);

        void OnNativeEvent(SrdSpeechEvent e)
        {
            // 返答の再生中と、聞き取りを止めている間と、ウェイクワードを待っている間の音声は、SpeechAnalyzer に渡らない。
            var hearing = listener.IsEnabled && !listener.WaitingForWakeWord && !replyAudio.isPlaying;
            var now = Time.realtimeSinceStartup;
            switch (e.kind)
            {
                case "level":
                    OnLevel(e);
                    break;
                case "wake":
                case "obsWake":
                    wakeWordRan = true;
                    break;
                case "wakeFailed":
                    wakeWordFailed = true;
                    break;
                case "vadModel":
                    vadModelMissing = e.text.StartsWith("ファイルが無い");
                    break;
                case "vadStart":
                    if (e.text == "v6.3") fineStarts++;
                    if (hearing) lastVadStartAt = now;
                    break;
                // vadStart で判断しないのは、silero-vad v6.3 の開始だけでも来るため。割り込みは v6.2.1 だけで検出するので、v6.2.1 が動いて
                // いないことを、v6.3 の結果で隠さない。
                case "vadBase":
                    vadSinceTurn = true;
                    if (e.text != "start") break;
                    vadStarted = true;
                    fineStarts = 0;
                    missedVoice.Clear();
                    break;
                case "obsSound":
                    if (!hearing || e.text.Contains("返答の再生と重なる")) break;
                    var speech = SpeechResult.Match(e.text);
                    if (!speech.Success || float.Parse(speech.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) < SpeechConfidence) break;
                    lastSpeechAt = now;
                    if (now - lastVadStartAt > SpeechNearSeconds) break;
                    unrecognized.Enqueue(now);
                    // 1 つの発話区間を、2 回数えない。
                    lastVadStartAt = float.MinValue;
                    break;
                case "partial":
                case "turn":
                    // 0 のサンプルだけの入力からも、SpeechAnalyzer は 1〜6 文字を認識する（Item 92）。
                    if (string.IsNullOrEmpty(e.text) || microphone.State != State.Ok) break;
                    recognized = true;
                    unrecognized.Clear();
                    lastVadStartAt = float.MinValue;
                    if (e.kind == "turn")
                    {
                        turned = true;
                        // SpeechAnalyzerListener は、句読点だけの発話を AIAvatar に渡さない。708 では、物音から 1 文字の発話が 3 回来て、会話は始まらなかった。
                        var length = SpeechAnalyzerListener.WordLength(e.text);
                        if (hearing && length > 0)
                        {
                            undelivered++;
                            undeliveredLength = length;
                        }
                        // 返答と重なる発話は、返答のエコーから認識した語のことがあり（ビルド 798）、VAD が検出しなかった証拠にならない。
                        if (hearing && !vadSinceTurn && !listener.UtteranceNearReply && e.text.Length >= MissedVoiceLength)
                        {
                            missedVoiceLength = e.text.Length;
                            var points = now - lastSpeechAt > SpeechNearSeconds ? 1 : missedVoiceLength < LongMissedVoiceLength ? 2 : 3;
                            for (var i = 0; i < points; i++) missedVoice.Enqueue(now);
                        }
                        vadSinceTurn = false;
                        partials = unfinished = 0;
                        break;
                    }
                    partials++;
                    lastPartialAt = now;
                    break;
            }
        }

        void OnLevel(SrdSpeechEvent e)
        {
            level = e;
            zeroSeen |= e.inputZero && !e.zeroIsNormal;
            // levelDb で判断しないのは、解析器の準備が終わるまで、音が来ていても -160 のままになるため。
            if (e.inputSound)
            {
                inputSounded = true;
                zeroSeen = false;
            }
            // Swift の操作が 1 周しても 0 のままなら、AVAudioEngine に切り替え、次の周の操作を AVAudioEngine で試させる。先に切り替えると、
            // どの操作で音が戻ったかをログで比べられない。切り替えたあとと、操作の途中では、UseProvenInput は何もしない。
            if (microphone.State == State.Ng && OnElf && e.zeroActionsDone) listener.UseProvenInput();
            if (e.levelDb <= SilentDb) return;
            if (!replyAudio.isPlaying) quietDb = quietDb is { } quiet ? Mathf.Lerp(quiet, e.levelDb, QuietSmoothing) : e.levelDb;
            else if (OnElf && quietDb is { } floor && e.levelDb >= floor + SpeakerRiseDb) speakerHeard = true;
        }

        void Update()
        {
            // 前面にない間と、割り込み（電話など）の間は、入力も表示も止まるのが正しい。
            if (!Application.isFocused) return;
            // バックグラウンドで止まっていた時間を、待った時間に数えない。
            var step = Mathf.Min(Time.unscaledDeltaTime, MaxStepSeconds);
            var now = Time.realtimeSinceStartup;
            while (unrecognized.Count > 0 && now - unrecognized.Peek() > UnrecognizedWindowSeconds) unrecognized.Dequeue();
            while (missedVoice.Count > 0 && now - missedVoice.Peek() > MissedVoiceWindowSeconds) missedVoice.Dequeue();
            // 最後の発言の話し手を毎回見ると、経路が変わっただけで、前の返答を新しい経路の結果として出す。
            foreach (var message in screen.State.Conversation.Skip(messageCount))
            {
                if (message.Speaker == CompanionState.Speaker.Avatar) replied = true;
                else delivered = true;
            }
            messageCount = screen.State.Conversation.Count;
            if (delivered) undelivered = 0;
            // わざと止めている時間は数えない。操作が続くと、間に出力が始まる前に次の操作が止め、時間が合算されるため。
            if (AudioSettings.dspTime != outputTime) outputStopped = 0;
            else if (!listener.AudioOutputPaused) outputStopped += step;
            outputTime = AudioSettings.dspTime;
            if (replyAudio.isPlaying || !listener.IsEnabled) partials = 0;
            if (partials > 0 && now - lastPartialAt >= TurnWaitSeconds)
            {
                if (partials >= PartialsPerUtterance) unfinished++;
                partials = 0;
            }
            if (voiceOutput.State != State.Ng) voiceNgBySynthesis = SynthesisFailed && outputStopped < OutputStoppedSeconds;
            else if (outputStopped >= OutputStoppedSeconds) voiceNgBySynthesis = false;
            foreach (var signal in signals)
            {
                if (signal.Failed())
                {
                    signal.Waited = 0;
                    Change(signal, State.Ng);
                }
                else if (signal.Observed())
                {
                    signal.Waited = 0;
                    Change(signal, State.Ok);
                }
                else if (signal.State == State.Ng && signal.Recovered())
                {
                    signal.Waited = 0;
                    Change(signal, State.Unknown);
                }
                else if (signal.Expected())
                {
                    signal.Waited += step;
                    if (signal.Waited >= signal.GraceSeconds) Change(signal, State.Ng);
                }
                else if (!signal.Cumulative)
                {
                    signal.Waited = 0;
                }
            }
            replyFailed = false;
            analyzerWaited = level != null && level.inputSound && level.levelDb <= SilentDb ? analyzerWaited + step : 0;
            foregroundSeconds += step;
            if (foregroundSeconds < nextAliveSeconds) return;
            nextAliveSeconds += Mathf.Min(nextAliveSeconds, MaxAliveIntervalSeconds);
            ReportAlive(true);
        }

        // 信号の行が無いのが、使われていないためか、開いてすぐ閉じたためか、DeviceHealth が動いていないためかを、集計で区別するため。
        void OnApplicationFocus(bool focused)
        {
            if (signals != null) ReportAlive(focused);
        }

        void ReportAlive(bool foreground)
        {
            // 音が途切れてから ng にするまでの間に閉じられると、ok のまま残る。集計が確認済みとみなさないよう、いま音が無ければ unknown とする。
            var states = string.Join(" ", signals.Select(s => $"{s.Name}={(s == microphone && s.State == State.Ok && s.Waited >= SoundGapSeconds ? State.Unknown : s.State).ToString().ToLowerInvariant()}"));
            Debug.Log($"[Health] alive 前面 {foregroundSeconds:F0} 秒 {states} app={(foreground ? "foreground" : "background")} / {SystemInfo.deviceModel} / {buildInfo}");
        }

        void Change(Signal signal, State next)
        {
            var detail = signal.Detail(next);
            // 方式と経路が変わったときも出す。新しい方式が動かず、前の方式に切り替わって音が入ったことを、集計で区別するため。
            // ng の間は出し直さない。開き直しのたびに理由が変わるため。
            if (signal.State == next && (next == State.Ng || signal.Reported == detail)) return;
            var changed = signal.State != next;
            signal.State = next;
            signal.Reported = detail;
            // 形式は device-health.py が読む。
            Debug.Log($"[Health] {signal.Name}={next.ToString().ToLowerInvariant()} [{detail}] 起動から {Time.realtimeSinceStartup:F1} 秒 / {SystemInfo.deviceModel} / {buildInfo}");
            if (!changed) return;
            // Sentry が 1 つの issue にまとめるよう、値を入れない。
            if (next == State.Ng) Debug.LogError($"[Health] {signal.Name} の信号が来ない");
            if (signal == microphone) screen.SetMicrophoneSilent(next == State.Ng);
        }

        string MicrophoneDetail(State next)
        {
            if (level == null) return "SrdSpeech から level が来ない";
            var input = $"{level.inputMethod} {Route}";
            if (next == State.Ok) return input;
            return input + (zeroSeen ? " 0 のサンプルだけ" : level.engineRunning ? " 音声が来ない" : " 開いていない");
        }

        CompanionState.Speaker? LastSpeaker() => screen.State.Conversation.Count > 0 ? screen.State.Conversation[^1].Speaker : null;

        bool WaitingForReply()
        {
            // 取り消した発話のあとに別の発話が来たら、待つ時間を数え直す。
            var count = screen.State.Conversation.Count;
            if (count != replyWaitCount)
            {
                replyWaitCount = count;
                return false;
            }
            return LastSpeaker() == CompanionState.Speaker.User && dialog.Status != DialogProcessor.DialogStatus.Idling;
        }

        // 返答の文の合成（POST /synthesize）が失敗し、次の発話がまだ始まっていない（ReportingSpeechSynthesizer.DownloadAudioClipAsync）。
        bool SynthesisFailed => screen.State.ErrorMessage != null && screen.State.ErrorKeepsReply;

        bool OutputSounds() => replyAudio.isPlaying && VoiceSignal.HeardWithin(0.3f);

        static bool Take(ref bool flag)
        {
            var value = flag;
            flag = false;
            return value;
        }
    }
}
