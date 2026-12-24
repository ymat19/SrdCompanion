using System.Diagnostics;
using System.Threading;
using UnityEngine;

namespace SrdCompanion
{
    // 声（返答、試し聞き、一言）の AudioSource と同じ GameObject の、uLipSync より後ろに置き、声が鳴っているかを、サンプルから調べる。
    // 音楽と環境音も AudioListener の出力に入るので、AudioListener の出力に音があることは、声が鳴っていることを示さない。
    // AudioSource.isPlaying を使わないのは、スピーカーオフの間も true で、文の中の無音の間も区別できないため。
    public sealed class VoiceSignal : MonoBehaviour
    {
        static int sounding;
        static long heardAt = long.MinValue / 2;

        void OnAudioFilterRead(float[] data, int channels)
        {
            foreach (var sample in data)
            {
                if (sample == 0f) continue;
                Volatile.Write(ref sounding, 1);
                return;
            }
        }

        // ReplyEchoReference が、出力のブロックごとに呼ぶ。Unity は、音源の OnAudioFilterRead を、AudioListener のものより先に呼ぶ。
        public static bool TakeBlock()
        {
            var voice = Interlocked.Exchange(ref sounding, 0) == 1;
            if (voice) Volatile.Write(ref heardAt, Stopwatch.GetTimestamp());
            return voice;
        }

        // 声を、直前の seconds 秒の間に出力したか。AudioSettings.dspTime で比べないのは、アプリの出力が止まると、その時刻も止まるため。
        public static bool HeardWithin(float seconds) => Stopwatch.GetTimestamp() - Volatile.Read(ref heardAt) < seconds * Stopwatch.Frequency;
    }
}
