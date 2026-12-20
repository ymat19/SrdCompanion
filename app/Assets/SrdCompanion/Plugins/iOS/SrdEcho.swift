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
    // Item 36: ビルド 532 で、返答の声を AEC がほとんど減らさず、返答の再生中に渡した返答の声を認識してループした。そのため、AEC の
    // 出力は、アプリが実行中に測った「AEC だけを通したあと」の減衰が基準を満たす間だけ使う（useOutput）。満たさない間は、process が
    // 受けたバッファーをそのまま返し、passes を true にしない。減衰の測り方は updateOutputDecision に書いた。
    // 15 dB は、エコー（返答の再生中の入力の中央値 −51 dBFS）を、返答が鳴っていない間の雑音（−60 dBFS）より下げるのに 9 dB、
    // オーナーの声との差に余裕を持たせた値（item36-aec-design.md の 4-1）。
    private static let useOutputDb = 15.0
    // 中央値を取る返答中の 1 秒ごとの減衰の数（直近）と、判断を始める最小の数。ビルド 535〜575 の集計は 1 行が約 1 秒。
    private static let attenuationWindow = 30
    private static let attenuationMinimum = 10
    // 1 行（約 1 秒）のうち、参照信号に音があったフレームがこの数（約 0.5 秒）に満たない行は、減衰の測定にも遅れの測定にも使わない。
    private static let measuredReplyFrames = 31
    // インパルス応答のピークと平均（絶対値）の比がこの dB 以上のとき、ピークが鋭いとみなして遅れを合わせる。雑音だけの応答で
    // 比は 15 dB 前後（ガウス雑音の最大 4σ と平均 0.8σ の比）なので、それより上にする。
    private static let sharpPeakDb = 20.0
    // 遅れを合わせたあとに、フィルターの先頭からピークまでを置く長さ（item36-aec-design.md の 4-3 の 100 ms）と、
    // 合わせ直す最小の差（32 ms）、合わせた直後に適応し直すのを待つ行数、遅れとして足せる上限（1.5 秒）。
    private static let targetPeakSamples = 1600
    private static let realignThreshold = 512
    private static let settleLines = 4
    private static let maxExtraDelay = 24000
    // refQueue に 1 秒の間ずっと残っていた参照信号を、この長さに extraDelay を足した長さを残して破棄する。値は、ビルド 532 のレビュー（lanternfish）の計測で、
    // ジッター 0〜20 ms で減る量が落ちなかった 512 サンプル（32 ms）。
    private static let queueSlack = 512
    // 残留エコーと雑音の中央値を取る行数、refQueue の最小値を比べる窓の行数（30 秒）、遅れを C# に伝え直す最小の差（ミリ秒）。
    private static let residualWindow = 30
    private static let queueTrendLines = 30
    private static let delayReportThresholdMs = 20.0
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
    // 返答中の「AEC だけを通したあと」の減衰（dB）の、直近の 1 秒ごとの値。AEC の状態を新しく作ったら空にする。
    private var attenuations: [Double] = []
    private var useOutput = false
    // インパルス応答の読み取り先（GET_IMPULSE_RESPONSE_SIZE の長さ）。
    private var impulse: [Int32] = []
    // 参照信号とマイクのエコーの遅れを合わせるため、refQueue の先頭に足した 0 の長さ（サンプル）の合計。refLock で守る。
    // 参照信号を遅らせるほど、フィルター上のピークの位置は先頭に寄る（遅れ = 足した長さ + ピークの位置）。
    private var extraDelay = 0
    // ピークが同じ位置に続いた回数と、その位置。合わせた直後に待つ行数。
    private var stablePeaks = 0
    private var lastPeakSample = -1
    private var settling = 0
    // マイクの音声で、フレームに満たない端数。出力はフレーム 1 つ分（16 ms）遅れる（outFifo に 1 フレーム分の 0 を先に置く）。
    private var inFifo: [Int16] = []
    private var outFifo: [Int16] = []
    // obsAec の行に出す値を集める。
    private var stats = (frames: 0, inSquares: 0.0, outSquares: 0.0, filledSamples: 0, droppedSamples: 0,
                         replyFrames: 0, replyIn: 0.0, replyAec: 0.0, replyOut: 0.0, noiseFrames: 0, noiseIn: 0.0)
    // Item 36（4.4）。直近 residualWindow 行（約 1 秒ごと）の、返答が鳴っていない間の入力（雑音）、返答中の通す前、返答中の AEC だけを
    // 通したあとの dBFS。AEC が効いていないのか、雑音で測れないだけなのかを、obsAec の行で決めるために使う。
    private var noiseDbs: [Double] = []
    private var replyInDbs: [Double] = []
    private var replyAecDbs: [Double] = []
    // refQueue の長さ（足した遅れを除く）の、queueTrendLines 行ごとの最小値と、1 つ前の窓の最小値。時計のずれで増減するかを見る。
    private var queueWindowMin = Int.max
    private var queueWindowLines = 0
    private var previousQueueWindowMin: Int?
    private var queueTrend: Double?
    // 最後に C# に伝えた、エコーの遅れ（ミリ秒）。
    private var reportedDelayMs: Double?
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
        attenuations = []
        useOutput = false
        impulse = []
        stablePeaks = 0
        lastPeakSample = -1
        settling = 0
        minQueued = .max
        queuedWindow = 0
        noiseDbs = []
        replyInDbs = []
        replyAecDbs = []
        queueWindowMin = .max
        queueWindowLines = 0
        previousQueueWindowMin = nil
        queueTrend = nil
        reportedDelayMs = nil
        inFifo = []
        outFifo = [Int16](repeating: 0, count: Self.frame)
        let changed = updatePasses()
        let created = active && echo != nil && preprocess != nil
        let isActive = active
        stateLock.unlock()
        refLock.lock()
        refQueue = []
        extraDelay = 0
        refLock.unlock()
        report("aecInfo", isActive
            ? "AEC を新しく作った（\(reason)）: 作成 \(created)、フレーム \(Self.frame) サンプル、フィルター長 \(Self.tail) サンプル、適応の待ち \(Self.warmupSeconds) 秒、出力を使う基準 AEC だけの減衰の中央値 \(Self.seconds(Self.useOutputDb)) dB 以上"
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
        // オーディオスレッドが使うメモリーの上限として、フィルター長に遅れを合わせるために足した長さを加えた分を超えたら、
        // 古い方から破棄する。ずれへの対応は、process が行う。
        let cap = Self.tail + extraDelay
        if refQueue.count > cap {
            refQueue.removeFirst(refQueue.count - cap)
        }
        refLock.unlock()
    }

    // feed のスレッドから、16000Hz、1ch に変換した音声を通す。feed は、SrdSpeech の lock を持ったまま呼ぶ。そのため、ログの行と、
    // 渡してよいかが変わったことは返すだけにし、呼んだ側が lock の外で知らせる。AEC を通さない間（voice processing が有効、形式が違う）は、受けたバッファーを
    // そのまま返す。通すときは、新しく確保したバッファーに書く（タップのバッファーを書き換えない）。
    func process(_ buffer: AVAudioPCMBuffer) -> (buffer: AVAudioPCMBuffer, line: String?, passesChanged: Bool?, info: [String], delayMs: Double?) {
        let count = Int(buffer.frameLength)
        guard count > 0, buffer.format.sampleRate == Self.sampleRate, buffer.format.channelCount == 1 else { return (buffer, nil, nil, [], nil) }
        var input = [Int16](repeating: 0, count: count)
        if let ints = buffer.int16ChannelData?[0] {
            input = Array(UnsafeBufferPointer(start: ints, count: count))
        } else if let floats = buffer.floatChannelData?[0] {
            for i in 0..<count {
                input[i] = Int16(max(-32768, min(32767, floats[i] * 32768)))
            }
        } else {
            return (buffer, nil, nil, [], nil)
        }
        stateLock.lock()
        guard active, let echo, let preprocess else {
            stateLock.unlock()
            return (buffer, nil, nil, [], nil)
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
            if minQueued > Self.queueSlack + extraDelay, minQueued != .max {
                let drop = min(minQueued - Self.queueSlack - extraDelay, refQueue.count)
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
            if !replyFrame {
                stats.noiseFrames += 1
                for i in 0..<Self.frame {
                    stats.noiseIn += Double(mic[i]) * Double(mic[i])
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
        var info: [String] = []
        var delayMs: Double?
        if Double(stats.frames) >= Self.sampleRate {
            let inDb = 10 * log10(max(stats.inSquares / Double(stats.frames), 1) / (32768.0 * 32768.0))
            let outDb = 10 * log10(max(stats.outSquares / Double(stats.frames), 1) / (32768.0 * 32768.0))
            var reply = "参照信号に音があったフレーム 0 個"
            var replyAttenuation: Double?
            if stats.replyFrames > 0 {
                let n = Double(stats.replyFrames * Self.frame)
                let db = { (squares: Double) in 10 * log10(max(squares / n, 1) / (32768.0 * 32768.0)) }
                reply = "参照信号に音があったフレーム \(stats.replyFrames) 個で、通す前 \(Self.seconds(db(stats.replyIn))) dBFS、"
                    + "AEC だけを通したあと \(Self.seconds(db(stats.replyAec))) dBFS、前処理も通したあと \(Self.seconds(db(stats.replyOut))) dBFS"
                if stats.replyFrames >= Self.measuredReplyFrames {
                    replyAttenuation = db(stats.replyIn) - db(stats.replyAec)
                    replyInDbs.append(db(stats.replyIn))
                    replyAecDbs.append(db(stats.replyAec))
                }
            }
            if stats.noiseFrames >= Self.measuredReplyFrames {
                let n = Double(stats.noiseFrames * Self.frame)
                noiseDbs.append(10 * log10(max(stats.noiseIn / n, 1) / (32768.0 * 32768.0)))
            }
            Self.trim(&noiseDbs, to: Self.residualWindow)
            Self.trim(&replyInDbs, to: Self.residualWindow)
            Self.trim(&replyAecDbs, to: Self.residualWindow)
            let measured = stats.replyFrames >= Self.measuredReplyFrames
            let response = impulseResponsePeak(echo)
            var impulseText = "インパルス応答を読めない"
            if let response {
                impulseText = "インパルス応答のピーク \(Self.seconds(Double(response.sample) / Self.sampleRate * 1000)) ms、ピークと平均の比 \(Self.seconds(response.ratioDb)) dB"
                if measured, let note = alignDelay(response) {
                    info.append(note)
                }
                // 返答の声がマイクに届くまでの遅れ（フィルターのピークの位置 + 足した参照信号）。SpeechAnalyzerListener が、文が鳴り終わった
                // あとのエコーの残りを見る長さ（echoTailSeconds）に使う。ピークが鋭いときだけ伝える。
                if measured, response.ratioDb >= Self.sharpPeakDb {
                    refLock.lock()
                    let added = extraDelay
                    refLock.unlock()
                    let ms = Double(response.sample + added) / Self.sampleRate * 1000
                    if reportedDelayMs.map({ abs($0 - ms) >= Self.delayReportThresholdMs }) ?? true {
                        reportedDelayMs = ms
                        delayMs = ms
                    }
                }
            }
            if let replyAttenuation {
                attenuations.append(replyAttenuation)
                if attenuations.count > Self.attenuationWindow {
                    attenuations.removeFirst(attenuations.count - Self.attenuationWindow)
                }
            }
            if let note = updateOutputDecision() {
                info.append(note)
            }
            let median = Self.median(attenuations)
            refLock.lock()
            let extra = extraDelay
            refLock.unlock()
            // 足した遅れを除いた、ためている参照信号の長さの、30 秒ごとの最小値の変化（ミリ秒 / 分）。
            queueWindowMin = min(queueWindowMin, queued - extra)
            queueWindowLines += 1
            if queueWindowLines >= Self.queueTrendLines {
                if let previous = previousQueueWindowMin {
                    queueTrend = Double(queueWindowMin - previous) / Self.sampleRate * 1000 * (60.0 / Double(Self.queueTrendLines))
                }
                previousQueueWindowMin = queueWindowMin
                queueWindowMin = .max
                queueWindowLines = 0
            }
            var residual = "残留エコー なし（雑音 \(noiseDbs.count) 行、返答中 \(replyAecDbs.count) 行）"
            if let noise = Self.median(noiseDbs), let aec = Self.median(replyAecDbs), let micIn = Self.median(replyInDbs) {
                // エコーを完全に消しても雑音 N が残るので、測れる減衰の上限は 10·log10((E+N)/N)。E+N は返答中の通す前の電力。
                residual = "直近 \(replyAecDbs.count) 行の、返答が鳴っていない間の入力（雑音）の中央値 \(Self.seconds(noise)) dBFS（\(noiseDbs.count) 行）、"
                    + "返答中の通す前 \(Self.seconds(micIn)) dBFS、返答中の AEC だけを通したあと \(Self.seconds(aec)) dBFS、"
                    + "残留エコー（AEC だけを通したあとと雑音の差）\(Self.seconds(aec - noise)) dB、測れる減衰の上限 \(Self.seconds(micIn - noise)) dB"
            }
            let trend = queueTrend.map { "\(Self.seconds($0)) ms / 分（\(Self.queueTrendLines) 秒ごとの最小値の変化）" } ?? "なし（\(Self.queueTrendLines) 秒の窓が 2 つ必要）"
            line = "通す前の RMS \(Self.seconds(inDb)) dBFS、通したあとの RMS \(Self.seconds(outDb)) dBFS、\(reply)、参照信号に音があった秒数の合計 \(Self.seconds(referenceSeconds)) 秒、"
                + "ためている参照信号 \(Self.seconds(Double(queued) / Self.sampleRate * 1000)) ms、ずれで破棄した参照信号 \(Self.seconds(Double(stats.droppedSamples) / Self.sampleRate * 1000)) ms、"
                + "参照信号が足りず 0 で埋めた長さ \(Self.seconds(Double(stats.filledSamples) / Self.sampleRate * 1000)) ms、\(impulseText)、遅れを合わせるために足した参照信号 \(Self.seconds(Double(extra) / Self.sampleRate * 1000)) ms、"
                + "AEC だけの減衰 \(replyAttenuation.map { Self.seconds($0) } ?? "なし") dB、直近 \(attenuations.count) 秒の中央値 \(median.map { Self.seconds($0) } ?? "なし") dB、"
                + "出力を使う \(useOutput)、返答の再生中も SpeechAnalyzer に渡す \(passes)、\(residual)、ためている参照信号の最小値の変化 \(trend)"
            stats = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
        }
        let changed = updatePasses()
        let usesOutput = useOutput
        stateLock.unlock()
        guard usesOutput else { return (buffer, line, changed, info, delayMs) }
        guard let result = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength) else { return (buffer, line, changed, info, delayMs) }
        result.frameLength = buffer.frameLength
        if let ints = result.int16ChannelData?[0] {
            output.withUnsafeBufferPointer { ints.update(from: $0.baseAddress!, count: count) }
        } else if let floats = result.floatChannelData?[0] {
            for i in 0..<count {
                floats[i] = Float(output[i]) / 32768
            }
        }
        return (result, line, changed, info, delayMs)
    }

    // stateLock の中で呼ぶ。渡してよいかが変わったら、新しい値を返す。
    private func updatePasses() -> Bool? {
        let now = useOutput && active && echo != nil && referenceSeconds >= Self.warmupSeconds
        guard now != passes else { return nil }
        passes = now
        return now
    }

    // stateLock の中で呼ぶ。適応したフィルターのインパルス応答（SPEEX_ECHO_GET_IMPULSE_RESPONSE）から、絶対値が最大のタップの位置
    // （サンプル）と、最大値と平均（絶対値）の比を返す。自前の相互相関は書かず、SpeexDSP の既存の ctl を使う。
    private func impulseResponsePeak(_ echo: OpaquePointer) -> (sample: Int, ratioDb: Double)? {
        var size: Int32 = 0
        speex_echo_ctl(echo, SPEEX_ECHO_GET_IMPULSE_RESPONSE_SIZE, &size)
        guard size > 0 else { return nil }
        if impulse.count != Int(size) {
            impulse = [Int32](repeating: 0, count: Int(size))
        }
        impulse.withUnsafeMutableBufferPointer { ptr in
            _ = speex_echo_ctl(echo, SPEEX_ECHO_GET_IMPULSE_RESPONSE, ptr.baseAddress)
        }
        var peak = 0.0
        var peakIndex = 0
        var sum = 0.0
        for (i, tap) in impulse.enumerated() {
            let magnitude = Double(tap).magnitude
            sum += magnitude
            if magnitude > peak {
                peak = magnitude
                peakIndex = i
            }
        }
        let mean = sum / Double(impulse.count)
        guard peak > 0, mean > 0 else { return nil }
        return (peakIndex, 20 * log10(peak / mean))
    }

    // stateLock の中で呼ぶ。ピークが鋭く、3 回続けて同じ位置（32 ms 以内）にあるとき、ピークが先頭から 100 ms に来るように、参照信号を
    // refQueue の先頭に足した 0 の分だけ遅らせる（ピークが遠いとき）か、足した分を減らす（近いとき）。足した直後は、MDF が適応し
    // 直すので、settleLines 行の間は動かさない。遅れが揺れる場合は、ピークが同じ位置に続かないので動かさない。
    private func alignDelay(_ response: (sample: Int, ratioDb: Double)) -> String? {
        if settling > 0 {
            settling -= 1
            return nil
        }
        guard response.ratioDb >= Self.sharpPeakDb else {
            stablePeaks = 0
            lastPeakSample = -1
            return nil
        }
        if lastPeakSample >= 0, abs(response.sample - lastPeakSample) <= Self.realignThreshold / 2 {
            stablePeaks += 1
        } else {
            stablePeaks = 1
        }
        lastPeakSample = response.sample
        guard stablePeaks >= 3 else { return nil }
        let delta = response.sample - Self.targetPeakSamples
        refLock.lock()
        let before = extraDelay
        var after = before
        if delta > Self.realignThreshold {
            after = min(before + delta, Self.maxExtraDelay)
        } else if delta < -Self.realignThreshold {
            after = max(before + delta, 0)
        }
        if after > before {
            refQueue.insert(contentsOf: [Int16](repeating: 0, count: after - before), at: 0)
        }
        extraDelay = after
        refLock.unlock()
        guard after != before else { return nil }
        // 足した分と、破棄の基準が変わるので、1 秒の窓を数え直す。
        minQueued = .max
        queuedWindow = 0
        stablePeaks = 0
        lastPeakSample = -1
        settling = Self.settleLines
        return "参照信号の遅れを合わせた: インパルス応答のピーク \(Self.seconds(Double(response.sample) / Self.sampleRate * 1000)) ms、足した参照信号 \(Self.seconds(Double(before) / Self.sampleRate * 1000)) ms から \(Self.seconds(Double(after) / Self.sampleRate * 1000)) ms"
    }

    // stateLock の中で呼ぶ。返答中の「AEC だけを通したあと」の減衰の直近の中央値が useOutputDb 以上の間だけ、AEC の出力を使う。
    // 満たさない間は、ビルド 520 までと同じく、出力を使わず、返答の再生中も SpeechAnalyzer に渡さない。判断が変わったら、理由を返す。
    private func updateOutputDecision() -> String? {
        guard attenuations.count >= Self.attenuationMinimum, let median = Self.median(attenuations) else { return nil }
        let now = median >= Self.useOutputDb
        guard now != useOutput else { return nil }
        useOutput = now
        return "AEC の出力を\(now ? "使う" : "使わない"): 返答中の AEC だけの減衰の直近 \(attenuations.count) 秒の中央値 \(Self.seconds(median)) dB（基準 \(Self.seconds(Self.useOutputDb)) dB 以上）"
    }

    private static func trim(_ values: inout [Double], to count: Int) {
        if values.count > count {
            values.removeFirst(values.count - count)
        }
    }

    private static func median(_ values: [Double]) -> Double? {
        guard !values.isEmpty else { return nil }
        let sorted = values.sorted()
        let mid = sorted.count / 2
        return sorted.count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2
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
