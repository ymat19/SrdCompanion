import AVFoundation
import CoreMedia
import Foundation
import Speech
import Synchronization

// SpeechTranscriber の結果 1 件。秒は解析器の時間軸の上の位置。
struct TranscriptPiece: Sendable {
    let isFinal: Bool
    let text: String
    let start: Double
    let end: Double
    // 語ごとの時刻（audioTimeRange の run）。付いていない結果では空。
    let words: [ClosedRange<Double>]
    // words の各要素の、text の中の文字の位置（Character の数）。Item 36: 認識した語の時刻を、返答の文と比べる位置に対応づけるため。
    let wordOffsets: [Int]
    // この結果のあと、この module の結果が確定している位置（文書: resultsFinalizationTime）。
    let finalizedThrough: Double
}

// 全体の時間軸。マイクの音声を解析器の形式に変え、変換後のフレームの位置を数える。解析器は区切りごとに新しく
// 作り、それぞれの時間軸は 0 から始めるが（SpeechPipeline の originFrame）、区切りの位置、語の終わり、無音の秒は、
// 解析器をまたいで続くこの時間軸で数える。SrdSpeech の lock の中で使う。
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

    // 秒を、いまの形式でのフレーム位置に直す。小数点以下を切り下げるので、その秒を含むバッファーは残る側になる。
    func frame(_ seconds: Double) -> Int64 {
        guard let format, format.sampleRate > 0 else { return 0 }
        return Int64((seconds * format.sampleRate).rounded(.down))
    }

    // buffer の offset フレーム目から後を、同じ形式の新しいバッファーにコピーする。offset が範囲外なら nil。
    static func tail(of buffer: AVAudioPCMBuffer, from offset: AVAudioFrameCount) -> AVAudioPCMBuffer? {
        guard offset < buffer.frameLength else { return nil }
        let count = buffer.frameLength - offset
        guard let copy = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: count) else { return nil }
        copy.frameLength = count
        let bytesPerFrame = Int(buffer.format.streamDescription.pointee.mBytesPerFrame)
        let source = UnsafeMutableAudioBufferListPointer(buffer.mutableAudioBufferList)
        let destination = UnsafeMutableAudioBufferListPointer(copy.mutableAudioBufferList)
        for (from, to) in zip(source, destination) {
            guard let fromData = from.mData, let toData = to.mData else { continue }
            memcpy(toData, fromData.advanced(by: Int(offset) * bytesPerFrame), Int(count) * bytesPerFrame)
        }
        return copy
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
// 1 つの発話の分の解析のセッションだけを持つ。区切りでは finish(log:) で終え、結果の列が終わったことを、
// 渡した音声の確定を全部読んだ合図にする。
// 解析器の時間軸は、解析器ごとに 0 から始める。最初の入力を 0 以外の bufferStartTime で始めてよいとは、文書に
// 書いていないため（AnalyzerInput: 「or at time-code zero if there is no previous buffer」）。最初に渡した音声の、
// 全体の時間軸（AnalyzerTimeline）の位置を originFrame に持ち、渡すときは引き、結果の時刻には足して、全体の時間軸に直す。区切りのほかで結果の列が終わるか失敗したら、onEnded で知らせ、SrdSpeech が
// 新しく作る（文書の SpeechAnalyzer「Respond to errors」: … create a new analyzer to continue working）。
final class SpeechPipeline: @unchecked Sendable {
    // 状態の知らせ（種類, 文字）。種類は model、error、obsVolatile（観測。volatileRange の変化）。
    private let report: @Sendable (String, String) -> Void
    // 約 10 件 / 秒の obsVolatile を、1 秒ごとの 1 件にまとめる。
    private let volatileSummary = VolatileSummary()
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
    // この解析器の 0 に当たる、全体の時間軸のフレーム。最初に音声を渡したときに決まる。
    private var originFrame: Int64?
    // finish の途中の、まだ戻っていない処理と、その始まりの時刻（ログだけに使う）。
    private var waitingFor: (what: String, since: TimeInterval)?
    // abandon で cancelAndFinishNow を呼んだか。2 回目からは呼ばない（同じ解析器に呼び直したときの動作は文書に無い）。
    private var abandoned = false
    // start の中で、次に待つ API の番号（startStepNames の添字）。SrdSpeech が、start が戻らないときに読んでログに出す。
    // endLock を使わないのは、区切りのたびに start を呼ぶので、lock の回数を増やさないため。値はログにしか使わないので、
    // ほかの値との順序を保証しない relaxed で書く。
    private let startStep = Atomic<Int>(0)
    private static let startStepNames = [
        "SpeechPipeline.start の最初の処理", "SpeechTranscriber.supportedLocale(equivalentTo:)", "AssetInventory.assetInstallationRequest(supporting:)",
        "AssetInventory のモデルのダウンロード（downloadAndInstall()）", "SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith:)",
        "SpeechAnalyzer.prepareToAnalyze(in:)", "SpeechAnalyzer.setVolatileRangeChangedHandler(_:)", "SpeechAnalyzer.start(inputSequence:)",
    ]
    private static let downloadStep = 3
    // モデルのダウンロードの進み具合。ダウンロードしている間だけ入れる。
    private var downloadProgress: Progress?

    // finish の途中で、まだ戻っていない処理があれば、その名前と経過の秒。
    var waiting: (what: String, seconds: TimeInterval)? {
        endLock.lock()
        defer { endLock.unlock() }
        guard let waitingFor else { return nil }
        return (waitingFor.what, ProcessInfo.processInfo.systemUptime - waitingFor.since)
    }

    // 全体の時間軸の秒に直すために、結果の時刻に足す秒。
    private var originSeconds: Double {
        endLock.lock()
        defer { endLock.unlock() }
        guard let originFrame, let rate = format?.sampleRate, rate > 0 else { return 0 }
        return Double(originFrame) / rate
    }

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // start の中で戻っていない API の名前。
    var startStepName: String {
        let step = startStep.load(ordering: .relaxed)
        return Self.startStepNames.indices.contains(step) ? Self.startStepNames[step] : "不明（\(step)）"
    }

    // start がモデルをダウンロードしている途中か。ダウンロードの間は、SrdSpeech が手放さない。
    var isDownloading: Bool {
        startStep.load(ordering: .relaxed) == Self.downloadStep
    }

    // ダウンロードの進み具合（0〜1）。ダウンロードしていなければ nil。
    var downloadFraction: Double? {
        endLock.lock()
        defer { endLock.unlock() }
        return downloadProgress?.fractionCompleted
    }

    // この解析器に最初に渡した音声の位置（全体の時間軸の秒）。まだ渡していなければ nil。
    var firstFedSeconds: Double? {
        endLock.lock()
        defer { endLock.unlock() }
        guard let originFrame, let rate = format?.sampleRate, rate > 0 else { return nil }
        return Double(originFrame) / rate
    }

    // 認識モデルを用意して解析を始める。戻ったら feed で音声を流せる。announce が true なら、モデルが入っていることを
    // ログに出す（区切りごとに新しく作るときは、毎回は出さない）。
    func start(localeIdentifier: String, announce: Bool) async throws {
        guard SpeechTranscriber.isAvailable else {
            throw PipelineError("この端末では SpeechTranscriber を使えない")
        }
        startStep.store(1, ordering: .relaxed)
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
        endLock.lock()
        self.analyzer = analyzer
        endLock.unlock()

        startStep.store(2, ordering: .relaxed)
        if let request = try await AssetInventory.assetInstallationRequest(supporting: [display, body]) {
            report("model", "ダウンロード中 0%")
            progressObservation = request.progress.observe(\.fractionCompleted) { [report] progress, _ in
                report("model", "ダウンロード中 \(Int(progress.fractionCompleted * 100))%")
            }
            endLock.lock()
            downloadProgress = request.progress
            endLock.unlock()
            startStep.store(Self.downloadStep, ordering: .relaxed)
            try await request.downloadAndInstall()
            progressObservation = nil
            endLock.lock()
            downloadProgress = nil
            endLock.unlock()
            report("model", "入っている（\(locale.identifier)）")
        } else if announce {
            report("model", "入っている（\(locale.identifier)）")
        }

        startStep.store(4, ordering: .relaxed)
        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [display, body]) else {
            throw PipelineError("SpeechAnalyzer に使える音声の形式がない")
        }
        self.format = format
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)
        self.input = input

        // 最初の音声が届いてから行う準備を、先に済ませる（文書: 最初の入力の解析の遅れを減らす）。
        startStep.store(5, ordering: .relaxed)
        try await analyzer.prepareToAnalyze(in: format)

        // 観測（Item 46）。volatileRange の変化をログに出すだけで、判定には使わない。文書の
        // setVolatileRangeChangedHandler(_:): changedStart は「prior results have been finalized」、changedEnd は
        // 「analysis of that time has started」。
        startStep.store(6, ordering: .relaxed)
        await analyzer.setVolatileRangeChangedHandler { [weak self, report] _, changedStart, changedEnd in
            self?.volatileSummary.add(changedStart: changedStart.seconds, changedEnd: changedEnd.seconds, report: report)
        }
        displayTask = consume(display.results, name: "表示用") { [weak self] in self?.onDisplay?($0) }
        bodyTask = consume(body.results, name: "本文用") { [weak self] in self?.onBody?($0) }
        startStep.store(7, ordering: .relaxed)
        try await analyzer.start(inputSequence: sequence)
    }

    private func consume<Results: AsyncSequence & Sendable>(
        _ results: Results, name: String, deliver: @escaping @Sendable (TranscriptPiece) -> Void
    ) -> Task<Void, Never> where Results.Element == SpeechTranscriber.Result {
        Task { [weak self] in
            var reason = "SpeechTranscriber（\(name)）の結果が終わった"
            do {
                for try await result in results {
                    deliver(Self.piece(result, offset: self?.originSeconds ?? 0))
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

    // 結果を、全体の時間軸の秒（この解析器の時刻 + offset）に直す。
    private static func piece(_ result: SpeechTranscriber.Result, offset: Double) -> TranscriptPiece {
        var words: [ClosedRange<Double>] = []
        var offsets: [Int] = []
        var consumed = 0
        for run in result.text.runs {
            let location = consumed
            consumed += String(result.text[run.range].characters).count
            guard let range = run.audioTimeRange else { continue }
            let start = range.start.seconds
            let end = range.end.seconds
            guard start.isFinite, end.isFinite, end >= start else { continue }
            words.append((start + offset)...(end + offset))
            offsets.append(location)
        }
        return TranscriptPiece(
            isFinal: result.isFinal, text: String(result.text.characters),
            start: result.range.start.seconds + offset, end: result.range.end.seconds + offset,
            words: words, wordOffsets: offsets, finalizedThrough: result.resultsFinalizationTime.seconds + offset)
    }

    // 変換済みの音声を、時間軸の位置を付けて解析器に渡す。返答の間の音声を解析させて結果を破棄する実装にしないのは、
    // 文書の cancelAnalysis(before:)「If you know in advance that you do not need results for a given range of audio,
    // it is preferable to simply not provide that audio as input」のため。渡さなかった分は bufferStartTime で飛ばす
    // （文書の SpeechAnalyzer: To skip past part of an audio stream, omit the buffers … pass the time-code of the later
    // buffer as the bufferStartTime）。
    // startFrame は全体の時間軸のフレーム。最初に渡した音声をこの解析器の 0 にする。
    func feed(_ buffer: AVAudioPCMBuffer, startFrame: Int64) {
        guard let input, let rate = format?.sampleRate else { return }
        endLock.lock()
        let origin = originFrame ?? startFrame
        originFrame = origin
        endLock.unlock()
        input.yield(AnalyzerInput(buffer: buffer, bufferStartTime: CMTime(value: startFrame - origin, timescale: CMTimeScale(rate))))
    }

    // 区切りで、このセッションを終える。入力の列を閉じてから、渡した音声の終わりまでを確定させて解析を終え（文書の
    // finalizeAndFinishThroughEndOfInput():「waits until the input sequence has been terminated and fully consumed, then
    // finalizes like finalize(through:) and finishes analysis like finish(after:)」。Apple のサンプルの
    // SpokenWordTranscriber.finishTranscribing と同じ順）、2 つの結果の列を読み終えるまで戻らない。
    // 確定させる位置を引数で渡す finalizeAndFinish を使わないのは、渡していない位置を渡すと、来ない音声を待って戻らないため（文書の
    // finalize(through:): If the analyzer hasn't already consumed that audio …, the method waits。ビルド 448 で 447 秒以上
    // 戻らなかった）。閉じた入力の終わりで確定させれば、呼び出し側が位置を計算しないので、この状態にならない。
    // 文書の finish(after:):「At the return of this method, the modules' result streams will have ended … the application
    // can read any results the modules have already published」。結果を読む Task が抜けたことが、渡した音声の確定を全部
    // 読んだ合図になる。戻ったときと、Task が抜けたときに 1 行ずつ log に出し、戻らない間は waiting で SrdSpeech がログに
    // 出す。終えたら、解析器と module を解放する。
    func finish(log: @Sendable (String) -> Void) async throws {
        endLock.lock()
        finishing = true
        let analyzer = self.analyzer
        endLock.unlock()
        defer { release() }
        let started = ProcessInfo.processInfo.systemUptime
        func since() -> String { String(format: "%.2f", ProcessInfo.processInfo.systemUptime - started) }
        input?.finish()
        setWaiting("finalizeAndFinishThroughEndOfInput() が戻っていない")
        do {
            try await analyzer?.finalizeAndFinishThroughEndOfInput()
            log("finalizeAndFinishThroughEndOfInput() が戻った: \(since()) 秒")
        } catch {
            log("finalizeAndFinishThroughEndOfInput() が失敗した: \(since()) 秒。\(error)")
            await analyzer?.cancelAndFinishNow()
            await drain(log: log, since: since)
            throw error
        }
        await drain(log: log, since: since)
    }

    // 戻らない処理の途中のセッションを、戻りを待たずに手放す（SrdSpeech が、finish か start が戻らないときと、手放した
    // start があとで戻ったときに呼ぶ）。cancelAndFinishNow の戻りも待たない。待つと、戻らない場合に、呼んだ側の聞き取りも
    // 止まるため。戻ったら、label を付けて 1 行出す（cancelAndFinishNow で手放した解析器が終わるかは、実機のログで確認する）。
    func abandon(_ label: String) {
        endLock.lock()
        finishing = true
        let analyzer = self.analyzer
        // 解析器を作る前に手放した場合は、印を付けない。あとで start が戻ったときの呼び出しで、作った解析器を終える。
        let first = analyzer != nil && !abandoned
        if first {
            abandoned = true
        }
        endLock.unlock()
        guard let analyzer, first else { return }
        let started = ProcessInfo.processInfo.systemUptime
        Task { [report] in
            await analyzer.cancelAndFinishNow()
            report("turnInfo", "手放した解析器（\(label)）の cancelAndFinishNow() が戻った: " + String(format: "%.2f 秒", ProcessInfo.processInfo.systemUptime - started))
        }
    }

    private func drain(log: @Sendable (String) -> Void, since: () -> String) async {
        setWaiting("結果を読む Task（表示用）が抜けていない")
        await displayTask?.value
        log("結果を読む Task（表示用）が抜けた: \(since()) 秒")
        setWaiting("結果を読む Task（本文用）が抜けていない")
        await bodyTask?.value
        log("結果を読む Task（本文用）が抜けた: \(since()) 秒")
        setWaiting(nil)
    }

    private func setWaiting(_ what: String?) {
        endLock.lock()
        waitingFor = what.map { ($0, ProcessInfo.processInfo.systemUptime) }
        endLock.unlock()
    }

    // 区切りのほかで終わった・失敗したセッションを破棄する（文書の Respond to errors: terminate the input sequence）。
    func stop() async {
        endLock.lock()
        finishing = true
        let analyzer = self.analyzer
        endLock.unlock()
        input?.finish()
        await analyzer?.cancelAndFinishNow()
        release()
    }

    // 解析器、2 つの SpeechTranscriber（解析器と結果を読む Task が持つ）、結果を読む Task、入力の列を手放す。新しい解析器を
    // 作る前に呼ぶ。終えたが解放していない解析器が、同時に動かせる解析の数に数えられるかは、文書に書いていないため
    // （文書: The system normally limits simultaneous analyses …）。
    // analyzer は abandon がほかのスレッドから読むので、endLock の中で書く。
    private func release() {
        input?.finish()
        input = nil
        displayTask = nil
        bodyTask = nil
        progressObservation = nil
        endLock.lock()
        analyzer = nil
        waitingFor = nil
        endLock.unlock()
    }

    static func describe(_ format: AVAudioFormat) -> String {
        "\(Int(format.sampleRate))Hz \(format.channelCount)ch \(format.commonFormat.rawValue) interleaved=\(format.isInterleaved)"
    }
}

struct PipelineError: Error, CustomStringConvertible {
    let description: String
    init(_ description: String) { self.description = description }
}


// setVolatileRangeChangedHandler は 1 秒に約 10 回呼ばれ、Sentry のログの 66% を占めていた。1 秒ごとに回数と
// changedStart、changedEnd の最大値だけを 1 件で出す。ハンドラーは解析のスレッドから呼ばれるので、NSLock で守る。
final class VolatileSummary: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0
    private var maxStart = -Double.infinity
    private var maxEnd = -Double.infinity
    private var since: TimeInterval?

    func add(changedStart: Double, changedEnd: Double, report: @Sendable (String, String) -> Void) {
        lock.lock()
        let now = ProcessInfo.processInfo.systemUptime
        count += 1
        if changedStart.isFinite { maxStart = max(maxStart, changedStart) }
        if changedEnd.isFinite { maxEnd = max(maxEnd, changedEnd) }
        let first = since ?? now
        since = first
        guard now - first >= 1 else {
            lock.unlock()
            return
        }
        let line = "volatileRange の変化 \(count) 回、changedStart の最大 \(Self.text(maxStart))、changedEnd の最大 \(Self.text(maxEnd))"
        count = 0
        maxStart = -.infinity
        maxEnd = -.infinity
        since = nil
        lock.unlock()
        report("obsVolatile", line)
    }

    private static func text(_ value: Double) -> String {
        value.isFinite ? String(format: "%.2f 秒", value) : "なし"
    }
}
