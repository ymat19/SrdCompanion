import AVFoundation
import Foundation
// CSpeex の module.modulemap は、echo canceller と前処理のヘッダーを、サブモジュール speex.dsp に置いている。
import speex.dsp

// Item 36。返答の声を参照信号にしたエコーキャンセル（AEC）。SpeexDSP（Swift Package の sbooth/CSpeex 1.2.1）の echo canceller と
// 前処理を使う。参照信号は、Unity の AudioListener の OnAudioFilterRead が渡す最終のミックス（返答と試し聞き）である。
// マイクの音声は、SrdSpeech の feed が 16000Hz に変換したあとに、ここを通してから SpeechAnalyzer、VAD、SoundAnalysis に渡す。
// voice processing が有効な経路では、Apple の AEC がすでに効いているので通さない（二重にしない）。
// 再生と録音は別のスレッドなので、SpeexDSP の文書が同期しない場合の方法とする speex_echo_playback と speex_echo_capture を使う。
// SpeexDSP には排他制御が無いので、2 つの呼び出しは stateLock の中で行う。
final class SrdEcho: @unchecked Sendable {
    private static let sampleRate = 16000.0
    // SpeexDSP の文書（フレームは 10〜20 ms、フィルター長は 100〜500 ms）の範囲で、フレーム 16 ms、フィルター長は上限の 500 ms。
    // HDMI と ELF-MN1 のスピーカーを通る遅れが分からないので、フィルター長は上限にする。
    private static let frame = 256
    private static let tail = 8000
    // LiveKit Agents の aec_warmup_duration の既定値。参照信号に音があった秒数の合計がこれに達するまでは、適応していないとみなす。
    private static let warmupSeconds = 3.0
    private static let referenceFormat = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 16000, channels: 1, interleaved: true)!

    private let report: @Sendable (String, String) -> Void
    private let passesChanged: @Sendable (Bool) -> Void

    private let stateLock = NSLock()
    private var echo: OpaquePointer?
    private var preprocess: OpaquePointer?
    // voice processing が無効な経路か。SrdSpeech がエンジンを開始するたびに決める。
    private var active = false
    // 参照信号に音があった秒数の合計（返答と試し聞き）。AEC の状態を新しく作ったら 0 に戻す。
    private var referenceSeconds = 0.0
    private var passes = false
    // マイクの音声で、フレームに満たない端数。出力はフレーム 1 つ分（16 ms）遅れる（outFifo に 1 フレーム分の 0 を先に置く）。
    private var inFifo: [Int16] = []
    private var outFifo: [Int16] = []
    // 参照信号で、フレームに満たない端数。参照信号のスレッド（Unity のオーディオスレッド）だけが触る。
    private var refFifo: [Int16] = []
    private var refConverter: AVAudioConverter?
    private var refConverterRate = 0.0
    // obsAec の行に出す値を集める。
    private var stats = (frames: 0, inSquares: 0.0, outSquares: 0.0, playbackFrames: 0)

    init(report: @escaping @Sendable (String, String) -> Void, passesChanged: @escaping @Sendable (Bool) -> Void) {
        self.report = report
        self.passesChanged = passesChanged
    }

    // 返答の再生中も SpeechAnalyzer に音声を渡してよいか（AEC が有効で、適応したあと）。
    var passesReply: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return passes
    }

    // エンジンを開始するたびに、メインスレッドから呼ぶ。経路や形式が変わりうるので、AEC の状態を新しく作る。
    func restart(voiceProcessingEnabled: Bool, reason: String) {
        stateLock.lock()
        destroyStates()
        active = !voiceProcessingEnabled
        if active {
            echo = speex_echo_state_init(Int32(Self.frame), Int32(Self.tail))
            var rate = Int32(Self.sampleRate)
            speex_echo_ctl(echo, SPEEX_ECHO_SET_SAMPLING_RATE, &rate)
            preprocess = speex_preprocess_state_init(Int32(Self.frame), Int32(Self.sampleRate))
            if let echo {
                speex_preprocess_ctl(preprocess, SPEEX_PREPROCESS_SET_ECHO_STATE, UnsafeMutableRawPointer(echo))
            }
        }
        referenceSeconds = 0
        inFifo = []
        outFifo = [Int16](repeating: 0, count: Self.frame)
        let changed = updatePasses()
        let created = active && echo != nil && preprocess != nil
        stateLock.unlock()
        report("aecInfo", active
            ? "AEC を新しく作った（\(reason)）: 作成 \(created)、フレーム \(Self.frame) サンプル、フィルター長 \(Self.tail) サンプル、適応の待ち \(Self.warmupSeconds) 秒"
            : "voice processing が有効なので、AEC を通さない（\(reason)）")
        if let changed {
            passesChanged(changed)
        }
    }

    // Unity のオーディオスレッドから、鳴らした音声（インターリーブの float）を受ける。
    func pushReference(_ data: UnsafePointer<Float>, count: Int, channels: Int, sampleRate: Double) {
        guard count > 0, channels > 0, sampleRate > 0 else { return }
        let frames = count / channels
        guard let mono = AVAudioPCMBuffer(pcmFormat: AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 1)!, frameCapacity: AVAudioFrameCount(frames)) else { return }
        mono.frameLength = AVAudioFrameCount(frames)
        let out = mono.floatChannelData![0]
        for i in 0..<frames {
            var sum: Float = 0
            for c in 0..<channels {
                sum += data[i * channels + c]
            }
            out[i] = sum / Float(channels)
        }
        if refConverter == nil || refConverterRate != sampleRate {
            refConverter = AVAudioConverter(from: mono.format, to: Self.referenceFormat)
            refConverterRate = sampleRate
        }
        guard let refConverter else { return }
        let capacity = AVAudioFrameCount(Double(frames) * Self.sampleRate / sampleRate) + 32
        guard let converted = AVAudioPCMBuffer(pcmFormat: Self.referenceFormat, frameCapacity: capacity) else { return }
        var given = false
        _ = refConverter.convert(to: converted, error: nil) { _, status in
            if given {
                status.pointee = .noDataNow
                return nil
            }
            given = true
            status.pointee = .haveData
            return mono
        }
        guard let ints = converted.int16ChannelData?[0] else { return }
        refFifo.append(contentsOf: UnsafeBufferPointer(start: ints, count: Int(converted.frameLength)))
        var playback: [[Int16]] = []
        while refFifo.count >= Self.frame {
            playback.append(Array(refFifo.prefix(Self.frame)))
            refFifo.removeFirst(Self.frame)
        }
        guard !playback.isEmpty else { return }
        stateLock.lock()
        var changed: Bool?
        if active, let echo {
            for frame in playback {
                frame.withUnsafeBufferPointer { speex_echo_playback(echo, $0.baseAddress) }
                stats.playbackFrames += 1
                if frame.contains(where: { $0 != 0 }) {
                    referenceSeconds += Double(Self.frame) / Self.sampleRate
                }
            }
            changed = updatePasses()
        }
        stateLock.unlock()
        if let changed {
            passesChanged(changed)
        }
    }

    // feed のスレッドから、16000Hz、1ch に変換した音声を通す。AEC を通さない間（voice processing が有効、形式が違う）は、
    // 受けたバッファーをそのまま返す。通すときは、新しく確保したバッファーに書く（タップのバッファーを書き換えない）。
    func process(_ buffer: AVAudioPCMBuffer) -> AVAudioPCMBuffer {
        let count = Int(buffer.frameLength)
        guard count > 0, buffer.format.sampleRate == Self.sampleRate, buffer.format.channelCount == 1 else { return buffer }
        var input = [Int16](repeating: 0, count: count)
        if let ints = buffer.int16ChannelData?[0] {
            input = Array(UnsafeBufferPointer(start: ints, count: count))
        } else if let floats = buffer.floatChannelData?[0] {
            for i in 0..<count {
                input[i] = Int16(max(-32768, min(32767, floats[i] * 32768)))
            }
        } else {
            return buffer
        }
        stateLock.lock()
        guard active, let echo, let preprocess else {
            stateLock.unlock()
            return buffer
        }
        inFifo.append(contentsOf: input)
        var out = [Int16](repeating: 0, count: Self.frame)
        while inFifo.count >= Self.frame {
            let frame = Array(inFifo.prefix(Self.frame))
            inFifo.removeFirst(Self.frame)
            frame.withUnsafeBufferPointer { inPtr in
                out.withUnsafeMutableBufferPointer { outPtr in
                    speex_echo_capture(echo, inPtr.baseAddress, outPtr.baseAddress)
                    _ = speex_preprocess_run(preprocess, outPtr.baseAddress)
                }
            }
            outFifo.append(contentsOf: out)
        }
        // outFifo には先に 1 フレーム分の 0 を置いているので、足りなくなることは無い。足りない場合は 0 で埋める（範囲外を読まない）。
        if outFifo.count < count {
            outFifo.append(contentsOf: [Int16](repeating: 0, count: count - outFifo.count))
        }
        let output = Array(outFifo.prefix(count))
        outFifo.removeFirst(count)
        for i in 0..<count {
            stats.inSquares += Double(input[i]) * Double(input[i])
            stats.outSquares += Double(output[i]) * Double(output[i])
        }
        stats.frames += count
        var line: String?
        if Double(stats.frames) >= Self.sampleRate {
            let inDb = 10 * log10(max(stats.inSquares / Double(stats.frames), 1) / (32768.0 * 32768.0))
            let outDb = 10 * log10(max(stats.outSquares / Double(stats.frames), 1) / (32768.0 * 32768.0))
            line = "通す前の RMS \(Self.seconds(inDb)) dBFS、通したあとの RMS \(Self.seconds(outDb)) dBFS、参照信号に音があった秒数の合計 \(Self.seconds(referenceSeconds)) 秒、"
                + "参照信号のフレーム \(stats.playbackFrames) 個、返答の再生中も SpeechAnalyzer に渡す \(passes)"
            stats = (0, 0, 0, 0)
        }
        stateLock.unlock()
        if let line {
            report("obsAec", line)
        }
        guard let result = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength) else { return buffer }
        result.frameLength = buffer.frameLength
        if let ints = result.int16ChannelData?[0] {
            output.withUnsafeBufferPointer { ints.update(from: $0.baseAddress!, count: count) }
        } else if let floats = result.floatChannelData?[0] {
            for i in 0..<count {
                floats[i] = Float(output[i]) / 32768
            }
        }
        return result
    }

    // stateLock の中で呼ぶ。渡してよいかが変わったら、新しい値を返す。
    private func updatePasses() -> Bool? {
        let now = active && echo != nil && referenceSeconds >= Self.warmupSeconds
        guard now != passes else { return nil }
        passes = now
        return now
    }

    // stateLock の中で呼ぶ。
    private func destroyStates() {
        if let preprocess {
            speex_preprocess_state_destroy(preprocess)
        }
        if let echo {
            speex_echo_state_destroy(echo)
        }
        preprocess = nil
        echo = nil
    }

    private static func seconds(_ value: Double) -> String {
        String(format: "%.2f", value)
    }
}
