import AVFoundation
import CoreMedia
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
    // 結果が届くまでの遅れを知らせる（確定か, 秒）。秒は、結果が指す音声の終わりを渡してから、届くまで。
    var onDelay: (@Sendable (Bool, Double) -> Void)?

    // 解析器の時間軸の上で、渡した音声の終わり（秒）と、渡した時刻（systemUptime）の組。AnalyzerInput に
    // bufferStartTime を付けないので、解析器の時間軸は渡した長さの累計と一致する。feed と結果の読み取りが触る。
    private let marksLock = NSLock()
    private var fedAudio: Double = 0
    private var fedMarks: [(audioEnd: Double, uptime: TimeInterval)] = []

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
        // Apple の見本は volatileResults だけだが、文書の preset の表で「ライブの音声をすぐに文字にする」
        // progressiveTranscription は fastResults も有効にしている。fastResults は文脈の窓を小さくして結果の遅れを
        // 減らす（文書）。見本と同じ指定のビルド 318 では、約 11.5 秒おきに途中経過と確定がまとめて届いた。
        let transcriber = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults, .fastResults], attributeOptions: [])
        try await begin(module: transcriber, localeIdentifier: locale.identifier) { [report, weak self] in
            for try await result in transcriber.results {
                report(result.isFinal ? "final" : "partial", String(result.text.characters))
                self?.measureDelay(isFinal: result.isFinal, audioEnd: result.range.end)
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

        // 最初の音声が届いてから行う準備を、先に済ませる（文書: 最初の入力の解析の遅れを減らす）。
        try await analyzer.prepareToAnalyze(in: format)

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
        let seconds = Double(converted.frameLength) / format.sampleRate
        marksLock.lock()
        fedAudio += seconds
        fedMarks.append((fedAudio, ProcessInfo.processInfo.systemUptime))
        // 結果は数十秒より前の音声を指さないので、直近の数分だけ残す。
        if fedMarks.count > 4000 { fedMarks.removeFirst(2000) }
        marksLock.unlock()
        input.yield(AnalyzerInput(buffer: converted))
        inputCount += 1
        return seconds
    }

    private func measureDelay(isFinal: Bool, audioEnd: CMTime) {
        guard let onDelay, audioEnd.isNumeric else { return }
        let end = audioEnd.seconds
        let now = ProcessInfo.processInfo.systemUptime
        marksLock.lock()
        let fedAt = fedMarks.first(where: { $0.audioEnd >= end - 0.001 })?.uptime
        marksLock.unlock()
        if let fedAt {
            onDelay(isFinal, now - fedAt)
        }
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
