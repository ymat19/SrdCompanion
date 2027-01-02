import AVFoundation
import CoreMedia
import Foundation
import SoundAnalysis

// 観測（Item 58）。SrdSpeech の feed が、聞き取り中（listening が true）の変換後の音声を渡す。SoundAnalysis の
// SNAudioStreamAnalyzer で、組み込みの分類器（.version1、既定の設定）にかけ、結果のうち speech の confidence だけを
// obsSound の行に出す。ほかのラベルは、名前も confidence も読まない（家庭内の音の種類を端末の外に出さないため）。
// SrdSpeech は、区切った文が物音から認識したものかの判断にも使う（maxSpeech）。
// 返答の再生中の音声も渡し続ける。返答の終わりで作り直すと、窓がたまり直すまでの間、返答の直後の発話が判定されないため。
// 返答の再生と重なる結果も出し、行に「返答の再生と重なる」を付ける（Item 36。返答を再生している間に割り込む条件に使えるかを、返答の声だけが鳴る
// 間の値と、利用者が話した間の値を比べるため）。
// speech が quietConfidence 未満で、返答の再生と重ならない結果は、1 件ずつではなく、quietInterval ごとに件数と最大値をまとめて出す。
// 実機のログ（2026-12-22 から 12-27 の 114,415 行）で、obsSound の 97.8% が 0.05 未満だったため。
// 行は soundModel（作った結果と既定値）、obsSound、obsSoundTime（約 1 秒ごとの推論と変換の時間、破棄した音声の秒と作り直した回数）、
// soundError（失敗。このアプリの実行の間は判定を止める。音声認識には影響させない）。
final class SrdSound: @unchecked Sendable {
    private static let sampleRate = 16000.0
    // SNAudioStreamAnalyzer の format は固定する。変換後の音声（SpeechAnalyzer.bestAvailableAudioFormat の形式で、Int16 の
    // ことがある）をそのまま渡さないのは、SNAudioStreamAnalyzer が Int16 を受け付けるかが文書に無く、format の不一致は
    // Swift で受けられない NSException になりうるため。
    private static let analyzerFormat = AVAudioFormat(standardFormatWithSampleRate: 16000, channels: 1)!

    private let report: @Sendable (String, String) -> Void
    // analyze を呼ぶキュー（Apple の文書「Classifying Sounds in an Audio Stream」の手順）。タップのスレッドを止めない。
    private let queue = DispatchQueue(label: "com.ymat19.srdcompanion.sound")

    // feed のスレッド、解析キュー、結果のコールバック、メインスレッドが触る。stateLock の中だけで触る。SrdSpeech の lock、
    // vadLock、結果の観測側の lock と同時に取らない。
    private let stateLock = NSLock()
    private var stopped = false
    // 窓の長さ（windowDuration の既定値）のフレーム数。リクエストを作るまでは nil で、その間は渡さない。
    private var windowFrames: Int64?
    // 解析キューに渡して、analyze が終わっていない音声のフレーム数。
    private var pendingFrames: Int64 = 0
    // 滞留で破棄している間か。解析待ちが 0 になるまで、新しい音声を破棄し続ける。
    private var dropping = false
    private var droppedFrames: Int64 = 0
    private var replyResults = 0
    // maxSpeech が使う、直近の結果。時刻は全体の時間軸の秒。
    private static let recentSeconds = 120.0
    private var recent: [(start: Double, end: Double, confidence: Double)] = []
    // 次に作り直す理由。次に解析キューに渡す音声で作り直す。
    private var resetReason: String?
    // 前に受け取った音声の終わりと形式。飛んだら（聞き取りを止めていた間）、作り直す。
    private var nextFrame: Int64?
    private var inputFormat: AVAudioFormat?

    // feed のスレッドだけが触る。
    private var converter: AVAudioConverter?

    // 解析キューだけが触る。
    private var request: SNClassifySoundRequest?
    private var requestSummary = ""
    private var analyzer: SNAudioStreamAnalyzer?
    private var observer: SrdSoundObserver?
    private var analyzerOrigin: Int64 = 0
    private var modelReported = false
    private var stats = (analyzeCalls: 0, analyzeTotalMs: 0.0, analyzeMaxMs: 0.0, convertCalls: 0, convertTotalMs: 0.0, convertMaxMs: 0.0,
                         frames: Int64(0), mismatched: 0, recreated: 0, lastReason: "")

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // アプリの開始時に 1 回。リクエストを作り、窓の長さを読む。soundModel の行は、最初の SNAudioStreamAnalyzer を作るときに、
    // 変換前の format と一緒に出す（失敗はここで出す）。
    func start() {
        queue.async { [self] in
            do {
                let request = try SNClassifySoundRequest(classifierIdentifier: .version1)
                let known = request.knownClassifications
                let window = request.windowDuration
                self.request = request
                requestSummary = "knownClassifications \(known.count) 件、speech を含む \(known.contains("speech"))、"
                    + "windowDuration \(Self.seconds(window.seconds)) 秒（\(window.value)/\(window.timescale)）、overlapFactor \(request.overlapFactor)"
                stateLock.lock()
                windowFrames = Int64((window.seconds * Self.sampleRate).rounded(.up))
                stateLock.unlock()
            } catch {
                stop()
                let ns = error as NSError
                report("soundModel", "SNClassifySoundRequest(.version1) を作れなかった: domain \(ns.domain) code \(ns.code)。このアプリの実行の間は音の判定を止める（音声認識は続ける）")
            }
        }
    }

    // メインスレッドから。エンジンを付け直したとき（VAD のリセットと同じ条件）に呼ぶ。
    func requestReset(_ reason: String) {
        stateLock.lock()
        if resetReason == nil {
            resetReason = reason
        }
        stateLock.unlock()
    }

    // feed のスレッドから、聞き取り中の変換後の音声ごとに呼ぶ。outsideReply は、SpeechAnalyzer に渡す（返答の再生中でない）か。
    func feed(_ buffer: AVAudioPCMBuffer, startFrame: Int64, outsideReply: Bool) {
        let count = Int64(buffer.frameLength)
        let format = buffer.format
        guard count > 0 else { return }
        stateLock.lock()
        guard !stopped, let windowFrames else {
            stateLock.unlock()
            return
        }
        guard format.sampleRate == Self.sampleRate, format.channelCount == 1 else {
            // observeVad と同じく、16000Hz、1ch でない音声は渡さない。戻ったら作り直す。
            if nextFrame != nil, resetReason == nil {
                resetReason = "形式の変更（\(Int(format.sampleRate))Hz \(format.channelCount)ch）"
            }
            nextFrame = nil
            inputFormat = nil
            stateLock.unlock()
            return
        }
        if let inputFormat, inputFormat != format, resetReason == nil {
            resetReason = "形式の変更（\(SpeechPipeline.describe(format))）"
        }
        inputFormat = format
        if let nextFrame, nextFrame != startFrame, resetReason == nil {
            resetReason = "聞き取りの再開"
        }
        nextFrame = startFrame + count
        if dropping {
            guard pendingFrames == 0 else {
                droppedFrames += count
                stateLock.unlock()
                return
            }
            dropping = false
            if resetReason == nil {
                resetReason = "滞留で破棄した"
            }
        }
        // 上限は windowDuration の既定値（窓 1 つ分）。アプリで値を決めない。変換の前に破棄し、変換の負荷も増やさない。
        guard pendingFrames <= windowFrames else {
            dropping = true
            droppedFrames += count
            stateLock.unlock()
            return
        }
        pendingFrames += count
        let reset = resetReason
        resetReason = nil
        stateLock.unlock()

        // 変換は、タップのコールバックが戻る前に、新しく確保したバッファーに書き込む。変換後の音声は、入力と出力の format が
        // 同じとき、タップのバッファーそのもの（AnalyzerTimeline.convert）なので、解析キューには渡さない。AVAudioEngine の
        // 文書は、タップのバッファーを block が戻ったあとに読んでよいとは書いていない。同じ format でもコピーを省かない。
        let started = ProcessInfo.processInfo.systemUptime
        let output: AVAudioPCMBuffer
        do {
            if converter?.inputFormat != format {
                converter = AVAudioConverter(from: format, to: Self.analyzerFormat)
            }
            guard let converter else {
                throw NSError(domain: "SrdSound", code: 1, userInfo: [NSLocalizedDescriptionKey: "AVAudioConverter を作れなかった"])
            }
            guard let created = AVAudioPCMBuffer(pcmFormat: Self.analyzerFormat, frameCapacity: buffer.frameLength) else {
                throw NSError(domain: "SrdSound", code: 2, userInfo: [NSLocalizedDescriptionKey: "\(count) フレームのバッファーを確保できない"])
            }
            try converter.convert(to: created, from: buffer)
            guard created.frameLength == buffer.frameLength else {
                throw NSError(domain: "SrdSound", code: 3, userInfo: [NSLocalizedDescriptionKey: "変換後のフレーム数 \(created.frameLength) が入力の \(count) と違う"])
            }
            output = created
        } catch {
            stateLock.lock()
            pendingFrames -= count
            stateLock.unlock()
            fail("AVAudioConverter（\(SpeechPipeline.describe(format)) → \(SpeechPipeline.describe(Self.analyzerFormat))）", error)
            return
        }
        let convertMs = (ProcessInfo.processInfo.systemUptime - started) * 1000
        queue.async { [self] in
            analyze(output, startFrame: startFrame, outsideReply: outsideReply, reset: reset, sourceFormat: format, convertMs: convertMs)
            stateLock.lock()
            pendingFrames -= count
            stateLock.unlock()
        }
    }

    // 解析キューの上で呼ぶ。
    private func analyze(_ buffer: AVAudioPCMBuffer, startFrame: Int64, outsideReply: Bool, reset: String?, sourceFormat: AVAudioFormat, convertMs: Double) {
        stateLock.lock()
        let isStopped = stopped
        stateLock.unlock()
        guard !isStopped else {
            observer?.flushQuiet()
            analyzer = nil
            observer = nil
            return
        }
        if let reset, let old = analyzer {
            // 窓に満たない音声の結果が出た場合も、観測側が、ほかの結果と同じ規則で扱う。
            old.completeAnalysis()
            // SNAudioStreamAnalyzer は observer を弱参照で持ち、requestDidComplete が completeAnalysis の中で呼ばれるとは文書に無いので、
            // 手放す前に、まとめている途中の結果をここで出す。
            observer?.flushQuiet()
            analyzer = nil
            observer = nil
            stats.recreated += 1
            stats.lastReason = reset
        }
        if analyzer == nil, !createAnalyzer(startFrame: startFrame, sourceFormat: sourceFormat) {
            return
        }
        guard let analyzer, let observer else { return }
        let count = Int64(buffer.frameLength)
        stats.convertCalls += 1
        stats.convertTotalMs += convertMs
        stats.convertMaxMs = max(stats.convertMaxMs, convertMs)
        stats.frames += count
        if buffer.format == Self.analyzerFormat {
            let local = startFrame - analyzerOrigin
            if !outsideReply {
                // 結果は analyze の中で届きうるので、渡す前に足す。
                observer.markReply(start: Double(local) / Self.sampleRate, end: Double(local + count) / Self.sampleRate)
            }
            let started = ProcessInfo.processInfo.systemUptime
            analyzer.analyze(buffer, atAudioFramePosition: AVAudioFramePosition(local))
            let elapsedMs = (ProcessInfo.processInfo.systemUptime - started) * 1000
            stats.analyzeCalls += 1
            stats.analyzeTotalMs += elapsedMs
            stats.analyzeMaxMs = max(stats.analyzeMaxMs, elapsedMs)
        } else {
            stats.mismatched += 1
        }
        guard Double(stats.frames) >= Self.sampleRate else { return }
        stateLock.lock()
        let dropped = droppedFrames
        let overlapped = replyResults
        droppedFrames = 0
        replyResults = 0
        stateLock.unlock()
        let reason = stats.recreated > 0 ? "（直近の理由 \(stats.lastReason)）" : ""
        report("obsSoundTime", "analyze \(stats.analyzeCalls) 回、渡した音声 \(Self.seconds(Double(stats.frames) / Self.sampleRate)) 秒、"
            + "推論の合計 \(Self.seconds(stats.analyzeTotalMs)) ms、最大 \(Self.seconds(stats.analyzeMaxMs)) ms、"
            + "feed の中の変換 \(stats.convertCalls) 回、合計 \(Self.seconds(stats.convertTotalMs)) ms、最大 \(Self.seconds(stats.convertMaxMs)) ms、"
            + "滞留で破棄した音声 \(Self.seconds(Double(dropped) / Self.sampleRate)) 秒、format の不一致で渡さなかった \(stats.mismatched) 回、"
            + "返答の再生と重なった結果 \(overlapped) 件、作り直した \(stats.recreated) 回\(reason)")
        stats = (0, 0, 0, 0, 0, 0, 0, 0, 0, "")
    }

    // 解析キューの上で呼ぶ。
    private func createAnalyzer(startFrame: Int64, sourceFormat: AVAudioFormat) -> Bool {
        guard let request else { return false }
        let created = SNAudioStreamAnalyzer(format: Self.analyzerFormat)
        let createdObserver = SrdSoundObserver(owner: self, originSeconds: Double(startFrame) / Self.sampleRate)
        do {
            // 同じリクエストを複数の SNAudioStreamAnalyzer で使える（SNAudioStreamAnalyzer の文書）。
            try created.add(request, withObserver: createdObserver)
        } catch {
            fail("SNAudioStreamAnalyzer の addRequest", error)
            return false
        }
        analyzer = created
        observer = createdObserver
        analyzerOrigin = startFrame
        if !modelReported {
            modelReported = true
            report("soundModel", "SNClassifySoundRequest(.version1) を作った。\(requestSummary)、SNAudioStreamAnalyzer の format \(SpeechPipeline.describe(Self.analyzerFormat))、"
                + "変換前の format \(SpeechPipeline.describe(sourceFormat))")
        }
        return true
    }

    fileprivate func note(start: Double, end: Double, confidence: Double) {
        stateLock.lock()
        recent.append((start, end, confidence))
        recent.removeAll { $0.end < end - Self.recentSeconds }
        stateLock.unlock()
    }

    // 指定した範囲（全体の時間軸の秒）と重なる結果の、speech の confidence の最大。範囲の全体の結果がそろっていなければ nil。
    // 届いた分だけの最大を返さないのは、まだ結果の無い部分で話していた発話を、物音とみなさないため。
    func maxSpeech(from start: Double, to end: Double) -> Double? {
        stateLock.lock()
        let overlapping = recent.filter { $0.start < end && start < $0.end }.sorted { $0.start < $1.start }
        stateLock.unlock()
        var covered = start
        for result in overlapping where result.start <= covered {
            covered = max(covered, result.end)
        }
        return covered >= end ? overlapping.map(\.confidence).max() : nil
    }

    // start から end までに重なる結果のうち、limit までに終わった窓だけの speech の最大。limit より後の返答のエコーを含めない。
    func maxSpeech(from start: Double, to end: Double, endedBy limit: Double) -> Double? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return recent.filter { $0.start < end && start < $0.end && $0.end <= limit }.map(\.confidence).max()
    }

    fileprivate func countReplyResult() {
        stateLock.lock()
        replyResults += 1
        stateLock.unlock()
    }

    fileprivate func emit(_ kind: String, _ text: String) {
        report(kind, text)
    }

    // 失敗したら、このアプリの実行の間は止める。失敗のたびに作り直さない（同じ原因の失敗でログを増やさない）。
    fileprivate func fail(_ what: String, _ error: Error) {
        guard stop() else { return }
        let ns = error as NSError
        let detail = ns.domain == "SrdSound" ? "（\(ns.localizedDescription)）" : ""
        report("soundError", "\(what) が失敗した: domain \(ns.domain) code \(ns.code)\(detail)。このアプリの実行の間は音の判定を止める（音声認識は続ける）")
        queue.async { [self] in
            observer?.flushQuiet()
            analyzer = nil
            observer = nil
        }
    }

    // 止めたら true。すでに止めていたら false。
    @discardableResult
    private func stop() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        guard !stopped else { return false }
        stopped = true
        return true
    }

    fileprivate static func seconds(_ value: Double) -> String {
        String(format: "%.2f", value)
    }
}

// SNAudioStreamAnalyzer ごとに作る。SNAudioStreamAnalyzer の時間軸（作った時点から）の、出さない範囲を持つ。結果の
// コールバックは、どのスレッドから来るかが文書に無いので、lock で守る。
final class SrdSoundObserver: NSObject, SNResultsObserving, @unchecked Sendable {
    private weak var owner: SrdSound?
    private let originSeconds: Double
    private let lock = NSLock()
    private var replyRanges: [(start: Double, end: Double)] = []
    private var firstReported = false
    // DeviceHealth.cs の SpeechConfidence と同じ値。これ以上の結果は、DeviceHealth が 1 件ずつ使う。DeviceHealth は行の小数点以下 3 桁の値で
    // 比べるので、同じ桁に丸めてから比べる。
    private static let quietConfidence = 0.1
    private static let quietInterval = 10.0
    // まとめている間の結果。時刻は、この解析器の時間軸の秒。
    private var quiet: (count: Int, start: Double, end: Double, maxConfidence: Double)?

    fileprivate init(owner: SrdSound, originSeconds: Double) {
        self.owner = owner
        self.originSeconds = originSeconds
    }

    fileprivate func markReply(start: Double, end: Double) {
        lock.lock()
        if let last = replyRanges.last, abs(last.end - start) < 1e-6 {
            replyRanges[replyRanges.count - 1].end = end
        } else {
            replyRanges.append((start, end))
        }
        lock.unlock()
    }

    func request(_ request: SNRequest, didProduce result: SNResult) {
        guard let result = result as? SNClassificationResult else { return }
        let range = result.timeRange
        let start = range.start.seconds
        let end = CMTimeRangeGetEnd(range).seconds
        // speech 以外のラベルは読まない。
        let confidence = result.classification(forIdentifier: "speech")?.confidence
        if let confidence {
            owner?.note(start: originSeconds + start, end: originSeconds + end, confidence: confidence)
        }
        lock.lock()
        replyRanges.removeAll { $0.end <= start }
        let overlapsReply = replyRanges.contains { $0.start < end && start < $0.end }
        let first = !firstReported
        if first {
            firstReported = true
        }
        var quietLine: String?
        if !first, !overlapsReply, let confidence, (confidence * 1000).rounded() / 1000 < Self.quietConfidence {
            let previous = quiet ?? (0, start, end, confidence)
            quiet = (previous.count + 1, previous.start, end, max(previous.maxConfidence, confidence))
            if end - previous.start >= Self.quietInterval { quietLine = takeQuiet() }
            lock.unlock()
            if let quietLine { owner?.emit("obsSound", quietLine) }
            return
        }
        quietLine = takeQuiet()
        lock.unlock()
        if let quietLine { owner?.emit("obsSound", quietLine) }
        if overlapsReply {
            owner?.countReplyResult()
        }
        let speech = confidence.map { String(format: "%.3f", $0) } ?? "なし"
        var text = "区間 \(SrdSound.seconds(originSeconds + start))〜\(SrdSound.seconds(originSeconds + end)) 秒、speech \(speech)"
        if overlapsReply {
            text += "、返答の再生と重なる"
        }
        if first {
            // timeRange が analyze に渡したフレーム位置と同じ時間軸かを、実機のログで確認するため（設計書の確認事項 6）。
            text += "。この解析器の最初の結果の timeRange: start \(range.start.value)/\(range.start.timescale)、duration \(range.duration.value)/\(range.duration.timescale)、"
                + "解析器の原点 \(SrdSound.seconds(originSeconds)) 秒"
        }
        owner?.emit("obsSound", text)
    }

    // lock の中で呼ぶ。まとめた結果の行を作り、空に戻す。
    private func takeQuiet() -> String? {
        guard let current = quiet else { return nil }
        quiet = nil
        return "区間 \(SrdSound.seconds(originSeconds + current.start))〜\(SrdSound.seconds(originSeconds + current.end)) 秒、"
            + "\(Self.quietConfidence) 未満の confidence の結果 \(current.count) 件、confidence の最大 \(String(format: "%.3f", current.maxConfidence))"
    }

    // まとめている途中の結果を出す。無ければ何もしない。
    fileprivate func flushQuiet() {
        lock.lock()
        let line = takeQuiet()
        lock.unlock()
        if let line { owner?.emit("obsSound", line) }
    }

    func request(_ request: SNRequest, didFailWithError error: Error) {
        owner?.fail("SNClassifySoundRequest（didFailWithError）", error)
    }
}
