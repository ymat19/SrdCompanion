import AVFoundation
import CoreMedia
import Foundation
import Speech

// SpeechAnalyzer に音声を流し、SpeechTranscriber の結果を受け取る。マイクや Unity には触らない（SrdSpeech.swift が
// 持つ）。流し方は Apple の見本 "Bringing advanced speech-to-text capabilities to your app" に合わせている。
final class SpeechPipeline: @unchecked Sendable {
    // 状態の知らせ（種類, 文字）。種類は model、error。
    private let report: @Sendable (String, String) -> Void
    private var input: AsyncStream<AnalyzerInput>.Continuation?
    private var analyzer: SpeechAnalyzer?
    private var converter: AVAudioConverter?
    private var progressObservation: NSKeyValueObservation?
    private(set) var format: AVAudioFormat?
    // SpeechTranscriber の結果を知らせる（確定か, 文字, 指す音声の始まりと終わりの秒）。
    var onResult: (@Sendable (Bool, String, Double, Double) -> Void)?

    // 解析器の時間軸の上で、いままでに渡した音声の終わり（秒）。
    var fedSeconds: Double {
        marksLock.lock()
        defer { marksLock.unlock() }
        return fedAudio
    }

    // AnalyzerInput に bufferStartTime を付けないので、解析器の時間軸は渡した長さの累計と一致する。
    // feed（マイクのスレッド）と fedSeconds（ほかのスレッド）が触る。
    private let marksLock = NSLock()
    private var fedAudio: Double = 0

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // 認識モデルを用意して解析を始める。戻ったら feed で音声を流せる。
    func start(localeIdentifier: String) async throws {
        guard SpeechTranscriber.isAvailable else {
            throw PipelineError("この端末では SpeechTranscriber を使えない")
        }
        guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: Locale(identifier: localeIdentifier)) else {
            throw PipelineError("SpeechTranscriber が \(localeIdentifier) に対応していない")
        }
        // Apple の見本は volatileResults だけだが、文書の preset の表で「ライブの音声をすぐに文字にする」
        // progressiveTranscription は fastResults も有効にしている。fastResults は文脈の窓を小さくして結果の遅れを
        // 減らす（文書）。見本と同じ指定のビルド 318 では、約 11.5 秒おきに途中経過と確定がまとめて届いた。
        let transcriber = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults, .fastResults], attributeOptions: [])
        let analyzer = SpeechAnalyzer(modules: [transcriber])
        self.analyzer = analyzer

        if let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) {
            report("model", "ダウンロード中 0%")
            progressObservation = request.progress.observe(\.fractionCompleted) { [report] progress, _ in
                report("model", "ダウンロード中 \(Int(progress.fractionCompleted * 100))%")
            }
            try await request.downloadAndInstall()
            progressObservation = nil
        }
        report("model", "入っている（\(locale.identifier)）")

        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber]) else {
            throw PipelineError("SpeechAnalyzer に使える音声の形式がない")
        }
        self.format = format
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)
        self.input = input

        // 最初の音声が届いてから行う準備を、先に済ませる（文書: 最初の入力の解析の遅れを減らす）。
        try await analyzer.prepareToAnalyze(in: format)

        Task { [report, weak self] in
            do {
                for try await result in transcriber.results {
                    let text = String(result.text.characters)
                    self?.onResult?(result.isFinal, text, result.range.start.seconds, result.range.end.seconds)
                }
                report("error", "SpeechTranscriber の結果が終わった")
            } catch {
                report("error", "SpeechTranscriber が失敗した: \(error)")
            }
        }
        try await analyzer.start(inputSequence: sequence)
    }

    // 1 回分の音声を、解析器の形式に変えて流す。
    func feed(_ buffer: AVAudioPCMBuffer) throws {
        guard let format, let input else { return }
        let converted = try convert(buffer, to: format)
        marksLock.lock()
        fedAudio += Double(converted.frameLength) / format.sampleRate
        marksLock.unlock()
        input.yield(AnalyzerInput(buffer: converted))
    }

    // Apple の見本の BufferConverter と同じ。
    private func convert(_ buffer: AVAudioPCMBuffer, to format: AVAudioFormat) throws -> AVAudioPCMBuffer {
        guard buffer.format != format else {
            return buffer
        }
        if converter == nil || converter?.inputFormat != buffer.format || converter?.outputFormat != format {
            converter = AVAudioConverter(from: buffer.format, to: format)
            converter?.primeMethod = .none
        }
        guard let converter else {
            throw PipelineError("\(Self.describe(buffer.format)) を \(Self.describe(format)) に変えられない")
        }
        let capacity = AVAudioFrameCount((Double(buffer.frameLength) * format.sampleRate / buffer.format.sampleRate).rounded(.up))
        guard let converted = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else {
            throw PipelineError("\(capacity) フレームのバッファを確保できない")
        }
        var conversionError: NSError?
        var supplied = false
        let status = converter.convert(to: converted, error: &conversionError) { _, status in
            defer { supplied = true }
            status.pointee = supplied ? .noDataNow : .haveData
            return supplied ? nil : buffer
        }
        if status == .error {
            throw PipelineError("形式の変換に失敗した: \(String(describing: conversionError))")
        }
        return converted
    }

    static func describe(_ format: AVAudioFormat) -> String {
        "\(Int(format.sampleRate))Hz \(format.channelCount)ch \(format.commonFormat.rawValue) interleaved=\(format.isInterleaved)"
    }
}

struct PipelineError: Error, CustomStringConvertible {
    let description: String
    init(_ description: String) { self.description = description }
}
