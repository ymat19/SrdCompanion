import Accelerate
import Foundation
import SherpaOnnx
import SherpaOnnxC

// silero-vad v6.3 を、マイクの処理と別のキューで動かす。読み込めないときと、処理が戻らないときも、マイクの処理は v6.2.1 で続ける。
// SherpaOnnxVoiceActivityDetectorWrapper を使わないのは、読み込みに失敗すると fatalError でアプリを終了させるため。C の関数は nil を返す。
final class SrdFineVad: @unchecked Sendable {
    // 1 回の処理を待つ最長の秒。実機の処理は、検出器 1 つで、音声 1 秒あたり約 10 ms である。
    private static let waitSeconds = 0.5
    private static let slowLoadSeconds = 3.0
    // 処理が戻らなかった回数の、作り直しをやめる上限。戻らないスレッドを増やし続けないため。
    private static let maxStuck = 3
    nonisolated(unsafe) private static var stuckCount = 0
    private static let stuckLock = NSLock()

    private enum State { case loading, ready, off }
    // 読み込みは 1 つずつにする。同時に読み込むと、LoadMarker が、もう 1 つの読み込みを、途中で終了したものと誤る。
    private static let loadQueue = DispatchQueue(label: "com.ymat19.srdcompanion.finevad.load", qos: .utility)
    private let queue = DispatchQueue(label: "com.ymat19.srdcompanion.finevad", qos: .userInteractive)
    private let report: (String) -> Void
    private let created = ProcessInfo.processInfo.systemUptime
    private let lock = NSLock()
    private var state = State.loading
    private var slowReported = false
    // 読み込みで 1 度だけ書き、state が ready になってからは queue の中だけで触る。並びは Kind の順。
    // sherpa-onnx の C API が声の確率を返さないので、しきい値と最短の無音の組み合わせごとに VAD を作る。
    private var detectors: [OpaquePointer] = []
    private enum Kind: Int, CaseIterable {
        case speaking, hinted, steady, maybe, faint

        // minSpeech と silence は、speaking の値。
        func values(minSpeech: Double, silence: Double) -> (threshold: Float, minSpeech: Float, silence: Float) {
            switch self {
            case .speaking: (0.5, Float(minSpeech), Float(silence))
            // v6.3 が音楽を声と判定した 38 回（シミュレーション）で、v6.2.1 が返した声の確率は 0.19 以下だった。
            case .hinted: (0.2, 0.03, 0.1)
            case .steady: (0.4, 0.03, 0.1)
            // maybe と faint に分けるのは、1 つのしきい値では、途中で区切る回数と、区切りの速さの両方を保てないため（シミュレーション）。
            case .maybe: (0.25, 0.03, 0.03)
            case .faint: (0.2, 0.03, 0.03)
            }
        }
    }

    struct Voice {
        // v6.3 が、発話区間の中と判定した。
        var speaking = false
        // しきい値を下げた v6.2.1 も、声に反応した。v6.3 が声と判定した音楽と、声を分けるために使う。
        var hinted = false
        // speaking より短い無音で終わる v6.3 が、声に反応している。声が終わったことを、speaking より早く見つけるために使う。
        var steady = false
        // しきい値を下げた v6.3 が、声に反応している。音楽や返答のエコーにも反応する。faint のほうが、小さい声に反応する。
        // 声が終わったように見えても、小さい声が続いていることを見つけるために使う。音量で見つける方法を採らないのは、録音に入る息や響きの尾まで
        // 声とみなし、話し終えたあとの区切りが遅くなるため（シミュレーション）。
        var maybe = false
        var faint = false
    }

    init(path: String, hintPath: String, silence: Double, minSpeech: Double, maxSpeech: Float, bufferSeconds: Float, report: @escaping (String) -> Void) {
        self.report = report
        Self.stuckLock.lock()
        let stuck = Self.stuckCount
        Self.stuckLock.unlock()
        guard stuck < Self.maxStuck else {
            state = .off
            report("処理が \(stuck) 回戻らなかったので、v6.3 を使わない。v6.2.1 だけで検出する")
            return
        }
        Self.loadQueue.async { [self] in load(path, hintPath, silence, minSpeech, maxSpeech, bufferSeconds) }
    }

    deinit {
        for vad in detectors {
            SherpaOnnxDestroyVoiceActivityDetector(vad)
        }
    }

    private func load(_ path: String, _ hintPath: String, _ silence: Double, _ minSpeech: Double, _ maxSpeech: Float, _ bufferSeconds: Float) {
        if let missing = [path, hintPath].first(where: { !FileManager.default.fileExists(atPath: $0) }) { return fail("ファイルが無い: \(missing)") }
        // 例外にも nil にもならずにアプリが終了した場合、起動のたびに終了しないようにする。
        let marker = LoadMarker()
        guard !marker.blocked else { return fail("読み込みの途中でアプリが終了することが \(marker.count) 回続いた。最後の終了から 1 日たつまで読み込まない") }
        marker.begin()
        let made = Kind.allCases.map { kind in
            let values = kind.values(minSpeech: minSpeech, silence: silence)
            return make(sherpaOnnxSileroVadModelConfig(model: kind == .hinted ? hintPath : path, threshold: values.threshold, minSilenceDuration: values.silence,
                                                       minSpeechDuration: values.minSpeech, maxSpeechDuration: maxSpeech), bufferSeconds)
        }
        marker.end()
        detectors = made.compactMap { $0 }
        guard detectors.count == made.count else { return fail("モデルを読み込めない: \(made[Kind.hinted.rawValue] == nil ? hintPath : path)") }
        lock.lock()
        if state == .loading { state = .ready }
        lock.unlock()
        report("v6.3 を使い始めた。読み込み \(milliseconds(since: created)) ms、無音 \(silence) 秒、最短の発話 \(minSpeech) 秒")
    }

    // 1 度推論してから返す。推論で終了するモデルも、LoadMarker で見つけるため。
    private func make(_ silero: SherpaOnnxSileroVadModelConfig, _ bufferSeconds: Float) -> OpaquePointer? {
        var config = sherpaOnnxVadModelConfig(sileroVad: silero)
        guard let made = SherpaOnnxCreateVoiceActivityDetector(&config, bufferSeconds) else { return nil }
        let silent = [Float](repeating: 0, count: 1024)
        SherpaOnnxVoiceActivityDetectorAcceptWaveform(made, silent, Int32(silent.count))
        SherpaOnnxVoiceActivityDetectorReset(made)
        return made
    }

    private func fail(_ reason: String) {
        lock.lock()
        state = .off
        lock.unlock()
        report("v6.3 を使わず、v6.2.1 だけで検出する: \(reason)")
    }

    // chunks ごとの結果を返す。使えないときは nil を返す。読み込みは待たない。
    func detect(_ chunks: [[Float]]) -> [Voice]? {
        lock.lock()
        let now = state
        let slow = now == .loading && !slowReported && ProcessInfo.processInfo.systemUptime - created >= Self.slowLoadSeconds
        if slow { slowReported = true }
        lock.unlock()
        if slow {
            report("v6.3 の読み込みが \(Self.slowLoadSeconds) 秒たっても終わらない。終わるまで v6.2.1 だけで検出する")
        }
        guard now == .ready else { return nil }
        let result = Result()
        queue.async { [self] in
            // 検出器どうしは独立なので、同時に動かして、マイクの処理の待ちを短くする。
            let count = chunks.count
            var flags = [Bool](repeating: false, count: detectors.count * count)
            flags.withUnsafeMutableBufferPointer { buffer in
                nonisolated(unsafe) let buffer = buffer
                DispatchQueue.concurrentPerform(iterations: detectors.count) { index in
                    for (offset, chunk) in chunks.enumerated() {
                        buffer[index * count + offset] = Self.accept(chunk, detectors[index])
                    }
                }
            }
            result.finish((0..<count).map { offset in
                let on = { (kind: Kind) in flags[kind.rawValue * count + offset] }
                return Voice(speaking: on(.speaking), hinted: on(.hinted), steady: on(.steady), maybe: on(.maybe), faint: on(.faint))
            })
        }
        if let values = result.wait(Self.waitSeconds) {
            return values.count == chunks.count ? values : nil
        }
        lock.lock()
        state = .off
        lock.unlock()
        Self.stuckLock.lock()
        Self.stuckCount += 1
        Self.stuckLock.unlock()
        report("v6.3 の処理が \(Self.waitSeconds) 秒たっても戻らないので、v6.2.1 だけで検出する")
        return nil
    }

    private static func accept(_ chunk: [Float], _ vad: OpaquePointer) -> Bool {
        SherpaOnnxVoiceActivityDetectorAcceptWaveform(vad, chunk, Int32(chunk.count))
        // 区間の音声は使わない。残すと、ためる量が増え続ける。
        SherpaOnnxVoiceActivityDetectorClear(vad)
        return SherpaOnnxVoiceActivityDetectorDetected(vad) == 1
    }

    func reset() {
        lock.lock()
        let ready = state == .ready
        lock.unlock()
        guard ready else { return }
        queue.async { [self] in
            for vad in detectors { SherpaOnnxVoiceActivityDetectorReset(vad) }
        }
    }

    private func milliseconds(since start: TimeInterval) -> Int {
        Int((ProcessInfo.processInfo.systemUptime - start) * 1000)
    }

    private final class Result: @unchecked Sendable {
        private let done = DispatchSemaphore(value: 0)
        private let lock = NSLock()
        private var values: [Voice]?

        func finish(_ values: [Voice]) {
            lock.lock()
            self.values = values
            lock.unlock()
            done.signal()
        }

        func wait(_ seconds: Double) -> [Voice]? {
            guard done.wait(timeout: .now() + seconds) == .success else { return nil }
            lock.lock()
            defer { lock.unlock() }
            return values
        }
    }

    // UserDefaults を使わないのは、書いた直後にアプリが終了すると、値が残らないことがあるため。
    // 1 回の終了で止めないのは、利用者や iOS がアプリを終了させた時刻が、読み込みと重なることがあるため。続けて重なることはまず無いので、2 回続いたら
    // v6.3 が原因とみなす。それでも誤ることはあるので、1 日たったら 1 回だけ試し直す。
    private struct LoadMarker {
        private static let limit = 2
        private static let retrySeconds: TimeInterval = 24 * 3600
        private let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("finevad-load")
        private let build = Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? ""
        // このビルドで、読み込みの途中でアプリが終了することが続いた回数。
        let count: Int

        init() {
            let parts = (try? String(contentsOf: url, encoding: .utf8))?.split(separator: " ", omittingEmptySubsequences: false) ?? []
            count = parts.count == 2 && parts[0] == build ? Int(parts[1]) ?? 0 : 0
        }

        var blocked: Bool {
            guard count >= Self.limit, let written = (try? FileManager.default.attributesOfItem(atPath: url.path))?[.modificationDate] as? Date else { return false }
            return abs(written.timeIntervalSinceNow) < Self.retrySeconds
        }

        func begin() {
            try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? "\(build) \(count + 1)".write(to: url, atomically: true, encoding: .utf8)
        }

        func end() {
            try? FileManager.default.removeItem(at: url)
        }
    }
}

// 音の大きさ（dBFS）。bands は、声の成分がある 100〜7500 Hz を 7 つに分けた帯域ごとの値。
struct SoundLevel {
    static let silent = SoundLevel(whole: -100, bands: [Double](repeating: -100, count: edges.count - 1))
    private static let edges = [100, 300, 600, 1000, 1700, 2800, 4500, 7500]
    private static let size = 512
    private static let sampleRate = 16000
    private static let transform = try? vDSP.DiscreteFourierTransform(count: size, direction: .forward, transformType: .complexComplex, ofType: Float.self)
    private static let window = vDSP.window(ofType: Float.self, usingSequence: .hanningDenormalized, count: size, isHalfWindow: false)

    var whole: Double
    var bands: [Double]

    private init(whole: Double, bands: [Double]) {
        self.whole = whole
        self.bands = bands
    }

    // samples は、16000 Hz の、512 サンプル以下の音声。
    init(_ samples: [Float]) {
        self = .silent
        guard !samples.isEmpty, samples.count <= Self.size, let transform = Self.transform else { return }
        whole = Self.db(vDSP.meanSquare(samples))
        let padded = samples + [Float](repeating: 0, count: Self.size - samples.count)
        let (real, imaginary) = transform.transform(real: vDSP.multiply(padded, Self.window), imaginary: [Float](repeating: 0, count: Self.size))
        let power = zip(real, imaginary).map { (re: Float, im: Float) -> Float in re * re + im * im }
        let scale = 2 / (Float(Self.size) * vDSP.sumOfSquares(Self.window))
        bands = zip(Self.edges, Self.edges.dropFirst()).map { low, high in
            let bins = low * Self.size / Self.sampleRate..<high * Self.size / Self.sampleRate
            return Self.db(power[bins].reduce(0, +) * scale)
        }
    }

    func louder(_ other: SoundLevel) -> SoundLevel {
        SoundLevel(whole: max(whole, other.whole), bands: zip(bands, other.bands).map { max($0, $1) })
    }

    private static func db(_ power: Float) -> Double {
        10 * log10(Double(power) + 1e-10)
    }
}

// マイクに入った音が、アプリの鳴らしている音楽と環境音だけで説明できる音量かを調べる。
// 部屋の響きと雑音が加わった音楽を、v6.3 は声と判定することがある。曲そのものは声と判定しないので、参照信号に VAD を掛ける方法では分けられない。
// 全体の音量 1 つで比べないのは、曲の途中で高い音と低い音の割合が変わると、見積もりがずれるため。シミュレーションでは、盛り上がった曲を声とみなし、
// 音楽に重なる小さい声も見逃した。
struct MusicLevel {
    // 音楽から見積もった音量を、bandsNeeded 個以上の帯域でこれだけ超えれば、ほかの音がある。
    private static let marginDb = 4.0
    private static let nowMarginDb = 3.0
    private static let bandsNeeded = 2
    private static let audibleDb = -70.0
    // エコーの遅れ（約 0.27 秒）と、部屋の響きを含む秒。
    private static let referenceSeconds = 1.0
    private static let microphoneSeconds = 0.4
    private static let secondsKept = 30
    private static let gainsNeeded = 5

    private var references: [(at: Double, level: SoundLevel)] = []
    private var microphone: [(at: Double, level: SoundLevel)] = []
    // 1 秒ごとの、マイクの最大と、参照信号の最大との差。
    private var gains: [[Double]] = []
    // 1 秒ごとの、マイクの最大。
    private var peaks: [[Double]] = []
    private var gain: [Double] = []
    private var floor: [Double] = []
    private var secondStart = 0.0
    private var secondPeak = SoundLevel.silent

    mutating func addReference(_ level: SoundLevel, at position: Double) {
        references.append((position, level))
    }

    mutating func addMicrophone(_ level: SoundLevel, at position: Double) {
        microphone.append((position, level))
        microphone.removeAll { $0.at < position - Self.microphoneSeconds }
        references.removeAll { $0.at < position - Self.referenceSeconds }
        secondPeak = secondPeak.louder(level)
        guard position - secondStart >= 1 else { return }
        // 0 のサンプルだけの 1 秒（マイクを切り替えた直後など）は、雑音の音量に数えない。
        if secondPeak.whole > SoundLevel.silent.whole + 1 {
            Self.keep(secondPeak.bands, in: &peaks)
            floor = Self.perBand(peaks) { $0[0] }
            if let reference {
                Self.keep(zip(secondPeak.bands, reference.bands).map { $0 - $1 }, in: &gains)
                // 中央値にするのは、利用者が話していた秒の値を除くため。
                gain = Self.perBand(gains) { $0[$0.count / 2] }
            }
        }
        secondStart = position
        secondPeak = .silent
    }

    private static func keep(_ values: [Double], in list: inout [[Double]]) {
        list.append(values)
        if list.count > secondsKept { list.removeFirst() }
    }

    private static func perBand(_ list: [[Double]], _ pick: ([Double]) -> Double) -> [Double] {
        list[0].indices.map { band in pick(list.map { $0[band] }.sorted()) }
    }

    private static func loudest(_ list: [(at: Double, level: SoundLevel)]) -> SoundLevel {
        list.reduce(.silent) { $0.louder($1.level) }
    }

    private var reference: SoundLevel? {
        let level = Self.loudest(references)
        return level.whole > Self.audibleDb ? level : nil
    }

    // 音楽か環境音が、マイクに届きうる音量で鳴っている。
    var audible: Bool { reference != nil }

    // 音楽と環境音だけでは説明できない音が、直近の microphoneSeconds にある。
    var exceeded: Bool {
        // 測り終えるまで既定の値で比べる方法を採らないのは、実際の値と違うと、鳴り始めの音楽を声とみなすため。
        louderBands(Self.loudest(microphone), marginDb: Self.marginDb).map { $0 >= Self.bandsNeeded } ?? false
    }

    // いまの音に、音楽と環境音より大きい音が少しでもある。声が終わったことをすぐに見つけるため、exceeded より短い音と小さい差で比べる。
    // 測り終えるまでは、声が続いている可能性があるものとして true を返す。
    var exceededNow: Bool {
        guard let last = microphone.last else { return true }
        return louderBands(last.level, marginDb: Self.nowMarginDb).map { $0 > 0 } ?? true
    }

    // 音楽から見積もった音量を marginDb より大きく超える帯域の数。音楽が鳴っていなければ、すべての帯域を数える。測り終えるまでは nil。
    private func louderBands(_ level: SoundLevel, marginDb: Double) -> Int? {
        guard let reference else { return level.bands.count }
        guard gains.count >= Self.gainsNeeded else { return nil }
        // 音楽の音がほとんど無い帯域では、マイクの雑音のほうが大きい。雑音の音量を下限にしないと、その雑音を、ほかの音とみなす。
        return level.bands.indices.filter { level.bands[$0] > max(reference.bands[$0] + gain[$0], floor[$0]) + marginDb }.count
    }
}
