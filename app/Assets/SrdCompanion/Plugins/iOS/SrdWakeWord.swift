import AVFoundation
import Foundation
import LiveKitWakeWord

// ウェイクワードの検出。検出器は LiveKit WakeWord（Apache-2.0）の WakeWordModel をそのまま使う。選んだ理由と、ほかの候補を
// 使わない理由は docs/wake-word.md に書いている。
// WakeWordListener（マイクを自分で開くクラス）を使わないのは、マイクを SrdSpeech が開いていて、エコーを消した音声を渡すためである。
final class SrdWakeWord: @unchecked Sendable {
    // WakeWordModel が受け取るサンプルレート。SrdSpeech が SpeechAnalyzer に渡す音声と同じ。
    static let sampleRate = Double(WakeWordModel.modelSampleRate)

    private let name: String
    private let threshold: Float
    private let detected: @Sendable (Float) -> Void
    private let report: @Sendable (String, String) -> Void
    // WakeWordModel の呼び出しは重ねられない。マイクのスレッドを待たせないよう、このキューで呼ぶ。
    private let queue = DispatchQueue(label: "SrdWakeWord", qos: .userInitiated)
    // 以下は queue の中だけで触る。
    private var model: WakeWordModel?
    private var failed = false
    // reset のたびに 1 つ進める。検出したあとに、キューに残っている音声でもう一度検出しないため。
    private var armed = false
    private var time = (chunks: 0, samples: 0, totalMs: 0.0, maxMs: 0.0, best: Float(0))

    // detected と report は、queue から呼ぶ。report の種類は wakeModel（読み込んだ）、wakeFailed（使えない）、obsWake（推論の時間とスコア）。
    init(path: String, threshold: Float, detected: @escaping @Sendable (Float) -> Void, report: @escaping @Sendable (String, String) -> Void) {
        name = URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
        self.threshold = threshold
        self.detected = detected
        self.report = report
        queue.async { [self] in
            let started = ProcessInfo.processInfo.systemUptime
            do {
                // 1 回の推論は約 1 ms（LiveKit WakeWord の README）と短いので、GPU と Neural Engine を描画と音声認識から奪わないよう、CPU で実行する。
                model = try WakeWordModel(models: [URL(fileURLWithPath: path)], sampleRate: WakeWordModel.modelSampleRate, executionProvider: .cpu)
                report("wakeModel", "\(name) を \(Int((ProcessInfo.processInfo.systemUptime - started) * 1000)) ms で読み込んだ。しきい値 \(threshold)")
            } catch {
                fail("読み込めない: \(error)")
            }
        }
    }

    // 待ち始める。前に聞いた音声を忘れる。
    func arm() {
        queue.async { [self] in
            model?.reset()
            armed = true
        }
    }

    func disarm() {
        queue.async { [self] in armed = false }
    }

    func feed(_ buffer: AVAudioPCMBuffer) {
        guard buffer.format.sampleRate == Self.sampleRate, buffer.format.channelCount == 1, let data = buffer.int16ChannelData?[0] else {
            queue.async { [self] in fail("形式が違う: \(buffer.format)") }
            return
        }
        let samples = Array(UnsafeBufferPointer(start: data, count: Int(buffer.frameLength)))
        queue.async { [self] in
            guard armed, let model else { return }
            let started = ProcessInfo.processInfo.systemUptime
            do {
                let score = try model.predict(samples)[name] ?? 0
                note(samples.count, (ProcessInfo.processInfo.systemUptime - started) * 1000, score)
                guard score >= threshold else { return }
                armed = false
                detected(score)
            } catch {
                fail("推論に失敗した: \(error)")
            }
        }
    }

    private func fail(_ reason: String) {
        guard !failed else { return }
        failed = true
        model = nil
        report("wakeFailed", "\(name): \(reason)")
    }

    // 60 秒ごとに 1 行。電池への影響と、しきい値に近づいた音があったかを、実機のログで確認する。
    private func note(_ samples: Int, _ ms: Double, _ score: Float) {
        time.chunks += 1
        time.samples += samples
        time.totalMs += ms
        time.maxMs = max(time.maxMs, ms)
        time.best = max(time.best, score)
        let seconds = Double(time.samples) / Self.sampleRate
        guard seconds >= 60 else { return }
        report("obsWake", String(format: "音声 %.0f 秒、predict %d 回、音声 1 秒あたり %.2f ms、1 回の最大 %.2f ms、スコアの最大 %.3f", seconds, time.chunks, time.totalMs / seconds, time.maxMs, time.best))
        time = (0, 0, 0, 0, 0)
    }
}
