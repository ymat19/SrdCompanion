import AVFoundation
import Foundation

// 受け取った音声のかたまりの、機器の時刻（Item 92）。
struct InputTime {
    var sampleTime = 0.0
    var hostSeconds = 0.0
    // 取れないときは 0。
    var rateScalar = 0.0
    // かたまりの中で、入力のコールバックが始まった位置。AVAudioEngine のタップでは分からないので、空。
    var callbackStarts: [Int] = []
    var maxCallbackInterval = 0.0
    var callbackSeconds = 0.0
}

// マイクが 0 のサンプルだけを返す原因が、iPadOS と ELF-MN1 のどちらにあるかを比べるためのログ（Item 92）。音があるときと 0 のときの
// 両方で、同じ値を出す。音声の波形は出さない。
final class SrdInputObserver: @unchecked Sendable {
    private static let windowSeconds = 60.0
    private static let shortestWindowSeconds = 5.0
    // 音があるときの行は、入力を開いてから 1 回と、そのあとはこの回数に 1 回だけ出す。
    private static let soundWindowsPerLine = 10
    private static let jumpLineIntervalSeconds = 10.0
    // これより長く 0 が続いたら、0 に変わったとみなす。
    private static let zeroConfirmSeconds = 1.0
    private static let levelSteps = 5

    private struct Window {
        let zero: Bool
        let sampleTime: Double
        let hostSeconds: Double
        var lastSampleTime: Double
        var lastHostSeconds: Double
        var rateScalar: Double
    }

    private struct Edge {
        let position: Int
        let sampleTime: Double
        let place: String
        let levels: String
    }

    private let lock = NSLock()
    private var sampleRate = 0.0
    private var method = ""
    private var position = 0
    private var expectedSampleTime: Double?
    private var window: Window?
    private var soundWindows = 0
    private var edge: Edge?
    private var zeroFrames = 0
    private var zeroReported = false
    private var jumps = 0
    private var jumpFrames = 0.0
    private var longestInterval = 0.0
    private var jumpLineAt = 0.0

    // 入力を開いたときに呼ぶ。
    func restart(method: String, sampleRate: Double) -> [String] {
        lock.lock()
        defer { lock.unlock() }
        let line = closeWindow()
        self.method = method
        self.sampleRate = sampleRate
        position = 0
        expectedSampleTime = nil
        soundWindows = 0
        edge = nil
        zeroFrames = 0
        zeroReported = false
        return line.map { [$0] } ?? []
    }

    func add(_ buffer: AVAudioPCMBuffer, _ time: InputTime?) -> [String] {
        guard let samples = buffer.floatChannelData?[0], buffer.frameLength > 0 else { return [] }
        let count = Int(buffer.frameLength)
        lock.lock()
        defer { lock.unlock() }
        guard sampleRate > 0 else { return [] }
        var lines: [String] = []
        var last = count - 1
        while last >= 0, samples[last] == 0 { last -= 1 }
        let zero = last < 0
        if let time {
            lines += noteTime(time, count: count, zero: zero)
        }
        if zero {
            zeroFrames += count
            if !zeroReported, let edge, Double(zeroFrames) >= sampleRate * Self.zeroConfirmSeconds {
                zeroReported = true
                lines.append("音から 0 に変わった位置: 入力を開いてから \(edge.position) サンプル目（機器の時刻 \(Int(edge.sampleTime))）、\(edge.place)、直前の 1 ms ごとの peak [\(edge.levels)] dB、方式 \(method)、\(Int(sampleRate)) Hz")
            }
        } else {
            if zeroReported {
                var first = 0
                while samples[first] == 0 { first += 1 }
                lines.append("0 から音に変わった位置: 入力を開いてから \(position + first) サンプル目、\(Self.place(first, time, count))、0 は \(String(format: "%.1f", Double(zeroFrames + first) / sampleRate)) 秒続いた")
            }
            zeroReported = false
            zeroFrames = count - 1 - last
            edge = Edge(position: position + last + 1, sampleTime: (time?.sampleTime ?? 0) + Double(last + 1), place: Self.place(last + 1, time, count), levels: levels(samples, end: last + 1))
        }
        position += count
        return lines
    }

    private static func place(_ index: Int, _ time: InputTime?, _ count: Int) -> String {
        guard let starts = time?.callbackStarts, !starts.isEmpty else { return "タップのバッファーの先頭から \(index)/\(count)" }
        if index >= count { return "入力のコールバックの区切り" }
        let start = starts.last { $0 <= index } ?? 0
        return index == start ? "入力のコールバックの区切り" : "入力のコールバックの先頭から \(index - start)"
    }

    private func levels(_ samples: UnsafePointer<Float>, end: Int) -> String {
        let step = max(1, Int(sampleRate / 1000))
        return (0..<Self.levelSteps).reversed().compactMap { back -> String? in
            let to = end - back * step
            guard to - step >= 0 else { return nil }
            var peak: Float = 0
            for i in (to - step)..<to { peak = max(peak, abs(samples[i])) }
            return peak > 0 ? "\(Int(20 * log10(peak)))" : "0"
        }.joined(separator: " ")
    }

    private func noteTime(_ time: InputTime, count: Int, zero: Bool) -> [String] {
        var lines: [String] = []
        var jumped = false
        if let expected = expectedSampleTime, abs(time.sampleTime - expected) >= 1 {
            jumped = true
            jumps += 1
            jumpFrames += time.sampleTime - expected
        }
        expectedSampleTime = time.sampleTime + Double(count)
        if time.callbackSeconds > 0, time.maxCallbackInterval > max(0.05, time.callbackSeconds * 3) {
            longestInterval = max(longestInterval, time.maxCallbackInterval)
        }
        if jumps > 0 || longestInterval > 0, time.hostSeconds - jumpLineAt >= Self.jumpLineIntervalSeconds {
            jumpLineAt = time.hostSeconds
            lines.append("入力の時刻の飛び: \(jumps) 回（計 \(Int(jumpFrames)) サンプル）、コールバックの最長の間隔 \(Int(longestInterval * 1000)) ms、\(zero ? "0 のサンプル" : "音あり")、方式 \(method)")
            jumps = 0
            jumpFrames = 0
            longestInterval = 0
        }
        // 飛びを含む区間からは、サンプルレートを計算しない。
        if jumped || window.map({ $0.zero != zero }) ?? true {
            if let line = closeWindow(droppingSoundLines: false) { lines.append(line) }
            window = Window(zero: zero, sampleTime: time.sampleTime, hostSeconds: time.hostSeconds, lastSampleTime: time.sampleTime, lastHostSeconds: time.hostSeconds, rateScalar: time.rateScalar)
            return lines
        }
        window?.lastSampleTime = time.sampleTime
        window?.lastHostSeconds = time.hostSeconds
        window?.rateScalar = time.rateScalar
        if let window, window.lastHostSeconds - window.hostSeconds >= Self.windowSeconds, let line = closeWindow(droppingSoundLines: true) {
            lines.append(line)
        }
        return lines
    }

    private func closeWindow(droppingSoundLines: Bool = false) -> String? {
        guard let window else { return nil }
        self.window = nil
        let seconds = window.lastHostSeconds - window.hostSeconds
        guard seconds >= Self.shortestWindowSeconds else { return nil }
        if !window.zero, droppingSoundLines {
            soundWindows += 1
            guard soundWindows % Self.soundWindowsPerLine == 1 else { return nil }
        }
        let rate = (window.lastSampleTime - window.sampleTime) / seconds
        return "実際のサンプルレート: \(String(format: "%.3f", rate)) Hz（設定 \(Int(sampleRate)) Hz、差 \(String(format: "%.1f", (rate / sampleRate - 1) * 1_000_000)) ppm、mRateScalar \(String(format: "%.7f", window.rateScalar))、\(String(format: "%.0f", seconds)) 秒間）、\(window.zero ? "0 のサンプル" : "音あり")、方式 \(method)"
    }
}
