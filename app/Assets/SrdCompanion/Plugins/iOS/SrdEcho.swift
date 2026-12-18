import AVFoundation
import Foundation
// CSpeex の module.modulemap は、echo canceller と前処理のヘッダーを、サブモジュール speex.dsp に置いている。
import speex.dsp

// Item 36。返答の声を参照信号にしたエコーキャンセル（AEC）。SpeexDSP（Swift Package の sbooth/CSpeex 1.2.1）の echo canceller と
// 前処理を使う。参照信号は、Unity の AudioListener の OnAudioFilterRead が渡す最終のミックス（返答と試し聞き）である。
// マイクの音声は、SrdSpeech の feed が 16000Hz に変換したあとに、ここを通してから SpeechAnalyzer、VAD、SoundAnalysis に渡す。
// voice processing が有効な経路では、Apple の AEC がすでに効いているので通さない（二重にしない）。
// speex_echo_playback と speex_echo_capture を使わないのは、SpeexDSP が参照信号を 3 フレーム（48 ms）までしか保持しないためである。
// feed はマイクを約 93 ms ごとに約 5.8 フレームまとめて渡すので、その呼び方では後半のフレームが AEC を通らない（ビルド 528 の
// レビューの計測で 1 dB 前後）。参照信号は refQueue にため、マイクの 1 フレームごとに 1 フレームを取り出して、speex_echo.h が
// 参照信号とマイクのフレームをそろえられる場合の関数とする speex_echo_cancellation に渡す。SpeexDSP の speex_buffer は CSpeex の
// module.modulemap に入っておらず Swift から使えないので、refQueue は Swift の配列で持つ。
final class SrdEcho: @unchecked Sendable {
    private static let sampleRate = 16000.0
    // SpeexDSP の文書（フレームは 10〜20 ms、フィルター長は 100〜500 ms）の範囲で、フレーム 16 ms、フィルター長は上限の 500 ms。
    // HDMI と ELF-MN1 のスピーカーを通る遅れが分からないので、フィルター長は上限にする。
    private static let frame = 256
    private static let tail = 8000
    // 値は LiveKit Agents の既定値（agent_session.py の _DEFAULT_AEC_WARMUP_DURATION）。LiveKit は最初に話し始めてから 1 回だけ
    // 数えるが、このアプリは、参照信号に音があった秒数の合計で数え、AEC の状態を新しく作るたびに 0 に戻す（数え方は自前）。
    private static let warmupSeconds = 3.0
    // Item 36: ビルド 532 で、返答の声を AEC がほとんど減らさず、返答の再生中に渡した返答の声を認識してループした。そのため、実機で
    // 減らす量を確認するまでは、AEC の出力を使わない（観測だけ）。false の間は、process は受けたバッファーをそのまま返し、passes を
    // true にしない。ログ（obsAec）には、参照信号に音があったフレームで、通す前、AEC だけを通したあと、前処理も通したあとの RMS を出す。
    private static let useOutput = false
    // refQueue に 1 秒の間ずっと残っていた参照信号を、この長さを残して破棄する。値は、ビルド 532 のレビュー（lanternfish）の計測で、
    // ジッター 0〜20 ms で減る量が落ちなかった 512 サンプル（32 ms）。
    private static let queueSlack = 512
    private static let referenceFormat = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 16000, channels: 1, interleaved: true)!

    private let report: @Sendable (String, String) -> Void

    // MDF の計算と状態は stateLock で守る。process（feed のスレッド）と restart（メインスレッド）が取る。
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
    // obsAec の行に出す値を集める。
    private var stats = (frames: 0, inSquares: 0.0, outSquares: 0.0, filledSamples: 0, droppedSamples: 0,
                         replyFrames: 0, replyIn: 0.0, replyAec: 0.0, replyOut: 0.0)
    // refQueue に残った長さの、約 1 秒の間の最小値。stateLock で守る。
    private var minQueued = Int.max
    private var queuedWindow = 0

    // 参照信号の FIFO は refLock で守る。pushReference（Unity のオーディオスレッド）が足し、process が 1 フレームずつ取り出す。
    // オーディオスレッドは、MDF の計算を待たないよう、refLock だけを短く取る。
    private let refLock = NSLock()
    private var refQueue: [Int16] = []
    // 以下は Unity のオーディオスレッドだけが触る。サンプルレートが変わるまで、同じものを使う。
    private var refConverter: AVAudioConverter?
    private var refMono: AVAudioPCMBuffer?
    private var refConverted: AVAudioPCMBuffer?

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
    }

    // 返答の再生中も SpeechAnalyzer に音声を渡してよいか（AEC が有効で、適応したあと）。
    var passesReply: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return passes
    }

    // エンジンを開始するたびに、メインスレッドから呼ぶ。経路や形式が変わりうるので、AEC の状態を新しく作る。
    // 渡してよいかが変わったら、新しい値を返す。
    func restart(voiceProcessingEnabled: Bool, reason: String) -> Bool? {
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
        minQueued = .max
        queuedWindow = 0
        inFifo = []
        outFifo = [Int16](repeating: 0, count: Self.frame)
        let changed = updatePasses()
        let created = active && echo != nil && preprocess != nil
        let isActive = active
        stateLock.unlock()
        refLock.lock()
        refQueue = []
        refLock.unlock()
        report("aecInfo", isActive
            ? "AEC を新しく作った（\(reason)）: 作成 \(created)、フレーム \(Self.frame) サンプル、フィルター長 \(Self.tail) サンプル、適応の待ち \(Self.warmupSeconds) 秒"
            : "voice processing が有効なので、AEC を通さない（\(reason)）")
        return changed
    }

    // Unity のオーディオスレッドから、鳴らした音声（インターリーブの float）を受ける。1ch の 16000Hz、Int16 に変換して refQueue に足す。
    func pushReference(_ data: UnsafePointer<Float>, count: Int, channels: Int, sampleRate: Double) {
        guard count > 0, channels > 0, sampleRate > 0 else { return }
        let frames = count / channels
        if refConverter == nil || refMono?.format.sampleRate != sampleRate || (refMono?.frameCapacity ?? 0) < AVAudioFrameCount(frames) {
            guard let monoFormat = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 1),
                  let mono = AVAudioPCMBuffer(pcmFormat: monoFormat, frameCapacity: AVAudioFrameCount(frames)),
                  let converted = AVAudioPCMBuffer(pcmFormat: Self.referenceFormat, frameCapacity: AVAudioFrameCount(Double(frames) * Self.sampleRate / sampleRate) + 32)
            else { return }
            refConverter = AVAudioConverter(from: monoFormat, to: Self.referenceFormat)
            refMono = mono
            refConverted = converted
        }
        guard let refConverter, let mono = refMono, let converted = refConverted else { return }
        mono.frameLength = AVAudioFrameCount(frames)
        let out = mono.floatChannelData![0]
        for i in 0..<frames {
            var sum: Float = 0
            for c in 0..<channels {
                sum += data[i * channels + c]
            }
            out[i] = sum / Float(channels)
        }
        converted.frameLength = 0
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
        guard let ints = converted.int16ChannelData?[0], converted.frameLength > 0 else { return }
        refLock.lock()
        refQueue.append(contentsOf: UnsafeBufferPointer(start: ints, count: Int(converted.frameLength)))
        // オーディオスレッドが使うメモリーの上限として、フィルター長を超えた分を古い方から破棄する。ずれへの対応は、process が行う。
        if refQueue.count > Self.tail {
            refQueue.removeFirst(refQueue.count - Self.tail)
        }
        refLock.unlock()
    }

    // feed のスレッドから、16000Hz、1ch に変換した音声を通す。feed は、SrdSpeech の lock を持ったまま呼ぶ。そのため、ログの行と、
    // 渡してよいかが変わったことは返すだけにし、呼んだ側が lock の外で知らせる。AEC を通さない間（voice processing が有効、形式が違う）は、受けたバッファーを
    // そのまま返す。通すときは、新しく確保したバッファーに書く（タップのバッファーを書き換えない）。
    func process(_ buffer: AVAudioPCMBuffer) -> (buffer: AVAudioPCMBuffer, line: String?, passesChanged: Bool?) {
        let count = Int(buffer.frameLength)
        guard count > 0, buffer.format.sampleRate == Self.sampleRate, buffer.format.channelCount == 1 else { return (buffer, nil, nil) }
        var input = [Int16](repeating: 0, count: count)
        if let ints = buffer.int16ChannelData?[0] {
            input = Array(UnsafeBufferPointer(start: ints, count: count))
        } else if let floats = buffer.floatChannelData?[0] {
            for i in 0..<count {
                input[i] = Int16(max(-32768, min(32767, floats[i] * 32768)))
            }
        } else {
            return (buffer, nil, nil)
        }
        stateLock.lock()
        guard active, let echo, let preprocess else {
            stateLock.unlock()
            return (buffer, nil, nil)
        }
        inFifo.append(contentsOf: input)
        // マイクのフレームの数だけ、参照信号を先に取り出す。足りなければ 0 で埋める。
        let needed = (inFifo.count / Self.frame) * Self.frame
        refLock.lock()
        let take = min(needed, refQueue.count)
        var refs = Array(refQueue.prefix(take))
        refQueue.removeFirst(take)
        // 1 秒の間ずっと残っていた分は、ジッターではなく、開始時のずれか時計のずれである。残すと、組になる参照信号がエコーの元より
        // 古くなり、AEC が効かない（ビルド 532 では、常に 350〜400 ms 残っていた）。最小値で見るのは、ジッターで一時的に伸びた分を
        // 破棄しないためである（ビルド 532 のレビューの計測）。
        minQueued = min(minQueued, refQueue.count)
        queuedWindow += needed
        if queuedWindow >= Int(Self.sampleRate) {
            if minQueued > Self.queueSlack, minQueued != .max {
                let drop = min(minQueued - Self.queueSlack, refQueue.count)
                refQueue.removeFirst(drop)
                stats.droppedSamples += drop
            }
            minQueued = .max
            queuedWindow = 0
        }
        let queued = refQueue.count
        refLock.unlock()
        stats.filledSamples += needed - take
        refs.append(contentsOf: [Int16](repeating: 0, count: needed - take))
        var out = [Int16](repeating: 0, count: Self.frame)
        var offset = 0
        while inFifo.count >= Self.frame {
            let mic = Array(inFifo.prefix(Self.frame))
            inFifo.removeFirst(Self.frame)
            let ref = Array(refs[offset..<offset + Self.frame])
            offset += Self.frame
            let replyFrame = ref.contains(where: { $0 != 0 })
            if replyFrame {
                referenceSeconds += Double(Self.frame) / Self.sampleRate
            }
            var aecOnly = [Int16](repeating: 0, count: Self.frame)
            mic.withUnsafeBufferPointer { micPtr in
                ref.withUnsafeBufferPointer { refPtr in
                    out.withUnsafeMutableBufferPointer { outPtr in
                        speex_echo_cancellation(echo, micPtr.baseAddress, refPtr.baseAddress, outPtr.baseAddress)
                        aecOnly = Array(outPtr)
                        _ = speex_preprocess_run(preprocess, outPtr.baseAddress)
                    }
                }
            }
            if replyFrame {
                stats.replyFrames += 1
                for i in 0..<Self.frame {
                    stats.replyIn += Double(mic[i]) * Double(mic[i])
                    stats.replyAec += Double(aecOnly[i]) * Double(aecOnly[i])
                    stats.replyOut += Double(out[i]) * Double(out[i])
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
            var reply = "参照信号に音があったフレーム 0 個"
            if stats.replyFrames > 0 {
                let n = Double(stats.replyFrames * Self.frame)
                let db = { (squares: Double) in 10 * log10(max(squares / n, 1) / (32768.0 * 32768.0)) }
                reply = "参照信号に音があったフレーム \(stats.replyFrames) 個で、通す前 \(Self.seconds(db(stats.replyIn))) dBFS、"
                    + "AEC だけを通したあと \(Self.seconds(db(stats.replyAec))) dBFS、前処理も通したあと \(Self.seconds(db(stats.replyOut))) dBFS"
            }
            line = "通す前の RMS \(Self.seconds(inDb)) dBFS、通したあとの RMS \(Self.seconds(outDb)) dBFS、\(reply)、参照信号に音があった秒数の合計 \(Self.seconds(referenceSeconds)) 秒、"
                + "ためている参照信号 \(Self.seconds(Double(queued) / Self.sampleRate * 1000)) ms、ずれで破棄した参照信号 \(Self.seconds(Double(stats.droppedSamples) / Self.sampleRate * 1000)) ms、"
                + "参照信号が足りず 0 で埋めた長さ \(Self.seconds(Double(stats.filledSamples) / Self.sampleRate * 1000)) ms、出力を使う \(Self.useOutput)、返答の再生中も SpeechAnalyzer に渡す \(passes)"
            stats = (0, 0, 0, 0, 0, 0, 0, 0, 0)
        }
        let changed = updatePasses()
        stateLock.unlock()
        guard Self.useOutput else { return (buffer, line, changed) }
        guard let result = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength) else { return (buffer, line, changed) }
        result.frameLength = buffer.frameLength
        if let ints = result.int16ChannelData?[0] {
            output.withUnsafeBufferPointer { ints.update(from: $0.baseAddress!, count: count) }
        } else if let floats = result.floatChannelData?[0] {
            for i in 0..<count {
                floats[i] = Float(output[i]) / 32768
            }
        }
        return (result, line, changed)
    }

    // stateLock の中で呼ぶ。渡してよいかが変わったら、新しい値を返す。
    private func updatePasses() -> Bool? {
        let now = Self.useOutput && active && echo != nil && referenceSeconds >= Self.warmupSeconds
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
