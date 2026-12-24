using System;
using System.Diagnostics;
using System.Threading;
using UnityEngine;

namespace SrdCompanion
{
    // 声（返答、試し聞き、一言）の AudioSource と同じ GameObject の、uLipSync より後ろに置き、声だけの音を集める。
    // 音楽と環境音も AudioListener の出力に入るので、AudioListener の出力に音があることは、声が鳴っていることを示さない。
    // AudioSource.isPlaying を使わないのは、スピーカーオフの間も true で、文の中の無音の間も区別できないため。
    public sealed class VoiceSignal : MonoBehaviour
    {
        // 出力の 1 ブロックの、声だけの合計。Unity のオーディオスレッドだけが触る。
        static float[] mix = Array.Empty<float>();
        static long heardAt = long.MinValue / 2;

        void OnAudioFilterRead(float[] data, int channels)
        {
            if (mix.Length != data.Length) mix = new float[data.Length];
            for (var i = 0; i < data.Length; i++) mix[i] += data[i];
        }

        // ReplyEchoReference が、出力のブロックごとに呼ぶ。Unity は、音源の OnAudioFilterRead を、AudioListener のものより先に呼ぶ。
        // block に、AudioListener の出力のうち、声だけの音を書く。
        public static void TakeBlock(float[] block)
        {
            Array.Clear(block, 0, block.Length);
            if (mix.Length != block.Length) return;
            Array.Copy(mix, block, mix.Length);
            Array.Clear(mix, 0, mix.Length);
            foreach (var sample in block)
            {
                if (sample == 0f) continue;
                Volatile.Write(ref heardAt, Stopwatch.GetTimestamp());
                return;
            }
        }

        // 声を、直前の seconds 秒の間に出力したか。AudioSettings.dspTime で比べないのは、アプリの出力が止まると、その時刻も止まるため。
        public static bool HeardWithin(float seconds) => Stopwatch.GetTimestamp() - Volatile.Read(ref heardAt) < seconds * Stopwatch.Frequency;
    }
}
