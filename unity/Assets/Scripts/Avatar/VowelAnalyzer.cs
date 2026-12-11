// TTS の PCM から口の形（あ・い・う・え・お）を推定する。Unity に依存しない純粋な計算。
// 48 kHz を 16 kHz に落として 32 ms ごとにスペクトル包絡を取り、第1・第2フォルマントの位置で母音を近い順に重み付けする。
using System;
using System.Collections.Generic;

namespace SrdCompanion
{
    public sealed class VowelAnalyzer
    {
        public const int InputRate = 48000;
        public const int Rate = 16000;
        const int Decimate = InputRate / Rate;
        public const int FrameSize = 512;      // 32 ms
        public const int HopSize = 256;        // 16 ms ごとに1フレーム
        public static float HopMs => HopSize * 1000f / Rate;

        /// <summary>あ い う え お の順</summary>
        public const int VowelCount = 5;

        // 日本語の成人女性の母音の F1, F2（Hz）のおおよその値
        static readonly float[] RefF1 = { 850f, 330f, 370f, 560f, 520f };
        static readonly float[] RefF2 = { 1400f, 2750f, 1550f, 2300f, 900f };

        readonly List<float> _samples = new List<float>();
        readonly List<Frame> _frames = new List<Frame>();
        readonly float[] _re = new float[FrameSize];
        readonly float[] _im = new float[FrameSize];
        readonly float[] _mag = new float[FrameSize / 2];
        readonly float[] _smooth = new float[FrameSize / 2];
        readonly float[] _w = new float[VowelCount];
        static readonly float[] Window = MakeWindow();
        int _carry; // 間引きの位相（前のチャンクの続き）
        float _acc;

        public struct Frame
        {
            /// <summary>フレームの RMS（0〜1）</summary>
            public float rms;
            /// <summary>あいうえお の重み（合計 1。無声なら全部 0）</summary>
            public float a, i, u, e, o;
            public float f1, f2;
        }

        public int FrameCount => _frames.Count;

        public void Clear()
        {
            _samples.Clear();
            _frames.Clear();
            _carry = 0;
            _acc = 0;
        }

        /// <summary>48 kHz モノラル 16bit little-endian PCM を足す。足したぶんだけフレームを計算する</summary>
        public void AddPcm16(byte[] pcm, int offset = 0, int length = -1)
        {
            if (pcm == null) return;
            if (length < 0) length = pcm.Length - offset;
            int end = offset + (length & ~1);
            for (int p = offset; p < end; p += 2)
            {
                short s = (short)(pcm[p] | (pcm[p + 1] << 8));
                _acc += s / 32768f;
                if (++_carry == Decimate)
                {
                    _samples.Add(_acc / Decimate); // 3点平均で簡易ローパスして間引く
                    _acc = 0;
                    _carry = 0;
                }
            }
            while ((_frames.Count * HopSize) + FrameSize <= _samples.Count) _frames.Add(Analyze(_frames.Count * HopSize));
        }

        /// <summary>声の開始からの ms のフレーム。範囲外なら false</summary>
        public bool TryGetFrameAt(float ms, out Frame frame)
        {
            int idx = (int)(ms / HopMs);
            if (idx < 0 || idx >= _frames.Count)
            {
                frame = default;
                return false;
            }
            frame = _frames[idx];
            return true;
        }

        public Frame GetFrame(int index) => _frames[index];

        Frame Analyze(int start)
        {
            double energy = 0;
            for (int n = 0; n < FrameSize; n++)
            {
                float x = _samples[start + n];
                // 高域強調（フォルマントを見やすくする）
                float prev = start + n > 0 ? _samples[start + n - 1] : 0f;
                _re[n] = (x - 0.95f * prev) * Window[n];
                _im[n] = 0;
                energy += x * x;
            }
            var f = new Frame { rms = (float)Math.Sqrt(energy / FrameSize) };
            if (f.rms < 0.005f) return f; // 無音

            Fft(_re, _im);
            int bins = FrameSize / 2;
            for (int k = 0; k < bins; k++) _mag[k] = (float)Math.Log(1e-9 + _re[k] * _re[k] + _im[k] * _im[k]);
            // 声の高さの倍音をならして包絡にする（約 ±250 Hz）
            const int half = 8;
            for (int k = 0; k < bins; k++)
            {
                float sum = 0;
                int cnt = 0;
                for (int j = Math.Max(0, k - half); j <= Math.Min(bins - 1, k + half); j++) { sum += _mag[j]; cnt++; }
                _smooth[k] = sum / cnt;
            }
            float binHz = (float)Rate / FrameSize;
            float f1 = Peak(250f, 1000f, binHz);
            float f2 = Peak(Math.Max(f1 + 350f, 800f), 3200f, binHz);
            f.f1 = f1;
            f.f2 = f2;

            // 対数周波数での距離で重み付け
            var w = _w;
            float total = 0;
            for (int v = 0; v < VowelCount; v++)
            {
                float d1 = (float)Math.Log(f1 / RefF1[v]) / 0.25f;
                float d2 = (float)Math.Log(f2 / RefF2[v]) / 0.20f;
                w[v] = (float)Math.Exp(-(d1 * d1 + d2 * d2));
                total += w[v];
            }
            if (total <= 1e-6f) { f.a = 1; return f; }
            f.a = w[0] / total; f.i = w[1] / total; f.u = w[2] / total; f.e = w[3] / total; f.o = w[4] / total;
            return f;
        }

        float Peak(float lo, float hi, float binHz)
        {
            int a = Math.Max(1, (int)(lo / binHz));
            int b = Math.Min(_smooth.Length - 2, (int)(hi / binHz));
            int best = a;
            for (int k = a; k <= b; k++) if (_smooth[k] > _smooth[best]) best = k;
            // 放物線補間で bin より細かく
            float y0 = _smooth[best - 1], y1 = _smooth[best], y2 = _smooth[best + 1];
            float den = y0 - 2 * y1 + y2;
            float shift = Math.Abs(den) > 1e-6f ? 0.5f * (y0 - y2) / den : 0f;
            return (best + Math.Max(-0.5f, Math.Min(0.5f, shift))) * binHz;
        }

        static float[] MakeWindow()
        {
            var w = new float[FrameSize];
            for (int n = 0; n < FrameSize; n++) w[n] = 0.5f - 0.5f * (float)Math.Cos(2 * Math.PI * n / (FrameSize - 1));
            return w;
        }

        /// <summary>基数2の FFT（その場で計算）</summary>
        static void Fft(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                float wr = (float)Math.Cos(ang), wi = (float)Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    float cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int p = i + k, q = i + k + len / 2;
                        float tr = re[q] * cr - im[q] * ci, ti = re[q] * ci + im[q] * cr;
                        re[q] = re[p] - tr; im[q] = im[p] - ti;
                        re[p] += tr; im[p] += ti;
                        float ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }
    }
}
