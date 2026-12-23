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
        // Swift が 0 のサンプルのときに試す操作は、対話が無ければ 40 秒ほどで終わる。対話中は始めないので、終わらなくても先へ進む。
        const float ZeroActionsLimitSeconds = 60;
        // 切り替えた入力が開いて、結果が出るまで待つ秒。
        const float SwitchedInputWaitSeconds = 5;
        const string ElfRoute = "ELF-MN1";
        // ここから下の数は、どれも、こちらで決めた値。2026-12-14 から 12-23 の実機のログで、動いていた起動が ng にならない値にした。
        // 発話区間だけを数えないのは、物音だけの区間が 475 回続いた起動があるため（638）。その区間の近くには、分類器の speech が
        // 0.1 以上の結果が 1 件も無かった。
        const float SpeechConfidence = 0.1f;
        const float SpeechNearVadSeconds = 10;
        const int UnrecognizedSpeech = 3;
        const float UnrecognizedWindowSeconds = 300;
        // 発話区間が無いまま partial が続いた回数は、動いていた起動で最大 4 回だった。
        const int PartialsWithoutVad = 8;
        // partial が 3 回以上出たのに区切られなかった発話は、14 日の間に 4 回で、続けては起きていない。
        const int PartialsPerUtterance = 3;
        const float TurnWaitSeconds = 20;
        const int UnfinishedUtterances = 2;
        // 返答の間のマイクの音量が、返答の無い間の平均より、これだけ大きければ、スピーカーから出た声が届いたとみなす。
        const float SpeakerRiseDb = 10;
        const float QuietSmoothing = 0.1f;
        const float MaxStepSeconds = 1f;
        const float FirstAliveSeconds = 15;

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
            public Func<State, string> Detail = _ => "";
            public State State;
            public string Reported;
            public float Waited;
        }

        static readonly Regex SpeechResult = new(@"speech ([0-9.]+)");
        readonly float[] output = new float[256];
        readonly Queue<float> unrecognized = new();
        List<Signal> signals;
        Signal microphone;
        AudioSource replyAudio;
        DialogProcessor dialog;
        SrdSpeechEvent level;
        float analyzerWaited;
        float? zeroSwitchedAt;
        bool inputSounded, zeroSeen, replugTold;
        bool recognized, vadStarted, vadModelMissing, turned, speakerHeard;
        float lastVadStartAt = float.MinValue, lastPartialAt;
        int partialsWithoutVad, partials, unfinished;
        float? quietDb;
        bool replyFailed;
        int replyWaitCount;
        float foregroundSeconds;
        float nextAliveSeconds = FirstAliveSeconds;

        bool OnElf => level?.inputRoute == ElfRoute;

        void Start()
        {
            replyAudio = listener.GetComponent<SpeechController>().AudioSource;
            dialog = listener.GetComponent<AIAvatar>().DialogProcessor;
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
            microphone = new Signal
            {
                // Swift が、最初に入力を開くまで画面の接続を 5 秒まで待ち、音が 3 秒続くまで inputSound を true にしない。
                Name = "microphone", GraceSeconds = 15,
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
                    // SpeechAnalyzer は VAD と別に音声を受け取るので、partial を、VAD が発話を検出するはずだった証拠に使う。
                    Name = "voiceDetection", GraceSeconds = 0,
                    Expected = () => partialsWithoutVad >= PartialsWithoutVad,
                    Observed = () => Take(ref vadStarted),
                    Failed = () => vadModelMissing,
                },
                new()
                {
                    Name = "speechRecognition", GraceSeconds = 0,
                    Expected = () => unrecognized.Count >= UnrecognizedSpeech,
                    Observed = () => Take(ref recognized),
                    Failed = () => analyzerWaited >= AnalyzerWaitSeconds,
                },
                new()
                {
                    Name = "turnEnd", GraceSeconds = 0,
                    Expected = () => unfinished >= UnfinishedUtterances,
                    Observed = () => Take(ref turned),
                },
                new()
                {
                    // バックエンドは検索してから返答することがあるので、長く待つ。
                    Name = "reply", GraceSeconds = 60,
                    Expected = () => WaitingForReply(),
                    Observed = () => LastSpeaker() == CompanionState.Speaker.Avatar,
                    Failed = () => replyFailed,
                },
                new()
                {
                    Name = "voiceOutput", GraceSeconds = 3,
                    Expected = () => replyAudio.isPlaying && !screen.SoundOff,
                    Observed = OutputSounds,
                    Failed = () => screen.State.ErrorMessage != null && screen.State.ErrorKeepsReply,
                },
                new()
                {
                    // voiceOutput は Unity のミキサーの値なので、iOS の出力の経路の故障が分からない。ELF-MN1 のマイクに声が届いたことを見る。
                    // 内蔵の経路で見ないのは、voice processing が返答の声を消すため。
                    Name = "speaker", GraceSeconds = 30, Cumulative = true,
                    Expected = () => replyAudio.isPlaying && !screen.SoundOff && OnElf && microphone.State == State.Ok && quietDb != null,
                    Observed = () => Take(ref speakerHeard),
                },
                new()
                {
                    // 機器の台数だけで判断しないのは、SRD プラグインが機器を検出しない故障を見落とすため。
                    Name = "stereoDisplay", GraceSeconds = 30,
                    Expected = () => SRDApplicationContext.ConnectedDeviceCount > 0 || OnElf,
                    Observed = () => manager.IsConnectionActive,
                },
            };
            listener.NativeEventReceived += OnNativeEvent;
            SRDApplicationContext.AddDeviceConnectionEventListener(OnDeviceCount);
        }

        void OnDestroy()
        {
            SRDApplicationContext.RemoveDeviceConnectionEventListener(OnDeviceCount);
            if (listener != null) listener.NativeEventReceived -= OnNativeEvent;
        }

        void OnNativeEvent(SrdSpeechEvent e)
        {
            // 返答の再生中と、聞き取りを止めている間の音声は、SpeechAnalyzer に渡らない。
            var hearing = listener.IsEnabled && !replyAudio.isPlaying;
            var now = Time.realtimeSinceStartup;
            switch (e.kind)
            {
                case "level":
                    OnLevel(e);
                    break;
                case "vadModel":
                    vadModelMissing = e.text.StartsWith("ファイルが無い");
                    break;
                case "vadStart":
                    vadStarted = true;
                    partialsWithoutVad = 0;
                    if (hearing) lastVadStartAt = now;
                    break;
                case "obsSound":
                    if (!hearing || now - lastVadStartAt > SpeechNearVadSeconds || e.text.Contains("返答の再生と重なる")) break;
                    var speech = SpeechResult.Match(e.text);
                    if (!speech.Success || float.Parse(speech.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) < SpeechConfidence) break;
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
                        partials = unfinished = 0;
                        break;
                    }
                    partialsWithoutVad++;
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
            HandleZeroInput();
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
            if (replyAudio.isPlaying || !listener.IsEnabled) partials = 0;
            if (partials > 0 && now - lastPartialAt >= TurnWaitSeconds)
            {
                if (partials >= PartialsPerUtterance) unfinished++;
                partials = 0;
            }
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
            nextAliveSeconds *= 2;
            ReportAlive();
        }

        // 信号の行が無いのが、使われていないためか、開いてすぐ閉じたためか、DeviceHealth が動いていないためかを、集計で区別するため。
        void OnApplicationFocus(bool focused)
        {
            if (!focused && signals != null) ReportAlive();
        }

        void ReportAlive()
        {
            var states = string.Join(" ", signals.Select(s => $"{s.Name}={s.State.ToString().ToLowerInvariant()}"));
            Debug.Log($"[Health] alive 前面 {foregroundSeconds:F0} 秒 {states} / {SystemInfo.deviceModel} / {buildInfo}");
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
            Debug.Log($"[Health] {signal.Name}={(next == State.Ok ? "ok" : "ng")} [{detail}] 起動から {Time.realtimeSinceStartup:F1} 秒 / {SystemInfo.deviceModel} / {buildInfo}");
            if (!changed) return;
            // Sentry が 1 つの issue にまとめるよう、値を入れない。
            if (next == State.Ng) Debug.LogError($"[Health] {signal.Name} の信号が来ない");
            if (signal != microphone) return;
            screen.SetMicrophoneSilent(next == State.Ng);
            if (next != State.Ok) return;
            zeroSwitchedAt = null;
            replugTold = false;
        }

        // 登録したときと、台数が変わったときに呼ばれる。挿し直しても 0 のままなら、もう一度頼む。
        void OnDeviceCount(uint count)
        {
            if (count == 0 || !replugTold) return;
            replugTold = false;
            zeroSwitchedAt = null;
            microphone.Waited = 0;
        }

        // Swift の操作で音が戻らなければ AVAudioEngine を試し、それでも 0 なら、USB の挿し直しを頼む。
        // Swift の操作が終わるまで切り替えないのは、途中で入力を閉じると、どの操作で音が戻ったかをログで比べられないため。
        void HandleZeroInput()
        {
            if (microphone.State != State.Ng || !OnElf || !level.inputZero || replugTold) return;
            if (!level.zeroActionsDone && microphone.Waited < ZeroActionsLimitSeconds) return;
            var now = Time.realtimeSinceStartup;
            // 切り替えは 1 回だけにする。Swift の回復が RemoteIO に戻すことがあり、毎回切り替えると、挿し直しを頼む時点が来ない。
            if (zeroSwitchedAt == null && listener.UseProvenInput())
            {
                zeroSwitchedAt = now;
                return;
            }
            if (now - zeroSwitchedAt < SwitchedInputWaitSeconds) return;
            replugTold = true;
            screen.OnMicrophoneNeedsReplug();
        }

        string MicrophoneDetail(State next)
        {
            if (level == null) return "SrdSpeech から level が来ない";
            var input = $"{level.inputMethod} {level.inputRoute}";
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

        bool OutputSounds()
        {
            if (!replyAudio.isPlaying) return false;
            AudioListener.GetOutputData(output, 0);
            return Array.Exists(output, sample => sample != 0f);
        }

        static bool Take(ref bool flag)
        {
            var value = flag;
            flag = false;
            return value;
        }
    }
}
