using System.Runtime.InteropServices;
using UnityEngine;

namespace SrdCompanion
{
    // Item 36。AudioListener と同じ GameObject に置き、Unity が鳴らした音声の最終のミックス（返答、試し聞き、一言、音楽、環境音）を、AEC の参照信号として
    // Swift（SrdEcho.swift）に渡す。OnAudioFilterRead は Unity のオーディオスレッドで呼ばれるので、出力のサンプルレートは
    // Awake で読んでおく。data は書き換えない（鳴らす音声は変えない）。
    [RequireComponent(typeof(AudioListener))]
    public sealed class ReplyEchoReference : MonoBehaviour
    {
        int sampleRate;
        float[] voice = new float[0];

        void Awake()
        {
            sampleRate = AudioSettings.outputSampleRate;
            Debug.Log($"[ReplyEchoReference] AEC の参照信号を Swift に渡す: 出力のサンプルレート {sampleRate} Hz");
        }

        void OnAudioFilterRead(float[] data, int channels)
        {
            if (voice.Length != data.Length) voice = new float[data.Length];
            VoiceSignal.TakeBlock(voice);
#if UNITY_IOS && !UNITY_EDITOR
            SrdEcho_SetVoice(voice, voice.Length);
            SrdSpeech_PushReference(data, data.Length, channels, sampleRate);
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdEcho_SetVoice(float[] voice, int count);

        [DllImport("__Internal")]
        static extern void SrdSpeech_PushReference(float[] data, int count, int channels, int sampleRate);
#endif
    }
}
