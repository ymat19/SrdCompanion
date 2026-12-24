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
        // 出力の 1 ブロックを等分した区間の数。区間ごとに 1 ビットで、声が鳴っているかを表す。
        const int Segments = 32;
        // 参照信号は Int16 なので、これより小さい音は 0 になる。0 でないだけで声とみなすと、合成した声の、聞こえない雑音だけの間も声に数える。
        // その間は、音楽が無ければ参照信号が 0 なので数えず、音楽があると数えるので、エコーの減衰が、音楽の間だけ低く測定された。
        const float Audible = 0.5f / 32768f;
        static int sounding;
        static long heardAt = long.MinValue / 2;

        void OnAudioFilterRead(float[] data, int channels)
        {
            var mask = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (Mathf.Abs(data[i]) >= Audible) mask |= 1 << (int)((long)i * Segments / data.Length);
            }
            Volatile.Write(ref sounding, Volatile.Read(ref sounding) | mask);
        }

        // ReplyEchoReference が、出力のブロックごとに呼ぶ。Unity は、音源の OnAudioFilterRead を、AudioListener のものより先に呼ぶ。
        // 返すのは、声が鳴っている区間のビット。
        public static int TakeBlock()
        {
            var voice = Interlocked.Exchange(ref sounding, 0);
            if (voice != 0) Volatile.Write(ref heardAt, Stopwatch.GetTimestamp());
            return voice;
        }

        // 声を、直前の seconds 秒の間に出力したか。AudioSettings.dspTime で比べないのは、アプリの出力が止まると、その時刻も止まるため。
        public static bool HeardWithin(float seconds) => Stopwatch.GetTimestamp() - Volatile.Read(ref heardAt) < seconds * Stopwatch.Frequency;
    }
}
