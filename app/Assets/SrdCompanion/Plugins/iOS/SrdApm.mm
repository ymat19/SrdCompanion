// Item 36。WebRTC の AudioProcessing（AEC3）を、SrdEcho.swift から呼ぶための C の関数。webrtc-audio-processing（freedesktop、
// WebRTC の AudioProcessing だけを切り出したもの）を、CI が ios-arm64 の静的ライブラリにビルドして UnityFramework にリンクする
// （docs/development.md の「webrtc-audio-processing」）。
// Swift から C++ を直接呼ばないのは、UnityFramework の Swift 全体に C++ interop を有効にしないためである。Swift には、ここの
// 関数を @_silgen_name で宣言して呼ばせる（SrdEcho.swift）。
// webrtc-audio-processing の pkg-config（webrtc-audio-processing-2.pc）が、利用側の Cflags に書く定義と、iOS 向けにビルドしたときの定義。
#ifndef WEBRTC_LIBRARY_IMPL
#define WEBRTC_LIBRARY_IMPL
#endif
#ifndef WEBRTC_POSIX
#define WEBRTC_POSIX
#endif
#ifndef WEBRTC_MAC
#define WEBRTC_MAC
#endif
#ifndef WEBRTC_IOS
#define WEBRTC_IOS
#endif
#ifndef WEBRTC_ARCH_ARM64
#define WEBRTC_ARCH_ARM64
#endif

#include <chrono>
#include <cmath>
#include <cstdint>

#include "api/audio/audio_processing.h"

namespace {

constexpr int kSampleRate = 16000;
// AudioProcessing が 1 回で受ける長さ（10 ms）。
constexpr int kFrame = kSampleRate / 100;

struct Apm {
    rtc::scoped_refptr<webrtc::AudioProcessing> processing;
    webrtc::StreamConfig stream{kSampleRate, 1};
    // ProcessReverseStream の出力の置き場（参照信号は変えないので、使わずに捨てる）。
    int16_t renderOut[kFrame];
    // 呼び出しごとの処理時間の、SrdApm_Stats が読むまでの合計（ミリ秒）。
    double renderMs = 0;
    double captureMs = 0;
};

double ElapsedMs(std::chrono::steady_clock::time_point since) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - since).count();
}

}  // namespace

// 16000Hz、1ch の AudioProcessing を作る。AEC3 と high-pass filter だけを有効にし、noise suppression と gain controller は
// 無効にする（SpeechAnalyzer と VAD に渡す音声を、エコー以外で変えない）。
extern "C" void* SrdApm_Create(void)
{
    auto* apm = new Apm();
    webrtc::AudioProcessing::Config config;
    config.echo_canceller.enabled = true;
    config.echo_canceller.mobile_mode = false;
    config.high_pass_filter.enabled = true;
    apm->processing = webrtc::AudioProcessingBuilder().SetConfig(config).Create();
    if (!apm->processing) {
        delete apm;
        return nullptr;
    }
    return apm;
}

extern "C" void SrdApm_Destroy(void* handle)
{
    delete static_cast<Apm*>(handle);
}

// 鳴らした音声（参照信号）の 10 ms（160 サンプル、Int16）。0 なら成功。
extern "C" int32_t SrdApm_Render(void* handle, const int16_t* frame)
{
    auto* apm = static_cast<Apm*>(handle);
    auto started = std::chrono::steady_clock::now();
    int result = apm->processing->ProcessReverseStream(frame, apm->stream, apm->stream, apm->renderOut);
    apm->renderMs += ElapsedMs(started);
    return result;
}

// マイクの音声の 10 ms（160 サンプル、Int16）を通して out に書く。in と out は同じでもよい。0 なら成功。
extern "C" int32_t SrdApm_Capture(void* handle, const int16_t* in, int16_t* out)
{
    auto* apm = static_cast<Apm*>(handle);
    auto started = std::chrono::steady_clock::now();
    int result = apm->processing->ProcessStream(in, apm->stream, apm->stream, out);
    apm->captureMs += ElapsedMs(started);
    return result;
}

// AudioProcessing::GetStatistics() の値と、前に読んでからの処理時間を、out の 7 個の double に書く。値が無いものは NaN。
// 順番は、ERLE（dB）、ERL（dB）、遅れ（ms）、線形フィルターが発散していた割合、残留エコーの尤度、
// ProcessReverseStream の処理時間の合計（ms）、ProcessStream の処理時間の合計（ms）。処理時間は読むたびに 0 に戻す。
// ProcessStream と同じスレッドから呼ぶ（audio_processing.h の「スレッドの条件」の 1）。
extern "C" void SrdApm_Stats(void* handle, double* out)
{
    auto* apm = static_cast<Apm*>(handle);
    webrtc::AudioProcessingStats stats = apm->processing->GetStatistics();
    const double nan = std::nan("");
    out[0] = stats.echo_return_loss_enhancement.value_or(nan);
    out[1] = stats.echo_return_loss.value_or(nan);
    out[2] = stats.delay_ms ? static_cast<double>(*stats.delay_ms) : nan;
    out[3] = stats.divergent_filter_fraction.value_or(nan);
    out[4] = stats.residual_echo_likelihood.value_or(nan);
    out[5] = apm->renderMs;
    out[6] = apm->captureMs;
    apm->renderMs = 0;
    apm->captureMs = 0;
}
