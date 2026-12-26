import Foundation
import SherpaOnnx
import SherpaOnnxC

// silero-vad v6.3 を、マイクの処理と別のキューで動かす。読み込めないときと、処理が戻らないときも、マイクの処理は v6.2.1 で続ける。
// SherpaOnnxVoiceActivityDetectorWrapper を使わないのは、読み込みに失敗すると fatalError でアプリを終了させるため。C の関数は nil を返す。
final class SrdFineVad: @unchecked Sendable {
    // 1 回の処理を待つ最長の秒。実機の処理は、音声 1 秒あたり約 10 ms である。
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
    // 読み込みで 1 度だけ書き、state が ready になってからは queue の中だけで触る。
    private var detector: OpaquePointer?

    init(path: String, silence: Double, minSpeech: Double, maxSpeech: Float, bufferSeconds: Float, report: @escaping (String) -> Void) {
        self.report = report
        Self.stuckLock.lock()
        let stuck = Self.stuckCount
        Self.stuckLock.unlock()
        guard stuck < Self.maxStuck else {
            state = .off
            report("処理が \(stuck) 回戻らなかったので、v6.3 を使わない。v6.2.1 だけで検出する")
            return
        }
        Self.loadQueue.async { [self] in load(path, silence, minSpeech, maxSpeech, bufferSeconds) }
    }

    deinit {
        if let detector {
            SherpaOnnxDestroyVoiceActivityDetector(detector)
        }
    }

    private func load(_ path: String, _ silence: Double, _ minSpeech: Double, _ maxSpeech: Float, _ bufferSeconds: Float) {
        guard FileManager.default.fileExists(atPath: path) else { return fail("ファイルが無い: \(path)") }
        // 例外にも nil にもならずにアプリが終了した場合、起動のたびに終了しないよう、このビルドでは次から読み込まない。
        let marker = LoadMarker()
        guard !marker.interrupted else { return fail("このビルドで、前に読み込みの途中でアプリが終了した") }
        marker.begin()
        let silero = sherpaOnnxSileroVadModelConfig(model: path, minSilenceDuration: Float(silence), minSpeechDuration: Float(minSpeech), maxSpeechDuration: maxSpeech)
        var config = sherpaOnnxVadModelConfig(sileroVad: silero)
        guard let made = SherpaOnnxCreateVoiceActivityDetector(&config, bufferSeconds) else {
            marker.end()
            return fail("モデルを読み込めない: \(path)")
        }
        detector = made
        let silent = [Float](repeating: 0, count: 1024)
        SherpaOnnxVoiceActivityDetectorAcceptWaveform(made, silent, Int32(silent.count))
        SherpaOnnxVoiceActivityDetectorReset(made)
        marker.end()
        lock.lock()
        if state == .loading { state = .ready }
        lock.unlock()
        report("v6.3 を使い始めた。読み込み \(milliseconds(since: created)) ms、無音 \(silence) 秒、最短の発話 \(minSpeech) 秒")
    }

    private func fail(_ reason: String) {
        lock.lock()
        state = .off
        lock.unlock()
        report("v6.3 を使わず、v6.2.1 だけで検出する: \(reason)")
    }

    // chunks ごとに、発話区間の中かを返す。使えないときは nil を返す。読み込みは待たない。
    func detect(_ chunks: [[Float]]) -> [Bool]? {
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
            guard let detector else { return result.finish([]) }
            result.finish(chunks.map { chunk in
                SherpaOnnxVoiceActivityDetectorAcceptWaveform(detector, chunk, Int32(chunk.count))
                // 区間の音声は使わない。残すと、ためる量が増え続ける。
                SherpaOnnxVoiceActivityDetectorClear(detector)
                return SherpaOnnxVoiceActivityDetectorDetected(detector) == 1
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

    func reset() {
        lock.lock()
        let ready = state == .ready
        lock.unlock()
        guard ready else { return }
        queue.async { [self] in
            if let detector { SherpaOnnxVoiceActivityDetectorReset(detector) }
        }
    }

    private func milliseconds(since start: TimeInterval) -> Int {
        Int((ProcessInfo.processInfo.systemUptime - start) * 1000)
    }

    private final class Result: @unchecked Sendable {
        private let done = DispatchSemaphore(value: 0)
        private let lock = NSLock()
        private var values: [Bool]?

        func finish(_ values: [Bool]) {
            lock.lock()
            self.values = values
            lock.unlock()
            done.signal()
        }

        func wait(_ seconds: Double) -> [Bool]? {
            guard done.wait(timeout: .now() + seconds) == .success else { return nil }
            lock.lock()
            defer { lock.unlock() }
            return values
        }
    }

    // UserDefaults を使わないのは、書いた直後にアプリが終了すると、値が残らないことがあるため。
    private struct LoadMarker {
        private let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("finevad-load")
        private let build = Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? ""

        var interrupted: Bool { (try? String(contentsOf: url, encoding: .utf8)) == build }

        func begin() {
            try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? build.write(to: url, atomically: true, encoding: .utf8)
        }

        func end() {
            try? FileManager.default.removeItem(at: url)
        }
    }
}

// マイクに入った音が、アプリの鳴らしている音楽と環境音だけで説明できる音量かを調べる。
// 部屋の響きと雑音が加わった音楽を、v6.3 は声と判定することがある。曲そのものは声と判定しないので、参照信号に VAD を掛ける方法では分けられない。
struct MusicLevel {
    // 音楽から見積もった音量を、これだけ超えれば、ほかの音がある。シミュレーション（27 音と踊る曲、-62〜-50 dBFS）で、音楽だけの開始を
    // ほぼ無くし、-40 dBFS の声の検出を減らさない値。
    private static let marginDb = 3.0
    // 測るまでの、マイクの音量 − 参照信号の音量。実機の obsAec の「エコーの経路のゲイン」。
    private static let defaultGainDb = -21.0
    private static let audibleDb = -70.0
    // エコーの遅れ（約 0.27 秒）と、部屋の響きを含む秒。
    private static let referenceSeconds = 1.0
    private static let microphoneSeconds = 0.4
    private static let gainsKept = 30
    private static let gainsNeeded = 5

    private var references: [(at: Double, db: Double)] = []
    private var microphone: [(at: Double, db: Double)] = []
    private var gains: [Double] = []
    private var secondStart = 0.0
    private var secondPeak = -Double.infinity

    mutating func addReference(_ db: Double, at position: Double) {
        references.append((position, db))
    }

    mutating func addMicrophone(_ db: Double, at position: Double) {
        microphone.append((position, db))
        microphone.removeAll { $0.at < position - Self.microphoneSeconds }
        references.removeAll { $0.at < position - Self.referenceSeconds }
        secondPeak = max(secondPeak, db)
        guard position - secondStart >= 1 else { return }
        if let reference {
            gains.append(secondPeak - reference)
            if gains.count > Self.gainsKept { gains.removeFirst() }
        }
        secondStart = position
        secondPeak = -.infinity
    }

    private var reference: Double? {
        references.map(\.db).max().flatMap { $0 > Self.audibleDb ? $0 : nil }
    }

    var exceeded: Bool {
        guard let reference, let level = microphone.map(\.db).max() else { return true }
        // 中央値にするのは、利用者が話していた秒の値を除くため。
        let gain = gains.count >= Self.gainsNeeded ? gains.sorted()[gains.count / 2] : Self.defaultGainDb
        return level > reference + gain + Self.marginDb
    }
}
