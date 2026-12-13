import AVFoundation
import Foundation
import Speech

// SpeechAnalyzer に音声を流し、SpeechTranscriber の結果を受け取る。マイクや Unity には触らず、iOS でも macOS
// でも同じソースで動く。流し方は Apple の見本 "Bringing advanced speech-to-text capabilities to your app" に
// 合わせている。
final class SpeechPipeline: @unchecked Sendable {
    // 状態の知らせ（種類, 文字）。種類は model、format、partial、final、error。
    private let report: @Sendable (String, String) -> Void
    private var input: AsyncStream<AnalyzerInput>.Continuation?
    private var analyzer: SpeechAnalyzer?
    private var converter: AVAudioConverter?
    private var progressObservation: NSKeyValueObservation?
    private(set) var format: AVAudioFormat?
    // 解析器に AnalyzerInput を渡した回数。音声が解析器まで届いているかを、ログで確かめるために数える。
    private(set) var inputCount = 0

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // SpeechTranscriber で解析を始める。戻ったら feed で音声を流せる。
    func start(localeIdentifier: String) async throws {
        guard SpeechTranscriber.isAvailable else {
            throw PipelineError("SpeechTranscriber is not available on this device")
        }
        guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: Locale(identifier: localeIdentifier)) else {
            throw PipelineError("SpeechTranscriber does not support \(localeIdentifier)")
        }
        let transcriber = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults], attributeOptions: [])
        try await begin(module: transcriber, localeIdentifier: locale.identifier) { [report] in
            for try await result in transcriber.results {
                report(result.isFinal ? "final" : "partial", String(result.text.characters))
            }
        }
    }

    // モジュールに依らない部分。認識モデルを用意し、解析を始め、consume で結果を読み続ける。
    func begin(module: any SpeechModule, localeIdentifier: String, consume: @escaping @Sendable () async throws -> Void) async throws {
        let analyzer = SpeechAnalyzer(modules: [module])
        self.analyzer = analyzer

        if let request = try await AssetInventory.assetInstallationRequest(supporting: [module]) {
            report("model", "downloading 0%")
            progressObservation = request.progress.observe(\.fractionCompleted) { [report] progress, _ in
                report("model", "downloading \(Int(progress.fractionCompleted * 100))%")
            }
            try await request.downloadAndInstall()
            progressObservation = nil
        }
        report("model", "installed (\(localeIdentifier))")

        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [module]) else {
            throw PipelineError("SpeechAnalyzer has no compatible audio format")
        }
        self.format = format
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)
        self.input = input

        Task { [report] in
            do {
                try await consume()
                report("error", "transcriber results ended")
            } catch {
                report("error", "transcriber failed: \(error)")
            }
        }
        try await analyzer.start(inputSequence: sequence)
    }

    // 1 回分の音声を、解析器の形式に変えて流す。流した長さ（秒）を返す。
    func feed(_ buffer: AVAudioPCMBuffer) throws -> Double {
        guard let format, let input else { return 0 }
        let converted = try convert(buffer, to: format)
        input.yield(AnalyzerInput(buffer: converted))
        inputCount += 1
        return Double(converted.frameLength) / format.sampleRate
    }

    // 入力を閉じ、残りを確定させる。マイクで聞き続ける間は呼ばない。
    func finish() async throws {
        input?.finish()
        try await analyzer?.finalizeAndFinishThroughEndOfInput()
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
            throw PipelineError("cannot convert \(Self.describe(buffer.format)) to \(Self.describe(format))")
        }
        let capacity = AVAudioFrameCount((Double(buffer.frameLength) * format.sampleRate / buffer.format.sampleRate).rounded(.up))
        guard let converted = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else {
            throw PipelineError("cannot allocate a buffer of \(capacity) frames")
        }
        var conversionError: NSError?
        var supplied = false
        let status = converter.convert(to: converted, error: &conversionError) { _, status in
            defer { supplied = true }
            status.pointee = supplied ? .noDataNow : .haveData
            return supplied ? nil : buffer
        }
        if status == .error {
            throw PipelineError("conversion failed: \(String(describing: conversionError))")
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
