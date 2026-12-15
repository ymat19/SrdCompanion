import AVFoundation
import CoreMedia
import Foundation
import Speech

// SpeechTranscriber の結果 1 件。秒は解析器の時間軸の上の位置。
struct TranscriptPiece: Sendable {
    let isFinal: Bool
    let text: String
    let start: Double
    let end: Double
    // 語ごとの時刻（audioTimeRange の run）。付いていない結果では空。
    let words: [ClosedRange<Double>]
    // この結果のあと、この module の結果が確定している位置（文書: resultsFinalizationTime）。
    let finalizedThrough: Double
}

// SpeechAnalyzer に音声を流し、SpeechTranscriber の結果を受け取る。マイクや Unity には触らない（SrdSpeech.swift が
// 持つ）。流し方は Apple の見本 "Bringing advanced speech-to-text capabilities to your app" に合わせている。
// 1 回の解析のセッションだけを持つ。結果の列が終わるか失敗したら、onEnded で知らせ、SrdSpeech が新しく作る
// （文書の SpeechAnalyzer「Respond to errors」: … create a new analyzer to continue working）。
final class SpeechPipeline: @unchecked Sendable {
    // 状態の知らせ（種類, 文字）。種類は model、error。
    private let report: @Sendable (String, String) -> Void
    private var input: AsyncStream<AnalyzerInput>.Continuation?
    private var analyzer: SpeechAnalyzer?
    private var converter: AVAudioConverter?
    private var progressObservation: NSKeyValueObservation?
    private(set) var format: AVAudioFormat?
    // 画面の途中経過と割り込みに使う、volatile と確定の両方を出す module の結果。
    var onDisplay: (@Sendable (TranscriptPiece) -> Void)?
    // LLM に送る本文に使う、確定だけを出す module の結果。
    var onBody: (@Sendable (TranscriptPiece) -> Void)?
    // どちらかの結果の列が終わった・失敗した（1 回だけ呼ぶ）。
    var onEnded: (@Sendable (String) -> Void)?

    // 解析器の時間軸の上の、いまの音声の位置（秒）。聞き取りを止めて渡さなかった音声も数える。
    var position: Double {
        marksLock.lock()
        defer { marksLock.unlock() }
        return sampleRate > 0 ? Double(framePosition) / sampleRate : 0
    }

    // 結果の列が終わったか（onEnded を呼んだか）。
    var hasEnded: Bool {
        marksLock.lock()
        defer { marksLock.unlock() }
        return ended
    }

    // feed（マイクのスレッド）と position（ほかのスレッド）が触る。
    private let marksLock = NSLock()
    private var framePosition: Int64 = 0
    private var sampleRate: Double = 0
    private var ended = false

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
        // module を 2 つにするのは、volatile を出す module は、volatile のまま変わらずに確定した範囲の確定を出し直さない
        // ことがあるため（文書の resultsFinalizationTime と volatileRange:「A module is not required to provide new, final
        // results … you can create two modules—one that provides both volatile and final results, and a second that only
        // provides final results」）。LLM に送る本文は、確定だけを出す module から作る。
        // display の reportingOptions は、文書の preset の表で「ライブの音声をすぐに文字にする」progressiveTranscription と
        // 同じ。Apple のサンプルは volatileResults だけだが、サンプルと同じ指定のビルド 318 では、約 11.5 秒おきに途中経過と確定が
        // まとめて届いた。body も fastResults をそろえるのは、文書の SpeechTranscriber「Several transcriber instances can
        // share the same backing engine instances and models, so long as the transcribers are configured similarly」に寄せるため。
        // audioTimeRange は、最後の語の終わりを測るために付ける（SrdSpeech の区切り）。
        let display = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults, .fastResults], attributeOptions: [.audioTimeRange])
        let body = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.fastResults], attributeOptions: [.audioTimeRange])
        let analyzer = SpeechAnalyzer(modules: [display, body])
        self.analyzer = analyzer

        if let request = try await AssetInventory.assetInstallationRequest(supporting: [display, body]) {
            report("model", "ダウンロード中 0%")
            progressObservation = request.progress.observe(\.fractionCompleted) { [report] progress, _ in
                report("model", "ダウンロード中 \(Int(progress.fractionCompleted * 100))%")
            }
            try await request.downloadAndInstall()
            progressObservation = nil
        }
        report("model", "入っている（\(locale.identifier)）")

        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [display, body]) else {
            throw PipelineError("SpeechAnalyzer に使える音声の形式がない")
        }
        self.format = format
        marksLock.lock()
        sampleRate = format.sampleRate
        marksLock.unlock()
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)
        self.input = input

        // 最初の音声が届いてから行う準備を、先に済ませる（文書: 最初の入力の解析の遅れを減らす）。
        try await analyzer.prepareToAnalyze(in: format)

        consume(display.results, name: "表示用") { [weak self] in self?.onDisplay?($0) }
        consume(body.results, name: "本文用") { [weak self] in self?.onBody?($0) }
        try await analyzer.start(inputSequence: sequence)
    }

    private func consume<Results: AsyncSequence & Sendable>(
        _ results: Results, name: String, deliver: @escaping @Sendable (TranscriptPiece) -> Void
    ) where Results.Element == SpeechTranscriber.Result {
        Task { [weak self] in
            var reason = "SpeechTranscriber（\(name)）の結果が終わった"
            do {
                for try await result in results {
                    deliver(Self.piece(result))
                }
            } catch {
                reason = "SpeechTranscriber（\(name)）が失敗した: \(error)"
            }
            self?.end(reason)
        }
    }

    private func end(_ reason: String) {
        marksLock.lock()
        let first = !ended
        ended = true
        marksLock.unlock()
        guard first else { return }
        onEnded?(reason)
    }

    private static func piece(_ result: SpeechTranscriber.Result) -> TranscriptPiece {
        var words: [ClosedRange<Double>] = []
        for run in result.text.runs {
            guard let range = run.audioTimeRange else { continue }
            let start = range.start.seconds
            let end = range.end.seconds
            guard start.isFinite, end.isFinite, end >= start else { continue }
            words.append(start...end)
        }
        return TranscriptPiece(
            isFinal: result.isFinal, text: String(result.text.characters),
            start: result.range.start.seconds, end: result.range.end.seconds,
            words: words, finalizedThrough: result.resultsFinalizationTime.seconds)
    }

    // 1 回分の音声を、解析器の形式に変える。analyze が true のときだけ解析器に渡す。渡さない音声も時間軸の位置には数え、
    // 次に渡すときに bufferStartTime で飛ばした分を示す（文書の SpeechAnalyzer: To skip past part of an audio stream,
    // omit the buffers … pass the time-code of the later buffer as the bufferStartTime）。返答の間の音声を解析させて
    // 結果を捨てる作りにしないのは、文書の cancelAnalysis(before:)「If you know in advance that you do not need results
    // for a given range of audio, it is preferable to simply not provide that audio as input」のため。
    func feed(_ buffer: AVAudioPCMBuffer, analyze: Bool) throws {
        guard let format, let input else { return }
        // 渡さない間も変換するのは、変換器の内部の状態（サンプルレートの変換の続き）を、渡す音声と同じにしておくため。
        let converted = try convert(buffer, to: format)
        guard converted.frameLength > 0 else { return }
        marksLock.lock()
        let startFrame = framePosition
        framePosition += Int64(converted.frameLength)
        marksLock.unlock()
        guard analyze else { return }
        // 変換器は primeMethod = .none なので、変換後の音声は前にずれず、数えたフレームの位置がそのまま始まりの時刻になる
        // （文書の init(buffer:bufferStartTime:) の priming の注意）。
        let startTime = CMTime(value: startFrame, timescale: CMTimeScale(format.sampleRate))
        input.yield(AnalyzerInput(buffer: converted, bufferStartTime: startTime))
    }

    // 指定の位置まで解析と確定を済ませる（文書の finalize(through:)）。戻った時点で、そこまでの確定の結果は出ている
    // （アプリがまだ受け取っていないことはある）。
    func finalize(through seconds: Double) async throws {
        guard let analyzer, sampleRate > 0 else { return }
        try await analyzer.finalize(through: CMTime(value: Int64((seconds * sampleRate).rounded()), timescale: CMTimeScale(sampleRate)))
    }

    // 新しい解析器を作る前に、このセッションを終える（文書の Respond to errors: terminate the input sequence）。
    func stop() async {
        input?.finish()
        input = nil
        await analyzer?.cancelAndFinishNow()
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
