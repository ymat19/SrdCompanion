using System.Runtime.InteropServices;
using UnityEngine;

namespace SrdCompanion
{
    // Item 36。AudioListener と同じ GameObject に置き、Unity が鳴らした音声の最終のミックス（返答と試し聞き）を、AEC の参照信号として
    // Swift（SrdEcho.swift）に渡す。OnAudioFilterRead は Unity のオーディオスレッドで呼ばれるので、出力のサンプルレートは
    // Awake で読んでおく。data は書き換えない（鳴らす音声は変えない）。
    [RequireComponent(typeof(AudioListener))]
    public sealed class ReplyEchoReference : MonoBehaviour
    {
        int sampleRate;

        void Awake()
        {
            sampleRate = AudioSettings.outputSampleRate;
            Debug.Log($"[ReplyEchoReference] AEC の参照信号を Swift に渡す: 出力のサンプルレート {sampleRate} Hz");
        }

        void OnAudioFilterRead(float[] data, int channels)
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_PushReference(data, data.Length, channels, sampleRate);
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdSpeech_PushReference(float[] data, int count, int channels, int sampleRate);
#endif
    }
}
