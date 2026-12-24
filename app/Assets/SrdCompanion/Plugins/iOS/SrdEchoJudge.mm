// Item 94。返答を待つ間の一言が鳴っている間にマイクに入った音が、一言のエコーだけか、利用者の声も入っているかを、参照信号と
// 比べて決める。SrdEcho.swift が、16000 Hz に変換した参照信号と、AEC を通す前のマイクの音声を、10 ms ごとに渡す。
// AEC が適応する前（起動してから数分）は、エコーが残り、VAD はエコーも発話とみなす。認識した文字を句と比べる方法だけに頼らないのは、
// エコーが句と違う表記で認識されることがあるためである。
// WebRTC の EchoDetector（residual_echo_likelihood）を使わないのは、エコーが残っているかを音量の相関で返すもので、エコーに
// 利用者の声が重なっているかは返さないためである。Apple の API でエコーと利用者の声を分けるのは voice processing だけで、
// USB のマイクの経路では使っていない（docs/architecture.md の「エコーキャンセル」）。
// FFT に Accelerate を使わないのは、同じコードを Linux でビルドして、誤判定の割合を測るためである。
#include <algorithm>
#include <cmath>
#include <complex>
#include <cstdint>
#include <cstring>
#include <vector>

namespace {

constexpr int kSampleRate = 16000;
constexpr int kHop = 160;
constexpr int kFft = 512;
constexpr int kBands = 12;
constexpr float kLowHz = 200.0f;
constexpr float kHighHz = 6000.0f;
constexpr int kHistory = 600;
constexpr float kFloorDb = -100.0f;
// 一言が鳴る前の雑音を測る長さと、その下から取る割合。直前に利用者が話しているので、中央値では声の大きさになる。
constexpr int kNoiseFrames = 300;
constexpr int kMinNoiseFrames = 30;
constexpr float kNoisePercentile = 0.2f;
constexpr float kNoiseMarginDb = 3.0f;
// エコーの遅れを探す範囲。実機の測定は 216〜266 ms。
constexpr int kMaxLag = 40;
// 部屋の響きで、エコーの音量が 10 ms ごとに下がる量。残響時間 0.6、0.9、1.2 秒に当たる。部屋によって違うので、マイクの音に最も
// 近いものを使う。1 つに決めると、それより響く部屋で、エコーの響きを利用者の声と誤る。
constexpr float kDecaysDb[] = {1.0f, 0.67f, 0.5f};
// 参照信号のこの範囲（最大から）だけで、帯域ごとの音量の差を決める。
constexpr float kActiveRangeDb = 30.0f;
constexpr float kAudibleDb = 8.0f;
// エコーから予想した音量をこれだけ超えた成分を、利用者の声とみなす。
constexpr float kExcessDb = 10.0f;
// スピーカーの歪みで、参照信号に無い帯域に出る音の範囲（同じ時点のエコーの最大から）。
constexpr float kDistortionDb = 30.0f;
// 利用者の声があるとみなす、超えた成分の割合と数。
constexpr float kUserRatio = 0.04f;
constexpr int kUserCells = 40;
// 利用者の声が入り始めたとみなす、連続するフレーム数と、その中の超えた成分の数。
constexpr int kOnsetFrames = 5;
constexpr int kOnsetCells = 8;

using Bands = float[kBands];

float Percentile(std::vector<float>& values, float p) {
    const auto at = values.begin() + static_cast<int>((values.size() - 1) * p);
    std::nth_element(values.begin(), at, values.end());
    return *at;
}

struct Spectrum {
    float window[kFft];
    std::complex<float> twiddle[kFft / 2];
    int band[kFft / 2] = {};
    int width[kBands] = {};

    Spectrum() {
        for (int i = 0; i < kFft; i++) window[i] = 0.5f - 0.5f * std::cos(2.0f * static_cast<float>(M_PI) * i / kFft);
        for (int i = 0; i < kFft / 2; i++) twiddle[i] = std::polar(1.0f, -2.0f * static_cast<float>(M_PI) * i / kFft);
        for (int i = 0; i < kFft / 2; i++) {
            const float hz = static_cast<float>(i) * kSampleRate / kFft;
            const int b = static_cast<int>(std::floor(std::log(std::max(hz, 1.0f) / kLowHz) / std::log(kHighHz / kLowHz) * kBands));
            band[i] = hz >= kLowHz && b < kBands ? b : -1;
            if (band[i] >= 0) width[band[i]]++;
        }
    }

    void Measure(const float* samples, float* out) const {
        std::complex<float> x[kFft];
        for (int i = 0, j = 0; i < kFft; i++) {
            x[j] = samples[i] * window[i];
            int bit = kFft >> 1;
            for (; j & bit; bit >>= 1) j ^= bit;
            j ^= bit;
        }
        for (int length = 2; length <= kFft; length <<= 1) {
            for (int i = 0; i < kFft; i += length) {
                for (int k = 0; k < length / 2; k++) {
                    const auto odd = x[i + k + length / 2] * twiddle[k * (kFft / length)];
                    x[i + k + length / 2] = x[i + k] - odd;
                    x[i + k] += odd;
                }
            }
        }
        float sums[kBands] = {};
        for (int i = 0; i < kFft / 2; i++) {
            if (band[i] >= 0) sums[band[i]] += std::norm(x[i]);
        }
        for (int b = 0; b < kBands; b++) out[b] = std::max(kFloorDb, 10.0f * std::log10(sums[b] / width[b] / kFft + 1e-10f));
    }
};

struct Judge {
    Spectrum spectrum;
    float refSamples[kFft] = {};
    float micSamples[kFft] = {};
    Bands ref[kHistory];
    Bands mic[kHistory];
    bool voiced[kHistory];
    // 声（返答、試し聞き、一言）が最後に鳴ったフレーム。
    int64_t voicedAt = -kFft;
    int64_t count = 0;
    int64_t begin = 0;
    Bands noise;

    static void Shift(float* samples, const int16_t* added) {
        std::memmove(samples, samples + kHop, sizeof(float) * (kFft - kHop));
        for (int i = 0; i < kHop; i++) samples[kFft - kHop + i] = added[i] / 32768.0f;
    }

    void Push(const int16_t* reference, const int16_t* input, bool voice) {
        Shift(refSamples, reference);
        Shift(micSamples, input);
        const int at = count % kHistory;
        spectrum.Measure(refSamples, ref[at]);
        spectrum.Measure(micSamples, mic[at]);
        if (voice) voicedAt = count;
        voiced[at] = count - voicedAt <= kFft / kHop;
        count++;
    }

    // 参照信号が無音のフレームで測らないのは、音楽と環境音を流す間は無音にならないためである。流している間の雑音には、小さくした
    // 音楽のエコーも入る。
    void Begin() {
        begin = count;
        std::vector<float> values;
        for (int b = 0; b < kBands; b++) {
            values.clear();
            for (int64_t t = std::max<int64_t>(0, count - kNoiseFrames); t < count; t++) {
                if (!voiced[t % kHistory]) values.push_back(mic[t % kHistory][b]);
            }
            noise[b] = static_cast<int>(values.size()) < kMinNoiseFrames ? -60.0f : Percentile(values, kNoisePercentile) + kNoiseMarginDb;
        }
    }

    struct Fit {
        float cost = 1e9f;
        int lag = 0;
        int audible = 0;
        int excess = 0;
        // 利用者の声が入り始めたフレーム。無ければ -1。
        int onset = -1;
    };

    // 参照信号から、遅れが lag、響きの減り方が decay のときのマイクの音量を予想し、実際の音量と比べる。
    Fit Compare(int64_t first, int frames, int lag, float decay) const {
        const int lead = static_cast<int>(std::min<int64_t>(kMaxLag, first));
        std::vector<float> envelope(frames * kBands);
        Bands held;
        Bands peak;
        std::fill(held, held + kBands, kFloorDb);
        std::fill(peak, peak + kBands, kFloorDb);
        for (int t = -lead; t < frames - lag; t++) {
            for (int b = 0; b < kBands; b++) {
                const float value = ref[(first + t) % kHistory][b];
                held[b] = std::max(value, held[b] - decay);
                peak[b] = std::max(peak[b], value);
                if (t + lag >= 0) envelope[(t + lag) * kBands + b] = held[b];
            }
        }
        Bands gain;
        std::vector<float> differences;
        for (int b = 0; b < kBands; b++) {
            differences.clear();
            for (int t = 0; t < frames; t++) {
                const float e = envelope[t * kBands + b];
                if (e > peak[b] - kActiveRangeDb && e > kFloorDb + 20.0f) differences.push_back(mic[(first + t) % kHistory][b] - e);
            }
            gain[b] = differences.empty() ? kFloorDb : Percentile(differences, 0.5f);
        }
        Fit fit;
        float cost = 0;
        std::vector<int> totals(frames + 1);
        for (int t = 0; t < frames; t++) {
            float loudest = kFloorDb;
            for (int b = 0; b < kBands; b++) loudest = std::max(loudest, envelope[t * kBands + b] + gain[b]);
            for (int b = 0; b < kBands; b++) {
                const float heard = std::max(mic[(first + t) % kHistory][b], noise[b]);
                const float expected = std::max(envelope[t * kBands + b] + gain[b], noise[b]);
                if (heard <= noise[b] + kAudibleDb && expected <= noise[b] + kAudibleDb) continue;
                fit.audible++;
                cost += std::abs(heard - expected);
                if (heard - std::max(expected, loudest - kDistortionDb) > kExcessDb) fit.excess++;
            }
            totals[t + 1] = fit.excess;
            const int from = std::max(0, t + 1 - kOnsetFrames);
            if (fit.onset < 0 && totals[t + 1] - totals[from] >= kOnsetCells) fit.onset = from;
        }
        if (fit.audible > 0) fit.cost = cost / fit.audible;
        fit.lag = lag;
        return fit;
    }

    // マイクの音量との差が最も小さい遅れと減り方で決める。
    bool Evaluate(double* out) const {
        const int64_t first = std::max(begin, count - kHistory + kMaxLag + 1);
        const int frames = static_cast<int>(count - first);
        out[0] = out[1] = out[2] = out[3] = 0;
        if (frames <= 0) return false;
        Fit best;
        for (int lag = 0; lag <= std::min<int64_t>(kMaxLag, first) && lag < frames; lag++) {
            const Fit fit = Compare(first, frames, lag, kDecaysDb[0]);
            if (fit.cost < best.cost) best = fit;
        }
        const int lag = best.lag;
        for (const float decay : kDecaysDb) {
            const Fit fit = Compare(first, frames, lag, decay);
            if (fit.cost < best.cost) best = fit;
        }
        if (best.audible == 0) return false;
        out[0] = static_cast<double>(best.excess) / best.audible;
        out[1] = best.excess;
        out[2] = best.lag * 10;
        out[3] = static_cast<double>(count - first - std::max(best.onset, 0)) * kHop / kSampleRate;
        return out[0] > kUserRatio && best.excess >= kUserCells;
    }
};

}  // namespace

extern "C" {

void* SrdEchoJudge_Create() { return new Judge(); }

void SrdEchoJudge_Destroy(void* judge) { delete static_cast<Judge*>(judge); }

// voice は、この 10 ms の参照信号に、声が入っているか。
void SrdEchoJudge_Push(void* judge, const int16_t* reference, const int16_t* input, int32_t voice) { static_cast<Judge*>(judge)->Push(reference, input, voice != 0); }

// 一言が鳴り始めた。
void SrdEchoJudge_Begin(void* judge) { static_cast<Judge*>(judge)->Begin(); }

// 鳴り始めてから今までに、利用者の声が入ったか。out は、超えた成分の割合、数、エコーの遅れ（ミリ秒）、声が
// 入り始めてから今までの秒。
int32_t SrdEchoJudge_Evaluate(void* judge, double* out) { return static_cast<Judge*>(judge)->Evaluate(out) ? 1 : 0; }

}
