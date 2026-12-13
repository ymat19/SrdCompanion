// 端末内の音声認識（Apple の SpeechAnalyzer）を ChatdollKit の SpeechListener にする。
// ChatdollKit の公式の差し込み口: SpeechListenerBase が声の区切り（VAD）と録音をし、ProcessTranscriptionAsync で1発話を文字にする
// （OpenAISpeechListener などと同じ形）。文字にするのは Plugins/iOS/SrdcSpeech.swift。
// エディタとシミュレータ以外の iOS 以外では使わない（空文字を返す）。
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using ChatdollKit.SpeechListener;
using Cysharp.Threading.Tasks;
using Sentry;
using UnityEngine;
// Unity では Sentry.Unity.SentrySdk を使う（Sentry.SentrySdk は SDK の内部用で見えない。DisplayModeController と同じ）
using SentrySdk = Sentry.Unity.SentrySdk;

namespace SrdCompanion.Chatdoll
{
    public class AppleSpeechListener : SpeechListenerBase
    {
        /// <summary>文字にできなかった（理由）、またはマイクか音声認識が許可されていない。CompanionHud が利用者の吹き出しに出す。
        /// 失敗そのものは ChatdollKit（SpeechListenerBase）が Debug.LogError に書き、Sentry Unity SDK がイベントとして送る</summary>
        public static event Action<string> RecognitionFailed;

        delegate void SpeechCallback(int id, IntPtr text, IntPtr error);

        delegate void PrepareCallback(int status);

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")] static extern void srdc_speech_transcribe(int id, float[] samples, int count, int sampleRate, SpeechCallback callback);
        [DllImport("__Internal")] static extern void srdc_app_prepare(PrepareCallback callback);
#else
        static void srdc_speech_transcribe(int id, float[] samples, int count, int sampleRate, SpeechCallback callback) => callback(id, IntPtr.Zero, IntPtr.Zero);
        static void srdc_app_prepare(PrepareCallback callback) => callback(0);
#endif

        /// <summary>声の経路の状態の記録（info: Debug.Log と Sentry のブレッドクラム。Sentry は Log をブレッドクラムにしない設定なので明示する）。
        /// 発話の本文は渡さないこと。本番の Bugsink は Sentry Logs を受け取らない（イベントだけ）ので、状態はエラーのイベントに付くブレッドクラムで届ける</summary>
        public static void Trace(string message)
        {
            Debug.Log($"[speech] {message}");
            SentrySdk.AddBreadcrumb(message, "speech", level: BreadcrumbLevel.Info);
        }

        /// <summary>声の経路が黙って止まる・捨てる箇所。Sentry がイベントにする</summary>
        public static void TraceError(string message) => Debug.LogError($"[speech] {message}");

        SpeechPathMonitor _monitor;

        [AOT.MonoPInvokeCallback(typeof(PrepareCallback))]
        static void OnPrepared(int status)
        {
            if (status == 0)
            {
                UniTask.Post(() => Trace("マイクと音声認識は許可済み"));
                return;
            }
            var reason = status == 1 ? "マイクが許可されていない" : "音声認識が許可されていない";
            // どのスレッドから呼ばれるかは決まっていないので、メインスレッドで知らせる
            UniTask.Post(() =>
            {
                Debug.LogError($"AppleSpeechListener: {reason}");
                RecognitionFailed?.Invoke(reason);
            });
        }

        /// <summary>起動時にマイクと音声認識の許可を求める（結果は記録に残す）</summary>
        void Awake()
        {
            _monitor = new SpeechPathMonitor(Trace, TraceError, checkMicrophone: !Application.isEditor);
            srdc_app_prepare(OnPrepared);
        }

        protected override void Update()
        {
            base.Update();
            if (microphoneManager == null) return;
            _monitor.Tick(Time.time, microphoneManager.IsRecording, microphoneManager.CurrentSamples, microphoneManager.CurrentVolumeDb,
                IsRecording, microphoneManager.NoiseGateThresholdDb, MinRecordingDuration, MaxRecordingDuration);
        }

        static int _nextId;
        static readonly ConcurrentDictionary<int, UniTaskCompletionSource<string>> Pending = new();

        [AOT.MonoPInvokeCallback(typeof(SpeechCallback))]
        static void OnResult(int id, IntPtr text, IntPtr error)
        {
            if (!Pending.TryRemove(id, out var tcs)) return;
            if (error != IntPtr.Zero) tcs.TrySetException(new Exception(Marshal.PtrToStringUTF8(error)));
            else tcs.TrySetResult(text != IntPtr.Zero ? Marshal.PtrToStringUTF8(text) : string.Empty);
        }

        protected override async UniTask<string> ProcessTranscriptionAsync(float[] samples, int sampleRate, CancellationToken token)
        {
            int id = Interlocked.Increment(ref _nextId);
            var tcs = new UniTaskCompletionSource<string>();
            Pending[id] = tcs;
            _monitor.TranscriptionStarted(Time.time, sampleRate > 0 ? (float)samples.Length / sampleRate : 0f);
            srdc_speech_transcribe(id, samples, samples.Length, sampleRate, OnResult);
            try
            {
                var text = await tcs.Task.AttachExternalCancellation(token);
                await UniTask.SwitchToMainThread();
                text = text?.Trim() ?? string.Empty;
                _monitor.TranscriptionFinished(Time.time, text.Length);
                return text;
            }
            catch (OperationCanceledException)
            {
                Pending.TryRemove(id, out _);
                await UniTask.SwitchToMainThread();
                _monitor.TranscriptionEnded(Time.time, "キャンセル");
                throw;
            }
            catch (Exception e)
            {
                // 失敗はそのまま ChatdollKit に返す（SpeechListenerBase が LogError に書き、Sentry が拾う）。画面の状態にも出す
                await UniTask.SwitchToMainThread();
                _monitor.TranscriptionEnded(Time.time, "失敗");
                RecognitionFailed?.Invoke($"音声認識: {e.Message}");
                throw;
            }
        }
    }
}
