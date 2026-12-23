using System;
using System.Collections.Generic;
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
    public sealed class DeviceHealth : MonoBehaviour
    {
        [SerializeField] string buildInfo;
        [SerializeField] PortraitSRDManager manager;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] CompanionScreen screen;

        const string ProvenInputPrefsKey = "DeviceHealth.ProvenInputBuild";
        // Swift は、音声が 1 サンプルも来ないときと、0 のサンプルだけのときに、level を -160 で送る。
        const float SilentDb = -159f;
        // 発話区間がこの数だけ続けて、認識の結果を 1 つも生まなければ、音声認識の信号を待ち始める。1 つで始めないのは、
        // 物音だけの区間があるため。こちらで決めた値。
        const int UnrecognizedSegments = 5;
        const float MaxStepSeconds = 1f;

        enum State
        {
            Unknown,
            Ok,
            Ng,
        }

        sealed class Signal
        {
            public string Name;
            // 動いているはずの間、信号が来なくても待つ秒数。どれも、こちらで決めた値。
            public float GraceSeconds;
            public Func<bool> Expected;
            public Func<bool> Observed;
            public Action<State> Changed;
            public State State;
            public float Waited;
        }

        readonly float[] output = new float[256];
        List<Signal> signals;
        AudioSource replyAudio;
        bool inputSounded;
        bool recognized;
        int unrecognized;
        bool switchedInput;

        void Start()
        {
            replyAudio = listener.GetComponent<SpeechController>().AudioSource;
            signals = new List<Signal>
            {
                new()
                {
                    Name = "microphone", GraceSeconds = 10,
                    // エディタでは Swift のプラグインが動かない。
                    Expected = () => !Application.isEditor,
                    Observed = () => Take(ref inputSounded),
                    Changed = OnMicrophoneChanged,
                },
                new()
                {
                    Name = "speechRecognition", GraceSeconds = 10,
                    Expected = () => unrecognized >= UnrecognizedSegments,
                    Observed = () => Take(ref recognized),
                },
                new()
                {
                    Name = "voiceOutput", GraceSeconds = 3,
                    Expected = () => replyAudio.isPlaying && !screen.SoundOff,
                    Observed = OutputSounds,
                },
                new()
                {
                    Name = "stereoDisplay", GraceSeconds = 30,
                    Expected = () => SRDApplicationContext.ConnectedDeviceCount > 0,
                    Observed = () => manager.IsConnectionActive,
                },
            };
            listener.NativeEventReceived += OnNativeEvent;
            if (PlayerPrefs.GetString(ProvenInputPrefsKey, "") == buildInfo) SwitchInput("このビルドの前の起動で、切り替えたあとに音が入った");
        }

        void OnDestroy()
        {
            if (listener != null) listener.NativeEventReceived -= OnNativeEvent;
        }

        void OnNativeEvent(SrdSpeechEvent e)
        {
            switch (e.kind)
            {
                case "level":
                    if (e.levelDb > SilentDb) inputSounded = true;
                    break;
                case "vadStart":
                    // 返答の再生中と、聞き取りを止めている間の音声は、SpeechAnalyzer に渡らない。
                    if (listener.IsEnabled && !replyAudio.isPlaying) unrecognized++;
                    break;
                case "partial":
                case "turn":
                    if (string.IsNullOrEmpty(e.text)) break;
                    recognized = true;
                    unrecognized = 0;
                    break;
            }
        }

        void Update()
        {
            // 前面にない間と、割り込み（電話など）の間は、入力も表示も止まるのが正しい。
            if (!Application.isFocused) return;
            // バックグラウンドで止まっていた時間を、待った時間に数えない。
            var step = Mathf.Min(Time.unscaledDeltaTime, MaxStepSeconds);
            foreach (var signal in signals)
            {
                if (signal.Observed())
                {
                    signal.Waited = 0;
                    Change(signal, State.Ok);
                }
                else if (!signal.Expected())
                {
                    signal.Waited = 0;
                }
                else
                {
                    signal.Waited += step;
                    if (signal.Waited >= signal.GraceSeconds) Change(signal, State.Ng);
                }
            }
        }

        void Change(Signal signal, State next)
        {
            if (signal.State == next) return;
            var previous = signal.State;
            signal.State = next;
            // 形式は device-health.py が読む。
            Debug.Log($"[Health] {signal.Name}={(next == State.Ok ? "ok" : "ng")} 起動から {Time.realtimeSinceStartup:F1} 秒 {buildInfo}");
            // Sentry が 1 つの issue にまとめるよう、値を入れない。
            if (next == State.Ng) Debug.LogError($"[Health] {signal.Name} の信号が来ない");
            signal.Changed?.Invoke(previous);
        }

        void OnMicrophoneChanged(State previous)
        {
            var microphone = signals[0];
            screen.SetMicrophoneSilent(microphone.State == State.Ng);
            if (microphone.State == State.Ng)
            {
                // 1 度でも音が入った経路は動くので、切り替えない（そのあと音が消えたときは、Swift が開き直す）。
                if (previous == State.Unknown) SwitchInput("起動してから 1 度も音が入らない");
            }
            else if (switchedInput)
            {
                // 切り替えたら音が入ったときだけ、次の起動から待たずに切り替える。マイクが 0 のサンプルだけになる症状（Item 92）では、
                // どちらの方式でも音が入らないので、保存しない。新しいビルドでは buildInfo が変わり、また新しい方式から試す。
                PlayerPrefs.SetString(ProvenInputPrefsKey, buildInfo);
                PlayerPrefs.Save();
            }
        }

        // 新しい方式の入力から、それより前に実機で動いていた方式に切り替える。新しいビルドの経路は、信号が来るまで試用とみなす。
        // Android の A/B アップデートが、起動の成功を印すまで元のスロットに戻せるようにしているのと同じ考え方
        // （https://source.android.com/docs/core/ota/ab）。
        void SwitchInput(string reason)
        {
            switchedInput = listener.UseProvenInput();
            Debug.Log($"[Health] microphone の方式を切り替え{(switchedInput ? "た" : "なかった（もう切り替わっている）")}: {reason}");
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
