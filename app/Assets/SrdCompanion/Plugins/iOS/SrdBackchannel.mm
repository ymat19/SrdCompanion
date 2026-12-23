// Item 94。利用者が話している間に、相槌とうなずきを返してよい時点を、声の高さから決める。SrdSpeech.swift の feed が、16000 Hz に
// 変換して AEC を通したあとの音声を渡す。
// 規則と値は、Ward と Tsukahara「Prosodic features which cue back-channel responses in English and Japanese」（Journal of
// Pragmatics 32、2000）の日本語の規則である。直近 1 分の声の高さの下から 28% より低い区間が 110 ms 続き、その前に 700 ms 以上
// 話していて、前の相槌から 1 秒以上たっていれば、350 ms 後に相槌を打つ。
// 京都大学の MaAI（相槌とうなずきを予測する学習済みのモデル）を使わないのは、Python と PyTorch のパッケージで、iOS で動かす
// 方法が公開されておらず、バックエンドで動かすと、マイクの音声を端末の外に送ることになるためである。iOS にも、話している
// 途中の声の高さを返す API は無い（SFVoiceAnalytics は、認識が終わった区間の値だけを返す）。
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace {

constexpr int kSampleRate = 16000;
constexpr int kHop = 160;
constexpr int kWindow = 480;
// 声の高さの範囲（75〜400 Hz）。
constexpr int kMinLag = kSampleRate / 400;
constexpr int kMaxLag = kSampleRate / 75;
constexpr int kHistory = kWindow + kMaxLag;
constexpr float kVoicedCorrelation = 0.6f;

// 論文の P1〜P5（フレームは 10 ms）。
constexpr float kLowPercentile = 0.28f;
constexpr int kLowFrames = 11;
constexpr int kMinSpeechFrames = 70;
constexpr int kMinIntervalFrames = 100;
constexpr int kWaitFrames = 35;
// 論文の 4 節の実装の値。無音がこのフレーム数までなら同じ発話とみなし、高さの無いフレームは、このフレーム数まで直前の高さを引き継ぐ。
constexpr int kSpeechGapFrames = 25;
constexpr int kPitchHoldFrames = 8;
// 高さと音量の分布を数える長さ（1 分）。
constexpr int kDistributionFrames = 6000;
// 高さの分布を使い始める、声のあるフレームの数（自前で決めた値）。これより少ないと、下から 28% の値が定まらない。
constexpr int kMinVoicedFrames = 50;
// 声と雑音の音量の差がこれより小さい間は、話しているとみなさない（自前で決めた値）。
constexpr float kMinSpeechRangeDb = 12.0f;
// 相槌を打つ時点で、直近のこのフレーム数に声があれば、利用者は話し続けているとみなす。
constexpr int kSpeakingFrames = 10;
// 相槌を打つ時点で声が途切れていたとき、話し始めるのを待つフレーム数。
constexpr int kResumeFrames = 50;

// 値を等間隔の区切りで数え、直近 kDistributionFrames 個の、下から p の値を返す。
template <int Bins>
struct Distribution {
    float low;
    float step;
    int counts[Bins] = {};
    int16_t ring[kDistributionFrames] = {};
    int size = 0;
    int next = 0;

    Distribution(float low, float high) : low(low), step((high - low) / Bins) {}

    void Add(float value) {
        const int bin = std::clamp(static_cast<int>((value - low) / step), 0, Bins - 1);
        if (size == kDistributionFrames) {
            counts[ring[next]]--;
        } else {
            size++;
        }
        ring[next] = static_cast<int16_t>(bin);
        counts[bin]++;
        next = (next + 1) % kDistributionFrames;
    }

    float Percentile(float p) const {
        const float target = p * size;
        int seen = 0;
        for (int i = 0; i < Bins; i++) {
            seen += counts[i];
            if (seen > target) return low + step * i;
        }
        return low + step * Bins;
    }
};

struct Backchannel {
    float samples[kHistory] = {};
    float pending[kHop] = {};
    int pendingCount = 0;
    // 高さは 1 オクターブを 1 とする対数、音量は dB で数える。
    Distribution<240> pitches{std::log2(75.0f), std::log2(400.0f)};
    Distribution<120> levels{-120.0f, 0.0f};
    int64_t frame = 0;
    int64_t speechStart = -1;
    int64_t lastSpeech = -1000;
    int64_t lastPitch = -1000;
    float heldPitch = 0;
    int lowFrames = 0;
    int64_t lastCue = -1000;
    int64_t dueAt = -1;
    int64_t giveUpAt = -1;
};

float FindPitch(const float* samples) {
    // いまの窓と、lag だけ前の窓の正規化した相関。最大に近い相関のうち、最も短い lag を選ぶ（1 オクターブ低い値を選ばないため）。
    const float* current = samples + kHistory - kWindow;
    float energy = 0;
    for (int i = 0; i < kWindow; i++) energy += current[i] * current[i];
    if (energy <= 0) return 0;
    float correlations[kMaxLag + 1] = {};
    float best = 0;
    for (int lag = kMinLag; lag <= kMaxLag; lag++) {
        const float* past = current - lag;
        float cross = 0;
        float pastEnergy = 0;
        for (int i = 0; i < kWindow; i++) {
            cross += current[i] * past[i];
            pastEnergy += past[i] * past[i];
        }
        correlations[lag] = pastEnergy > 0 ? cross / std::sqrt(energy * pastEnergy) : 0;
        best = std::max(best, correlations[lag]);
    }
    if (best < kVoicedCorrelation) return 0;
    for (int lag = kMinLag + 1; lag < kMaxLag; lag++) {
        if (correlations[lag] >= best * 0.9f && correlations[lag] >= correlations[lag - 1] && correlations[lag] >= correlations[lag + 1]) {
            return static_cast<float>(kSampleRate) / lag;
        }
    }
    return 0;
}

// 1 フレームを処理し、SrdBackchannel_Push の戻り値のビットを返す。
int Step(Backchannel& state) {
    std::memmove(state.samples, state.samples + kHop, sizeof(float) * (kHistory - kHop));
    std::memcpy(state.samples + kHistory - kHop, state.pending, sizeof(float) * kHop);
    state.frame++;
    float energy = 0;
    for (float value : state.pending) energy += value * value;
    const float level = 10 * std::log10(energy / kHop + 1e-12f);
    state.levels.Add(level);
    const float quiet = state.levels.Percentile(0.01f);
    const float loud = state.levels.Percentile(0.99f);
    const bool speech = loud - quiet >= kMinSpeechRangeDb && level >= (quiet + loud) / 2;
    if (speech) {
        if (state.frame - state.lastSpeech > kSpeechGapFrames) state.speechStart = state.frame;
        state.lastSpeech = state.frame;
    }
    if (const float hertz = speech ? FindPitch(state.samples) : 0; hertz > 0) {
        state.heldPitch = std::log2(hertz);
        state.lastPitch = state.frame;
        state.pitches.Add(state.heldPitch);
    }
    const bool low = state.pitches.size >= kMinVoicedFrames && state.frame - state.lastPitch <= kPitchHoldFrames
        && state.heldPitch < state.pitches.Percentile(kLowPercentile);
    state.lowFrames = low ? state.lowFrames + 1 : 0;

    int result = 0;
    // 区間ごとに 1 回だけ数えるので、ちょうど達したフレームで判断する。
    if (state.lowFrames == kLowFrames && state.lastSpeech - state.speechStart >= kMinSpeechFrames
        && state.frame - state.lastCue >= kMinIntervalFrames) {
        state.lastCue = state.frame;
        state.dueAt = state.frame + kWaitFrames;
        state.giveUpAt = state.dueAt + kResumeFrames;
        result |= 1;
    }
    if (state.dueAt >= 0 && state.frame >= state.dueAt) {
        const bool speaking = state.frame - state.lastSpeech <= kSpeakingFrames;
        if (state.frame == state.dueAt && !speaking) result |= 2;
        if (speaking) result |= 4;
        if (speaking || state.frame >= state.giveUpAt) state.dueAt = -1;
    }
    return result;
}

}  // namespace

extern "C" {

void* SrdBackchannel_Create() { return new Backchannel(); }

// 16000 Hz、1ch の音声を渡す。戻り値は、次のビットの和。1: うなずいてよい（低い区間を検出した）。2: 相槌を打つ時点で、利用者の声が
// 途切れている。4: 相槌を打つ時点か、そのあと 0.5 秒以内に、利用者が話している。
int32_t SrdBackchannel_Push(void* opaque, const float* samples, int32_t count) {
    auto& state = *static_cast<Backchannel*>(opaque);
    int result = 0;
    for (int32_t i = 0; i < count; i++) {
        state.pending[state.pendingCount++] = samples[i];
        if (state.pendingCount < kHop) continue;
        state.pendingCount = 0;
        result |= Step(state);
    }
    return result;
}

}  // extern "C"
