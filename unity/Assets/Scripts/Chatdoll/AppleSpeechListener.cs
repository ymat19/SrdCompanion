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
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class AppleSpeechListener : SpeechListenerBase
    {
        /// <summary>文字にできなかった（理由）。画面や診断用</summary>
        public event Action<string> RecognitionFailed;

        delegate void SpeechCallback(int id, IntPtr text, IntPtr error);

        delegate void PrepareCallback(int status);

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")] static extern void srdc_speech_transcribe(int id, float[] samples, int count, int sampleRate, SpeechCallback callback);
        [DllImport("__Internal")] static extern void srdc_app_prepare(PrepareCallback callback);
#else
        static void srdc_speech_transcribe(int id, float[] samples, int count, int sampleRate, SpeechCallback callback) => callback(id, IntPtr.Zero, IntPtr.Zero);
        static void srdc_app_prepare(PrepareCallback callback) => callback(0);
#endif

        [AOT.MonoPInvokeCallback(typeof(PrepareCallback))]
        static void OnPrepared(int status) { }

        /// <summary>起動時にマイクと音声認識の許可を求める（済んでいれば何も出ない）</summary>
        void Awake() => srdc_app_prepare(OnPrepared);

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
            srdc_speech_transcribe(id, samples, samples.Length, sampleRate, OnResult);
            try
            {
                var text = await tcs.Task.AttachExternalCancellation(token);
                await UniTask.SwitchToMainThread();
                return text?.Trim() ?? string.Empty;
            }
            catch (OperationCanceledException)
            {
                Pending.TryRemove(id, out _);
                throw;
            }
            catch (Exception e)
            {
                await UniTask.SwitchToMainThread();
                Debug.LogWarning($"AppleSpeechListener: {e.Message}");
                RecognitionFailed?.Invoke(e.Message);
                return string.Empty;
            }
        }
    }
}
