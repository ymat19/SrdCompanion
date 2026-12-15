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

// 解析器の時間軸。マイクの音声を解析器の形式に変え、変換後のフレームの位置を数える。解析器は区切りごとに新しく
// 作るが、時間軸は解析器をまたいで続ける（新しい解析器にも bufferStartTime で続きの位置を渡す）。SrdSpeech の lock の
// 中で使う。
final class AnalyzerTimeline {
    private(set) var format: AVAudioFormat?
    private var converter: AVAudioConverter?
    // いままでに変換した音声の終わり（format のフレーム）。聞き取りを止めて解析器に渡さなかった音声も数える。
    private(set) var framePosition: Int64 = 0

    var position: Double {
        guard let format, format.sampleRate > 0 else { return 0 }
        return Double(framePosition) / format.sampleRate
    }

    func seconds(_ frames: Int64) -> Double {
        guard let format, format.sampleRate > 0 else { return 0 }
        return Double(frames) / format.sampleRate
    }

    func time(_ frame: Int64) -> CMTime {
        CMTime(value: frame, timescale: CMTimeScale(format?.sampleRate ?? 1))
    }

    // 新しい解析器の形式に合わせる。前と同じ形式なら何もしない。違えば、まだ渡していない音声（pending）を新しい形式に
    // 変え、位置を新しいサンプルレートに換算する（切り上げて、前の音声と重ならないようにする。文書の
    // init(buffer:bufferStartTime:): must not overlap or precede other audio input）。
    func use(_ newFormat: AVAudioFormat, pending: inout [(buffer: AVAudioPCMBuffer, startFrame: Int64)]) throws {
        guard let old = format else {
            format = newFormat
            return
        }
        guard old != newFormat else { return }
        let scale = newFormat.sampleRate / old.sampleRate
        format = newFormat
        converter = nil
        framePosition = Int64((Double(framePosition) * scale).rounded(.up))
        guard !pending.isEmpty else { return }
        var next = Int64((Double(pending[0].startFrame) * scale).rounded(.up))
        var converted: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
        let rebase = AVAudioConverter(from: old, to: newFormat)
        rebase?.primeMethod = .none
        for item in pending {
            let buffer = try Self.convert(item.buffer, with: rebase, to: newFormat)
            converted.append((buffer, next))
            next += Int64(buffer.frameLength)
        }
        pending = converted
        framePosition = max(framePosition, next)
    }

    // 1 回分のマイクの音声を変換し、変換後の音声と、その始まりのフレームの位置を返す。形式が決まる前は nil。
    // 変換器は primeMethod = .none なので、変換後の音声は前にずれず、数えたフレームの位置がそのまま始まりの時刻になる
    // （文書の init(buffer:bufferStartTime:) の priming の注意）。
    func convert(_ buffer: AVAudioPCMBuffer) throws -> (buffer: AVAudioPCMBuffer, startFrame: Int64)? {
        guard let format else { return nil }
        if buffer.format != format, converter == nil || converter?.inputFormat != buffer.format {
            converter = AVAudioConverter(from: buffer.format, to: format)
            converter?.primeMethod = .none
        }
        let converted = buffer.format == format ? buffer : try Self.convert(buffer, with: converter, to: format)
        guard converted.frameLength > 0 else { return nil }
        let start = framePosition
        framePosition += Int64(converted.frameLength)
        return (converted, start)
    }

    // Apple のサンプルの BufferConverter と同じ。
    private static func convert(_ buffer: AVAudioPCMBuffer, with converter: AVAudioConverter?, to format: AVAudioFormat) throws -> AVAudioPCMBuffer {
        guard let converter else {
            throw PipelineError("\(SpeechPipeline.describe(buffer.format)) を \(SpeechPipeline.describe(format)) に変えられない")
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
}

// SpeechAnalyzer に音声を流し、SpeechTranscriber の結果を受け取る。マイクや Unity には触らない（SrdSpeech.swift が
// 持つ）。流し方は Apple のサンプル "Bringing advanced speech-to-text capabilities to your app" に合わせている。
// 1 つの発話の分の解析のセッションだけを持つ。区切りでは finish(throughFrame:) で終え、結果の列が終わったことを、
// その位置までの確定を全部読んだ合図にする。区切りのほかで結果の列が終わるか失敗したら、onEnded で知らせ、SrdSpeech が
// 新しく作る（文書の SpeechAnalyzer「Respond to errors」: … create a new analyzer to continue working）。
final class SpeechPipeline: @unchecked Sendable {
    // 状態の知らせ（種類, 文字）。種類は model、error。
    private let report: @Sendable (String, String) -> Void
    private var input: AsyncStream<AnalyzerInput>.Continuation?
    private var analyzer: SpeechAnalyzer?
    private var progressObservation: NSKeyValueObservation?
    private var displayTask: Task<Void, Never>?
    private var bodyTask: Task<Void, Never>?
    private(set) var format: AVAudioFormat?
    // 画面の途中経過と割り込みに使う、volatile と確定の両方を出す module の結果。
    var onDisplay: (@Sendable (TranscriptPiece) -> Void)?
    // LLM に送る本文に使う、確定だけを出す module の結果。
    var onBody: (@Sendable (TranscriptPiece) -> Void)?
    // 区切りのほかで、どちらかの結果の列が終わった・失敗した（1 回だけ呼ぶ）。
    var onEnded: (@Sendable (String) -> Void)?

    // 結果の列が終わったか。
    var hasEnded: Bool {
        endLock.lock()
        defer { endLock.unlock() }
        return ended
    }

    private let endLock = NSLock()
    private var ended = false
    // 区切りで終えている（このあとの結果の列の終わりは、正常な終わり）。
    private var finishing = false

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // 認識モデルを用意して解析を始める。戻ったら feed で音声を流せる。announce が true なら、モデルが入っていることを
    // ログに出す（区切りごとに新しく作るときは、毎回は出さない）。
    func start(localeIdentifier: String, announce: Bool) async throws {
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
            report("model", "入っている（\(locale.identifier)）")
        } else if announce {
            report("model", "入っている（\(locale.identifier)）")
        }

        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [display, body]) else {
            throw PipelineError("SpeechAnalyzer に使える音声の形式がない")
        }
        self.format = format
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)
        self.input = input

        // 最初の音声が届いてから行う準備を、先に済ませる（文書: 最初の入力の解析の遅れを減らす）。
        try await analyzer.prepareToAnalyze(in: format)

        displayTask = consume(display.results, name: "表示用") { [weak self] in self?.onDisplay?($0) }
        bodyTask = consume(body.results, name: "本文用") { [weak self] in self?.onBody?($0) }
        try await analyzer.start(inputSequence: sequence)
    }

    private func consume<Results: AsyncSequence & Sendable>(
        _ results: Results, name: String, deliver: @escaping @Sendable (TranscriptPiece) -> Void
    ) -> Task<Void, Never> where Results.Element == SpeechTranscriber.Result {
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
        endLock.lock()
        let first = !ended
        ended = true
        let normal = finishing
        endLock.unlock()
        guard first, !normal else { return }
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

    // 変換済みの音声を、時間軸の位置を付けて解析器に渡す。返答の間の音声を解析させて結果を捨てる作りにしないのは、
    // 文書の cancelAnalysis(before:)「If you know in advance that you do not need results for a given range of audio,
    // it is preferable to simply not provide that audio as input」のため。渡さなかった分は bufferStartTime で飛ばす
    // （文書の SpeechAnalyzer: To skip past part of an audio stream, omit the buffers … pass the time-code of the later
    // buffer as the bufferStartTime）。
    func feed(_ buffer: AVAudioPCMBuffer, at startTime: CMTime) {
        input?.yield(AnalyzerInput(buffer: buffer, bufferStartTime: startTime))
    }

    // 区切りで、このセッションを終える。through までを確定させて解析を終え（文書の finalizeAndFinish(through:)）、2 つの
    // 結果の列を読み終えるまで戻らない。文書の finish(after:):「At the return of this method, the modules' result streams
    // will have ended … the application can read any results the modules have already published」。結果を読む Task が
    // 抜けたことが、through までの確定を全部読んだ合図になる。finalize(through:) だけでは、アプリが読み終えたことが
    // 分からない（文書: the application may not have consumed them from the results stream yet）。
    func finish(through: CMTime) async throws {
        endLock.lock()
        finishing = true
        endLock.unlock()
        defer {
            input?.finish()
            input = nil
        }
        do {
            try await analyzer?.finalizeAndFinish(through: through)
        } catch {
            await analyzer?.cancelAndFinishNow()
            await displayTask?.value
            await bodyTask?.value
            throw error
        }
        await displayTask?.value
        await bodyTask?.value
    }

    // 区切りのほかで終わった・失敗したセッションを捨てる（文書の Respond to errors: terminate the input sequence）。
    func stop() async {
        endLock.lock()
        finishing = true
        endLock.unlock()
        input?.finish()
        input = nil
        await analyzer?.cancelAndFinishNow()
    }

    static func describe(_ format: AVAudioFormat) -> String {
        "\(Int(format.sampleRate))Hz \(format.channelCount)ch \(format.commonFormat.rawValue) interleaved=\(format.isInterleaved)"
    }
}

struct PipelineError: Error, CustomStringConvertible {
    let description: String
    init(_ description: String) { self.description = description }
}
