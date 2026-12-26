import Accelerate
import AVFoundation
import Foundation

// Item 36。返答の声を参照信号にしたエコーキャンセル（AEC）。WebRTC の AEC3（freedesktop の webrtc-audio-processing v2.1）を、
// SrdApm.mm（C の関数）の経由で呼ぶ。SpeexDSP の MDF は、ELF-MN1 の経路でエコーをほとんど減らさなかった（docs/architecture.md の
// 「エコーキャンセル」）。参照信号は、Unity の AudioListener の OnAudioFilterRead が渡す最終のミックス（返答、試し聞き、一言、音楽、環境音）である。
// 減衰と適応の秒数は、声（返答、試し聞き、一言）が鳴っている間だけで、雑音は、声が鳴っていない間だけで測る。音楽を流し続けると、
// 参照信号にはずっと音があり、参照信号の有無で分けると、雑音を測れず、音楽の小さいエコーの減衰が混ざるため。
// マイクの音声は、SrdSpeech の feed が 16000Hz に変換したあとに、ここを通してから SpeechAnalyzer、VAD、SoundAnalysis に渡す。
// voice processing が有効な経路では、Apple の AEC がすでに効いているので通さない（二重にしない）。
// 参照信号を pushReference から ProcessReverseStream に直接渡さず、refQueue にためて、マイクの 10 ms ごとに同じ長さを取り出して
// 渡す。feed はマイクを約 93 ms ごとにまとめて渡すので、直接渡すと、ProcessStream を続けて呼ぶ間は参照信号の位置が動かず、
// 位置とエコーの遅れの差が 93 ms の周期で揺れる（AEC3 の適応フィルターは約 52 ms）。遅れは AEC3 が推定する。
// Swift から C++ を直接呼ばないのは、UnityFramework の Swift 全体に C++ interop を有効にしないためである。
@_silgen_name("SrdApm_Create") private func srdApmCreate() -> OpaquePointer?
@_silgen_name("SrdApm_Destroy") private func srdApmDestroy(_ apm: OpaquePointer?)
@_silgen_name("SrdApm_Render") private func srdApmRender(_ apm: OpaquePointer?, _ frame: UnsafePointer<Int16>) -> Int32
@_silgen_name("SrdApm_Capture") private func srdApmCapture(_ apm: OpaquePointer?, _ input: UnsafePointer<Int16>, _ output: UnsafeMutablePointer<Int16>) -> Int32
@_silgen_name("SrdApm_Stats") private func srdApmStats(_ apm: OpaquePointer?, _ out: UnsafeMutablePointer<Double>)
// 次に SrdSpeech_PushReference で渡す音声のうち、声（返答、試し聞き、一言）だけの音。長さとチャンネル数は同じ。同じオーディオスレッドから、
// その直前に呼ぶ。
@_cdecl("SrdEcho_SetVoice")
public func SrdEcho_SetVoice(_ data: UnsafePointer<Float>, _ count: Int32) {
    SrdSpeech.shared.echo.setVoice(data, count: Int(count))
}

@_silgen_name("SrdEchoJudge_Create") private func srdEchoJudgeCreate() -> OpaquePointer
@_silgen_name("SrdEchoJudge_Destroy") private func srdEchoJudgeDestroy(_ judge: OpaquePointer)
@_silgen_name("SrdEchoJudge_Push") private func srdEchoJudgePush(_ judge: OpaquePointer, _ reference: UnsafePointer<Int16>, _ input: UnsafePointer<Int16>, _ voice: Int32)
@_silgen_name("SrdEchoJudge_Begin") private func srdEchoJudgeBegin(_ judge: OpaquePointer)
@_silgen_name("SrdEchoJudge_Evaluate") private func srdEchoJudgeEvaluate(_ judge: OpaquePointer, _ out: UnsafeMutablePointer<Double>) -> Int32

final class SrdEcho: @unchecked Sendable {
    private static let sampleRate = 16000.0
    // AudioProcessing が 1 回で受ける長さ（10 ms）。
    private static let frame = 160
    // 値は LiveKit Agents の既定値（agent_session.py の _DEFAULT_AEC_WARMUP_DURATION）。LiveKit は最初に話し始めてから 1 回だけ
    // 数えるが、このアプリは、参照信号に音があった秒数の合計で数え、AEC の状態を新しく作るたびに 0 に戻す（数え方は自前）。
    private static let warmupSeconds = 3.0
    // Item 36: ビルド 532 で、返答の声を AEC がほとんど減らさず、返答の再生中に渡した返答の声を認識してループした。そのため、AEC の
    // 出力は、アプリが実行中に測った「エコーの成分の減衰」が基準を満たす間だけ使う（useOutput）。満たさない間は、process が
    // 受けたバッファーをそのまま返し、passes を true にしない。減衰の測り方は measureAttenuation に書いた。
    private static let useOutputDb = 15.0
    // 中央値を取る返答中の 1 秒ごとの減衰の数（直近）と、判断を始める最小の数。
    private static let attenuationWindow = 30
    private static let attenuationMinimum = 10
    // 1 行（約 1 秒）のうち、参照信号に音があったフレームがこの数（約 0.5 秒）に満たない行は、減衰の測定に使わない。
    private static let measuredReplyFrames = 50
    // 雑音と返答中の入力の中央値を取る行数（約 30 秒）、refQueue の最小値を比べる窓の行数（30 秒）、遅れを C# に伝え直す最小の差（ミリ秒）。
    private static let residualWindow = 30
    private static let queueTrendLines = 30
    private static let delayReportThresholdMs = 20.0
    // 返答が終わってからこのフレーム数（0.5 秒）の間は、エコーの残りがあるので雑音に数えない。入力が雑音よりこの dB 以上大きい行だけを
    // 減衰の測定に使う。
    private static let noiseTailFrames = 50
    private static let echoAboveNoiseDb = 10.0
    // refQueue に 1 秒の間ずっと残っていた参照信号を、この長さを残して破棄する。値は、ビルド 532 のレビュー（lanternfish）の計測で、
    // ジッター 0〜20 ms で減る量が落ちなかった 512 サンプル（32 ms）。
    private static let queueSlack = 512
    // 参照信号の電力を、直近のこのフレーム数（1.28 秒）の間覚えておく。AEC3 が推定した遅れ（最大約 0.5 秒）の分だけ前のフレームを引く。
    private static let historyFrames = 128
    // 入力の電力を覚えておくフレーム数（5.12 秒）。返答の開始の直前 1 秒と、終わった直後 3 秒を読むのに足りる長さ。
    private static let micHistoryFrames = 512
    // 返答が終わったとみなす、参照信号に音が無いフレーム数（0.3 秒）。文と文の間はこれより短い。
    private static let replyEndGapFrames = 30
    private static let postWindowFrames = 50
    private static let postWindows = 6
    // コヒーレンスの FFT（512 点、32 ms。半分ずつずらす）。4 帯域は、〜500 Hz、〜1 kHz、〜2 kHz、〜4 kHz。ビンは 31.25 Hz 刻み。
    private static let fftSize = 512
    private static let fftLog2 = 9
    private static let coherenceBands: [(name: String, bins: Range<Int>)] = [("〜500 Hz", 1..<17), ("〜1 kHz", 17..<33), ("〜2 kHz", 33..<65), ("〜4 kHz", 65..<129)]
    // MSC は、平均する区間が少ないと 1 に偏るので、この数に満たない行は出さない。
    private static let coherenceMinimumSegments = 8
    private static let referenceFormat = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 16000, channels: 1, interleaved: true)!

    private let report: @Sendable (String, String) -> Void

    // AudioProcessing の呼び出しと状態は stateLock で守る。process（feed のスレッド）と restart（メインスレッド）が取る。
    private let stateLock = NSLock()
    private var apm: OpaquePointer?
    // Item 94。返答を待つ間の一言に、利用者の声が重なったかを決める（SrdEchoJudge.mm）。
    private let judge = srdEchoJudgeCreate()
    // voice processing が無効な経路か。SrdSpeech がエンジンを開始するたびに決める。
    private var active = false
    // 声（返答、試し聞き、一言）が鳴っていた秒数の合計。ログの行の「参照信号に音があった」も、声が鳴っていたことを指す。AEC の状態を新しく作ったら 0 に戻す。
    private var referenceSeconds = 0.0
    private var passes = false
    // 返答中の「エコーの成分の減衰」（dB）の、直近の 1 秒ごとの値。AEC の状態を新しく作ったら空にする。
    private var attenuations: [Double] = []
    private var useOutput = false
    // Item 36（4.4）。直近 residualWindow 行（約 1 秒ごと）の、返答が鳴っていない間の入力（雑音）、返答中の通す前、返答中の通したあとの
    // dBFS。AEC が効いていないのか、雑音で測れないだけなのかを、obsAec の行で決めるために使う。雑音は、減衰の測定にも使う。
    private var noiseDbs: [Double] = []
    // noiseDbs と同じ行の、AEC を通す前の入力の dBFS。
    private var noiseInDbs: [Double] = []
    private var replyInDbs: [Double] = []
    private var replyOutDbs: [Double] = []
    // refQueue の長さの、queueTrendLines 行ごとの最小値と、1 つ前の窓の最小値。時計のずれで増減するかを見る。
    private var queueWindowMin = Int.max
    private var queueWindowLines = 0
    private var previousQueueWindowMin: Int?
    private var queueTrend: Double?
    // 最後に C# に伝えた、エコーの遅れ（ミリ秒）。
    private var reportedDelayMs: Double?
    // マイクの音声で、フレームに満たない端数。出力はフレーム 1 つ分（10 ms）遅れる（outFifo に 1 フレーム分の 0 を先に置く）。
    private var inFifo: [Int16] = []
    private var outFifo: [Int16] = []
    // 1 行（約 1 秒）の間に処理したフレームの通し番号と、参照信号の電力（平均の二乗）、入力の電力の履歴。
    private var frameIndex = 0
    private var refPowers = [Double](repeating: 0, count: SrdEcho.historyFrames)
    private var micPowers = [Double](repeating: 0, count: SrdEcho.micHistoryFrames)
    // AEC3 が推定した遅れ（フレーム）。直近の行の値で、参照信号に音があったフレームを、エコーの遅れの分だけ後ろにずらす。
    private var delayFrames = 0
    // 1 行の間の、参照信号（先にためた分）とマイクの音声。コヒーレンスの計算に使う。
    private var rowRef: [Int16] = []
    private var rowMic: [Int16] = []
    // 返答の前後の入力の読み取り。返答が始まった位置の直前 1 秒の入力と、終わった位置（最後に参照信号に音があったフレーム）の
    // 直後の 0.5 秒ごとの入力。読み終えたら、次の obsAec の行に出す。
    private var replyActive = false
    private var lastReplyFrame = -1
    // 音楽か環境音が、声と重ならずに参照信号にあった、最後のフレーム。
    private var lastMusicFrame: Int?
    private var preReplyDb: Double?
    private var pendingEnd: Int?
    private var edgeText: String?
    // 返答の再生中に VAD が発話の区間を返している間（利用者が返答の途中で話したとき）の、通す前と通したあとの電力の合計。
    // AEC3 が利用者の声も減らすか（ダブルトークの抑圧）を見るために使う。
    private var talkFrames = 0
    private var talkIn = 0.0
    private var talkOut = 0.0
    private var talkStart = 0.0
    // refQueue に残った長さの、約 1 秒の間の最小値。stateLock の中で触る。
    private var minQueued = Int.max
    private var queuedWindow = 0
    private var stats = Row()
    private let fft: FFTSetup?
    private let window: [Float]

    private struct Row {
        var samples = 0
        var inSquares = 0.0
        var outSquares = 0.0
        var replyFrames = 0
        var replyIn = 0.0
        var replyOut = 0.0
        var replyRef = 0.0
        var noiseSamples = 0
        var noiseSquares = 0.0
        var noiseInSquares = 0.0
        var filledSamples = 0
        var droppedSamples = 0
    }

    private struct Voice {
        // 出力の同じブロックで、声が鳴っていたか。
        var playing: Bool
        // 参照信号と同じ変換をしたあとも、声が残っているか。変換する前の大きさで決めないのは、合成した声の無音の間に残る小さい雑音が、
        // 変換のあとで 0 になるかを、変換する前の大きさでは決められないため。音楽が無ければ、参照信号に音があるかと同じになる。
        var audible: Bool
    }

    // Unity の音声（インターリーブの float）を、参照信号の形式に変換する。AVAudioConverter は前のブロックの続きを持つので、信号ごとに作る。
    private final class Converter {
        let sampleRate: Double
        let capacity: Int
        private let converter: AVAudioConverter
        private let mono: AVAudioPCMBuffer
        private let converted: AVAudioPCMBuffer

        init?(sampleRate: Double, frames: Int) {
            guard let monoFormat = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 1),
                  let converter = AVAudioConverter(from: monoFormat, to: SrdEcho.referenceFormat),
                  let mono = AVAudioPCMBuffer(pcmFormat: monoFormat, frameCapacity: AVAudioFrameCount(frames)),
                  let converted = AVAudioPCMBuffer(pcmFormat: SrdEcho.referenceFormat, frameCapacity: AVAudioFrameCount(Double(frames) * SrdEcho.sampleRate / sampleRate) + 32)
            else { return nil }
            self.sampleRate = sampleRate
            capacity = frames
            self.converter = converter
            self.mono = mono
            self.converted = converted
        }

        // 返す領域は、次に呼ぶまで使える。
        func convert(_ data: UnsafePointer<Float>, frames: Int, channels: Int) -> UnsafeBufferPointer<Int16> {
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
            _ = converter.convert(to: converted, error: nil) { [mono] _, status in
                if given {
                    status.pointee = .noDataNow
                    return nil
                }
                given = true
                status.pointee = .haveData
                return mono
            }
            return UnsafeBufferPointer(start: converted.int16ChannelData?[0], count: Int(converted.frameLength))
        }
    }

    // 参照信号の FIFO は refLock で守る。pushReference（Unity のオーディオスレッド）が足し、process が 1 フレームずつ取り出す。
    // オーディオスレッドは、AudioProcessing の計算を待たないよう、refLock だけを短く取る。
    private let refLock = NSLock()
    private var refQueue: [Int16] = []
    // refQueue の各サンプルを鳴らしたときの声。refQueue と、足す長さと取り出す長さをいつもそろえる。
    private var voiceQueue: [Voice] = []
    // 以下は Unity のオーディオスレッドだけが触る。サンプルレートが変わるまで、同じものを使う。
    // 声だけの音を受け取る前（長さが違う）は、参照信号をすべて声とみなす。
    private var nextVoice: [Float] = []
    private var refConverter: Converter?
    private var voiceConverter: Converter?

    init(report: @escaping @Sendable (String, String) -> Void) {
        self.report = report
        fft = vDSP_create_fftsetup(vDSP_Length(Self.fftLog2), FFTRadix(kFFTRadix2))
        var w = [Float](repeating: 0, count: Self.fftSize)
        vDSP_hann_window(&w, vDSP_Length(Self.fftSize), Int32(vDSP_HANN_NORM))
        window = w
    }

    deinit {
        srdEchoJudgeDestroy(judge)
        if let fft {
            vDSP_destroy_fftsetup(fft)
        }
    }

    // 返答の再生中も SpeechAnalyzer に音声を渡してよいか（AEC が有効で、適応したあと）。
    var passesReply: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return passes
    }

    // Item 94。返答を待つ間の一言が鳴り始めた。
    func beginInterjection() {
        stateLock.lock()
        srdEchoJudgeBegin(judge)
        stateLock.unlock()
    }

    // Item 94。一言が鳴り始めてから今までに、マイクに利用者の声が入ったか。参照信号と比べられない間（voice processing が有効）は nil。
    // onset は、利用者の声が入り始めてから今までの秒。
    func userOverInterjection() -> (user: Bool, onset: Double, note: String)? {
        stateLock.lock()
        defer { stateLock.unlock() }
        guard active, apm != nil else { return nil }
        var values = [Double](repeating: 0, count: 4)
        let user = srdEchoJudgeEvaluate(judge, &values) != 0
        return (user, values[3], "エコーで説明できない成分の割合 \(Self.seconds(values[0]))、数 \(Int(values[1]))、エコーの遅れ \(Int(values[2])) ms")
    }

    // エンジンを開始するたびに、メインスレッドから呼ぶ。経路や形式が変わりうるので、AEC の状態を新しく作る。
    // 渡してよいかが変わったら、新しい値を返す。
    func restart(voiceProcessingEnabled: Bool, reason: String) -> Bool? {
        stateLock.lock()
        destroyStates()
        active = !voiceProcessingEnabled
        if active {
            apm = srdApmCreate()
        }
        referenceSeconds = 0
        attenuations = []
        noiseDbs = []
        noiseInDbs = []
        replyInDbs = []
        replyOutDbs = []
        queueWindowMin = .max
        queueWindowLines = 0
        previousQueueWindowMin = nil
        queueTrend = nil
        reportedDelayMs = nil
        useOutput = false
        frameIndex = 0
        refPowers = [Double](repeating: 0, count: Self.historyFrames)
        micPowers = [Double](repeating: 0, count: Self.micHistoryFrames)
        delayFrames = 0
        rowRef = []
        rowMic = []
        replyActive = false
        lastReplyFrame = -1
        lastMusicFrame = nil
        preReplyDb = nil
        pendingEnd = nil
        edgeText = nil
        talkFrames = 0
        minQueued = .max
        queuedWindow = 0
        stats = Row()
        inFifo = []
        outFifo = [Int16](repeating: 0, count: Self.frame)
        let changed = updatePasses()
        let created = active && apm != nil
        let isActive = active
        stateLock.unlock()
        refLock.lock()
        refQueue = []
        voiceQueue = []
        refLock.unlock()
        report("aecInfo", isActive
            ? "AEC を新しく作った（\(reason)）: 作成 \(created)、AEC3（webrtc-audio-processing）、フレーム \(Self.frame) サンプル、適応の待ち \(Self.seconds(Self.warmupSeconds)) 秒、出力を使う基準 エコーの成分の減衰の中央値 \(Self.seconds(Self.useOutputDb)) dB 以上"
            : "voice processing が有効なので、AEC を通さない（\(reason)）")
        return changed
    }

    fileprivate func setVoice(_ data: UnsafePointer<Float>, count: Int) {
        nextVoice.removeAll(keepingCapacity: true)
        nextVoice.append(contentsOf: UnsafeBufferPointer(start: data, count: count))
    }

    // Unity のオーディオスレッドから、鳴らした音声（インターリーブの float）を受ける。1ch の 16000Hz、Int16 に変換して refQueue に足す。
    func pushReference(_ data: UnsafePointer<Float>, count: Int, channels: Int, sampleRate: Double) {
        guard count > 0, channels > 0, sampleRate > 0 else { return }
        let frames = count / channels
        if refConverter == nil || refConverter?.sampleRate != sampleRate || (refConverter?.capacity ?? 0) < frames {
            refConverter = Converter(sampleRate: sampleRate, frames: frames)
            voiceConverter = Converter(sampleRate: sampleRate, frames: frames)
        }
        guard let refConverter, let voiceConverter else { return }
        let added = refConverter.convert(data, frames: frames, channels: channels)
        let known = nextVoice.count == count
        // 声が鳴っていない間も変換するのは、2 つの変換の位置をそろえるためである。
        let voice = known
            ? nextVoice.withUnsafeBufferPointer { voiceConverter.convert($0.baseAddress!, frames: frames, channels: channels) }
            : voiceConverter.convert(data, frames: frames, channels: channels)
        guard added.count > 0 else { return }
        let playing = known ? nextVoice.contains(where: { $0 != 0 }) : added.contains(where: { $0 != 0 })
        refLock.lock()
        refQueue.append(contentsOf: added)
        for i in 0..<added.count {
            voiceQueue.append(Voice(playing: playing, audible: i < voice.count && voice[i] != 0))
        }
        // オーディオスレッドが使うメモリーの上限として、AEC3 が推定できる遅れの範囲（約 512 ms）を超えたら、古い方から破棄する。
        // ずれへの対応は、process が行う。
        let cap = Int(Self.sampleRate / 2)
        if refQueue.count > cap {
            voiceQueue.removeFirst(refQueue.count - cap)
            refQueue.removeFirst(refQueue.count - cap)
        }
        refLock.unlock()
    }

    // feed のスレッドから、16000Hz、1ch に変換した音声を通す。feed は、SrdSpeech の lock を持ったまま呼ぶ。そのため、ログの行と、
    // 渡してよいかが変わったことは返すだけにし、呼んだ側が lock の外で知らせる。AEC を通さない間（voice processing が有効、形式が違う）は、受けたバッファーを
    // そのまま返す。通すときは、新しく確保したバッファーに書く（タップのバッファーを書き換えない）。
    func process(_ buffer: AVAudioPCMBuffer, talkingOverReply: Bool, position: Double) -> (buffer: AVAudioPCMBuffer, line: String?, passesChanged: Bool?, info: [String], delayMs: Double?, reference: SoundLevel?) {
        let count = Int(buffer.frameLength)
        guard count > 0, buffer.format.sampleRate == Self.sampleRate, buffer.format.channelCount == 1 else { return (buffer, nil, nil, [], nil, nil) }
        var input = [Int16](repeating: 0, count: count)
        if let ints = buffer.int16ChannelData?[0] {
            input = Array(UnsafeBufferPointer(start: ints, count: count))
        } else if let floats = buffer.floatChannelData?[0] {
            for i in 0..<count {
                input[i] = Int16(max(-32768, min(32767, floats[i] * 32768)))
            }
        } else {
            return (buffer, nil, nil, [], nil, nil)
        }
        stateLock.lock()
        guard active, let apm else {
            stateLock.unlock()
            return (buffer, nil, nil, [], nil, nil)
        }
        inFifo.append(contentsOf: input)
        // マイクのフレームの数だけ、参照信号を先に取り出す。足りなければ 0 で埋める。
        let needed = (inFifo.count / Self.frame) * Self.frame
        refLock.lock()
        let take = min(needed, refQueue.count)
        var refs = Array(refQueue.prefix(take))
        refQueue.removeFirst(take)
        var voices = Array(voiceQueue.prefix(take))
        voiceQueue.removeFirst(take)
        // 1 秒の間ずっと残っていた分は、ジッターではなく、開始時のずれか時計のずれである。残すと、組になる参照信号がエコーの元より
        // 古くなり、遅れが AEC3 の推定できる範囲を超える（ビルド 532 では、常に 350〜400 ms 残っていた）。最小値で見るのは、
        // ジッターで一時的に伸びた分を破棄しないためである（ビルド 532 のレビューの計測）。
        minQueued = min(minQueued, refQueue.count)
        queuedWindow += needed
        if queuedWindow >= Int(Self.sampleRate) {
            if minQueued > Self.queueSlack, minQueued != .max {
                let drop = min(minQueued - Self.queueSlack, refQueue.count)
                refQueue.removeFirst(drop)
                voiceQueue.removeFirst(drop)
                stats.droppedSamples += drop
            }
            minQueued = .max
            queuedWindow = 0
        }
        let queued = refQueue.count
        refLock.unlock()
        stats.filledSamples += needed - take
        refs.append(contentsOf: [Int16](repeating: 0, count: needed - take))
        // 32 ms ごとの音量の最大。MusicLevel が、マイクに入る音楽の音量を見積もるために使う。
        let reference = refs.isEmpty ? nil : stride(from: 0, to: refs.count, by: 512)
            .map { SoundLevel(refs[$0..<min($0 + 512, refs.count)].map { Float($0) / 32768 }) }
            .reduce(SoundLevel.silent) { $0.louder($1) }
        voices.append(contentsOf: repeatElement(Voice(playing: false, audible: false), count: needed - take))
        var offset = 0
        var out = [Int16](repeating: 0, count: Self.frame)
        var produced: [Int16] = []
        produced.reserveCapacity(needed)
        while inFifo.count >= Self.frame {
            let mic = Array(inFifo.prefix(Self.frame))
            inFifo.removeFirst(Self.frame)
            let ref = Array(refs[offset..<offset + Self.frame])
            let voice = voices[offset..<offset + Self.frame]
            let hasVoice = voice.contains(where: { $0.playing })
            offset += Self.frame
            // 声が鳴っている間だけの、参照信号の電力。音楽と環境音は、その間は小さくしている（AmbientAudio）。声の無音の間はエコーも無いので、
            // 音楽の間だけそれを数えると、減衰が低く出る。
            let refPower = hasVoice && voice.contains(where: { $0.audible }) ? Self.power(ref) : 0
            if refPower == 0, ref.contains(where: { $0 != 0 }) {
                lastMusicFrame = frameIndex
            }
            if refPower > 0 {
                referenceSeconds += Double(Self.frame) / Self.sampleRate
            }
            refPowers[frameIndex % Self.historyFrames] = refPower
            // エコーはスピーカーから鳴ってから delayFrames 後にマイクに入るので、同じ位置のフレームではなく、その分前の参照信号を見る。
            let alignedIndex = frameIndex - delayFrames
            let alignedPower = alignedIndex >= 0 ? refPowers[alignedIndex % Self.historyFrames] : 0
            let replyFrame = alignedPower > 0
            _ = ref.withUnsafeBufferPointer { srdApmRender(apm, $0.baseAddress!) }
            srdEchoJudgePush(judge, ref, mic, hasVoice ? 1 : 0)
            _ = mic.withUnsafeBufferPointer { micPtr in
                out.withUnsafeMutableBufferPointer { outPtr in
                    srdApmCapture(apm, micPtr.baseAddress!, outPtr.baseAddress!)
                }
            }
            let micPower = Self.power(mic)
            let outPower = Self.power(out)
            micPowers[frameIndex % Self.micHistoryFrames] = micPower
            stats.samples += Self.frame
            stats.inSquares += micPower * Double(Self.frame)
            stats.outSquares += outPower * Double(Self.frame)
            if replyFrame {
                stats.replyFrames += 1
                stats.replyIn += micPower * Double(Self.frame)
                stats.replyOut += outPower * Double(Self.frame)
                stats.replyRef += alignedPower * Double(Self.frame)
            } else if lastReplyFrame < 0 || frameIndex - lastReplyFrame > Self.noiseTailFrames {
                // 音楽と環境音の間は、通したあとの電力を雑音とする。通す前の電力には、声が鳴っている間より大きい音楽のエコーが入り、返答中の
                // 入力との差が echoAboveNoiseDb に届かなくなる。音楽を小さくしている間だけで測ると、直前の利用者の声が入る。AEC が効いて
                // いなければ、通したあとも通す前と同じ大きさなので、効いているとは誤らない。
                let music = lastMusicFrame.map { frameIndex - $0 <= Self.noiseTailFrames } ?? false
                stats.noiseSamples += Self.frame
                stats.noiseSquares += (music ? outPower : micPower) * Double(Self.frame)
                stats.noiseInSquares += micPower * Double(Self.frame)
            }
            if talkingOverReply {
                if talkFrames == 0 {
                    talkStart = position
                }
                talkFrames += 1
                talkIn += micPower
                talkOut += outPower
            }
            noteEdges(replyFrame: replyFrame)
            rowRef.append(contentsOf: ref)
            rowMic.append(contentsOf: mic)
            produced.append(contentsOf: out)
            frameIndex += 1
        }
        outFifo.append(contentsOf: produced)
        // outFifo には先に 1 フレーム分の 0 を置いているので、足りなくなることは無い。足りない場合は 0 で埋める（範囲外を読まない）。
        if outFifo.count < count {
            outFifo.append(contentsOf: [Int16](repeating: 0, count: count - outFifo.count))
        }
        let output = Array(outFifo.prefix(count))
        outFifo.removeFirst(count)
        var line: String?
        var info: [String] = []
        var delayMs: Double?
        // 区間が終わったら、通す前と通したあとの差を 1 行で知らせる。本文は出さない。割り込みの判定の行（SpeechAnalyzerListener）の
        // 「区間の開始」と、ここの開始位置（Swift の時間軸の秒）で結びつける。
        if !talkingOverReply, talkFrames > 0 {
            let inDb = Self.db(talkIn / Double(talkFrames))
            let outDb = Self.db(talkOut / Double(talkFrames))
            info.append("返答の再生中の VAD の発話区間を AEC3 に通した: 開始 \(Self.seconds(talkStart)) 秒、\(talkFrames) フレーム（10 ms）、通す前 \(Self.seconds(inDb)) dBFS、通したあと \(Self.seconds(outDb)) dBFS、差 \(Self.seconds(inDb - outDb)) dB")
            talkFrames = 0
            talkIn = 0
            talkOut = 0
        }
        if Double(stats.samples) >= Self.sampleRate {
            line = finishRow(apm, queued: queued, info: &info, delayMs: &delayMs)
            stats = Row()
            rowRef = []
            rowMic = []
        }
        let changed = updatePasses()
        let usesOutput = useOutput
        stateLock.unlock()
        guard usesOutput else { return (buffer, line, changed, info, delayMs, reference) }
        guard let result = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength) else { return (buffer, line, changed, info, delayMs, reference) }
        result.frameLength = buffer.frameLength
        if let ints = result.int16ChannelData?[0] {
            output.withUnsafeBufferPointer { ints.update(from: $0.baseAddress!, count: count) }
        } else if let floats = result.floatChannelData?[0] {
            for i in 0..<count {
                floats[i] = Float(output[i]) / 32768
            }
        }
        return (result, line, changed, info, delayMs, reference)
    }

    // stateLock の中で呼ぶ。1 行（約 1 秒）の集計から、obsAec の行を作る。
    private func finishRow(_ apm: OpaquePointer, queued: Int, info: inout [String], delayMs reportedDelay: inout Double?) -> String {
        let inDb = Self.db(stats.inSquares / Double(stats.samples))
        let outDb = Self.db(stats.outSquares / Double(stats.samples))
        var values = [Double](repeating: .nan, count: 7)
        values.withUnsafeMutableBufferPointer { srdApmStats(apm, $0.baseAddress!) }
        let erle = values[0]
        let erl = values[1]
        let delayMs = values[2]
        if delayMs.isFinite {
            delayFrames = max(0, min(Self.historyFrames - 1, Int((delayMs / 10).rounded())))
        }
        let measured = stats.replyFrames >= Self.measuredReplyFrames
        if stats.noiseSamples >= Self.measuredReplyFrames * Self.frame {
            noiseDbs.append(Self.db(stats.noiseSquares / Double(stats.noiseSamples)))
            noiseInDbs.append(Self.db(stats.noiseInSquares / Double(stats.noiseSamples)))
        }
        if measured {
            let n = Double(stats.replyFrames * Self.frame)
            replyInDbs.append(Self.db(stats.replyIn / n))
            replyOutDbs.append(Self.db(stats.replyOut / n))
        }
        Self.trim(&noiseDbs, to: Self.residualWindow)
        Self.trim(&noiseInDbs, to: Self.residualWindow)
        Self.trim(&replyInDbs, to: Self.residualWindow)
        Self.trim(&replyOutDbs, to: Self.residualWindow)
        let noiseDb = Self.median(noiseDbs)
        var reply = "参照信号に音があったフレーム 0 個"
        var attenuation: (db: Double, lowerBound: Bool)?
        if stats.replyFrames > 0 {
            let n = Double(stats.replyFrames * Self.frame)
            reply = "参照信号に音があったフレーム \(stats.replyFrames) 個で、通す前 \(Self.seconds(Self.db(stats.replyIn / n))) dBFS、通したあと \(Self.seconds(Self.db(stats.replyOut / n))) dBFS、"
                + "遅れを合わせた参照信号 \(Self.seconds(Self.db(stats.replyRef / n))) dBFS、エコーの経路のゲイン（通す前 − 参照信号）\(Self.seconds(Self.db(stats.replyIn / n) - Self.db(stats.replyRef / n))) dB"
            if let noiseDb, let quietestDb = noiseInDbs.min(), measured {
                // AEC3 は、音楽のエコーと一緒に雑音も減らすので、音楽の間の雑音は実際より小さく測定される。そのまま比べると、エコーが小さく、
                // 減衰が低くしか出ない行まで測定に入る。通す前の最小値も実際の雑音をほぼ超えないので、行を選ぶときは大きい方を使う。
                // 音楽が無ければ、最小値は中央値以下なので、何も変わらない。
                attenuation = Self.measureAttenuation(inPower: stats.replyIn / n, outPower: stats.replyOut / n, noisePower: Self.squares(noiseDb), floorPower: Self.squares(max(noiseDb, quietestDb)))
            }
        }
        // 返答の声がマイクに届くまでの遅れ（AEC3 が推定した値）。SpeechAnalyzerListener が、文が鳴り終わったあとのエコーの残りを見る長さ
        // （echoTailSeconds）に使う。
        if measured, delayMs.isFinite, reportedDelayMs.map({ abs($0 - delayMs) >= Self.delayReportThresholdMs }) ?? true {
            reportedDelayMs = delayMs
            reportedDelay = delayMs
        }
        if let attenuation {
            attenuations.append(attenuation.db)
            if attenuations.count > Self.attenuationWindow {
                attenuations.removeFirst(attenuations.count - Self.attenuationWindow)
            }
        }
        if let note = updateOutputDecision() {
            info.append(note)
        }
        let median = Self.median(attenuations)
        let coherence = coherenceText(delaySamples: delayFrames * Self.frame)
        // ためている参照信号の長さの、30 秒ごとの最小値の変化（ミリ秒 / 分）。
        queueWindowMin = min(queueWindowMin, queued)
        queueWindowLines += 1
        if queueWindowLines >= Self.queueTrendLines {
            if let previous = previousQueueWindowMin {
                queueTrend = Double(queueWindowMin - previous) / Self.sampleRate * 1000 * (60.0 / Double(Self.queueTrendLines))
            }
            previousQueueWindowMin = queueWindowMin
            queueWindowMin = .max
            queueWindowLines = 0
        }
        var residual = "残留エコー なし（雑音 \(noiseDbs.count) 行、返答中 \(replyOutDbs.count) 行）"
        if let noise = noiseDb, let out = Self.median(replyOutDbs), let micIn = Self.median(replyInDbs) {
            // エコーを完全に消しても雑音 N が残るので、測れる減衰の上限は 10·log10((E+N)/N)。E+N は返答中の通す前の電力。
            residual = "直近 \(replyOutDbs.count) 行の、返答が鳴っていない間の入力（雑音）の中央値 \(Self.seconds(noise)) dBFS（\(noiseDbs.count) 行）、"
                + "返答中の通す前 \(Self.seconds(micIn)) dBFS、返答中の通したあと \(Self.seconds(out)) dBFS、"
                + "残留エコー（通したあとと雑音の差）\(Self.seconds(out - noise)) dB、測れる減衰の上限 \(Self.seconds(micIn - noise)) dB"
        }
        let trend = queueTrend.map { "\(Self.seconds($0)) ms / 分（\(Self.queueTrendLines) 秒ごとの最小値の変化）" } ?? "なし（\(Self.queueTrendLines) 秒の窓が 2 つ必要）"
        var text = "通す前の RMS \(Self.seconds(inDb)) dBFS、通したあとの RMS \(Self.seconds(outDb)) dBFS、\(reply)、参照信号に音があった秒数の合計 \(Self.seconds(referenceSeconds)) 秒、"
            + "ためている参照信号 \(Self.seconds(Double(queued) / Self.sampleRate * 1000)) ms、ずれで破棄した参照信号 \(Self.seconds(Double(stats.droppedSamples) / Self.sampleRate * 1000)) ms、"
            + "参照信号が足りず 0 で埋めた長さ \(Self.seconds(Double(stats.filledSamples) / Self.sampleRate * 1000)) ms、"
            + "AEC3 の遅れ \(Self.optional(delayMs, "%.0f")) ms、ERLE \(Self.optional(erle)) dB、ERL \(Self.optional(erl)) dB、線形フィルターが発散していた割合 \(Self.optional(values[3], "%.2f"))、残留エコーの尤度 \(Self.optional(values[4], "%.2f"))、"
            + "エコーの成分の減衰 \(attenuation.map { Self.seconds($0.db) + ($0.lowerBound ? "（下限。通したあとが雑音以下）" : "") } ?? "なし") dB、直近 \(attenuations.count) 秒の中央値 \(median.map { Self.seconds($0) } ?? "なし") dB、"
            + "コヒーレンス \(coherence)、1 秒あたりの処理時間 ProcessReverseStream \(Self.optional(values[5])) ms、ProcessStream \(Self.optional(values[6])) ms、"
            + "出力を使う \(useOutput)、返答の再生中も SpeechAnalyzer に渡す \(passes)、\(residual)、ためている参照信号の最小値の変化 \(trend)"
        if let edgeText {
            text += "、\(edgeText)"
            self.edgeText = nil
        }
        return text
    }

    // stateLock の中で呼ぶ。返答の開始の直前 1 秒と、終わった直後 0.5 秒ごと 3 秒の入力を、参照信号に音があったフレームの
    // 始まりと終わり（遅れを合わせたあと）で読み取る。
    private func noteEdges(replyFrame: Bool) {
        if replyFrame {
            if !replyActive {
                replyActive = true
                preReplyDb = frameIndex >= 100 ? micRms(from: frameIndex - 100, count: 100) : nil
            }
            pendingEnd = nil
            lastReplyFrame = frameIndex
            return
        }
        if replyActive, frameIndex - lastReplyFrame >= Self.replyEndGapFrames {
            replyActive = false
            pendingEnd = lastReplyFrame
        }
        guard let end = pendingEnd, frameIndex - end >= Self.postWindowFrames * Self.postWindows else { return }
        pendingEnd = nil
        var post: [String] = []
        for i in 0..<Self.postWindows {
            post.append(Self.seconds(micRms(from: end + 1 + i * Self.postWindowFrames, count: Self.postWindowFrames)))
        }
        edgeText = "返答の開始の直前 1 秒の入力 \(preReplyDb.map { Self.seconds($0) } ?? "なし") dBFS、終わった直後 0.5 秒ごとの入力 [\(post.joined(separator: ", "))] dBFS"
    }

    // stateLock の中で呼ぶ。入力の電力の履歴の、from から count フレームの RMS（dBFS）。
    private func micRms(from: Int, count: Int) -> Double {
        var sum = 0.0
        for i in from..<from + count {
            sum += micPowers[i % Self.micHistoryFrames]
        }
        return Self.db(sum / Double(count))
    }

    // stateLock の中で呼ぶ。遅れを合わせた参照信号とマイクの、magnitude-squared coherence を 4 帯域で出す。1 行（約 1 秒）の間の
    // 参照信号とマイクの音声を、512 点の区間（半分ずつずらす）に分け、区間ごとの FFT（vDSP）から、帯域ごとのビンの平均を取る。
    private func coherenceText(delaySamples: Int) -> String {
        let n = Self.fftSize
        let half = n / 2
        guard let fft, rowMic.count == rowRef.count, rowMic.count >= delaySamples + n else { return "なし" }
        var sxx = [Float](repeating: 0, count: half)
        var syy = [Float](repeating: 0, count: half)
        var sxyRe = [Float](repeating: 0, count: half)
        var sxyIm = [Float](repeating: 0, count: half)
        var segments = 0
        var start = delaySamples
        while start + n <= rowMic.count {
            let refStart = start - delaySamples
            let refSegment = rowRef[refStart..<refStart + n]
            if refSegment.contains(where: { $0 != 0 }) {
                let x = spectrum(Array(refSegment), fft)
                let y = spectrum(Array(rowMic[start..<start + n]), fft)
                for k in 1..<half {
                    sxx[k] += x.re[k] * x.re[k] + x.im[k] * x.im[k]
                    syy[k] += y.re[k] * y.re[k] + y.im[k] * y.im[k]
                    sxyRe[k] += x.re[k] * y.re[k] + x.im[k] * y.im[k]
                    sxyIm[k] += x.re[k] * y.im[k] - x.im[k] * y.re[k]
                }
                segments += 1
            }
            start += half
        }
        guard segments >= Self.coherenceMinimumSegments else { return "なし（区間 \(segments) 個）" }
        let bands = Self.coherenceBands.map { band -> String in
            var total: Float = 0
            for k in band.bins {
                let denominator = sxx[k] * syy[k]
                total += denominator > 0 ? (sxyRe[k] * sxyRe[k] + sxyIm[k] * sxyIm[k]) / denominator : 0
            }
            return "\(band.name) \(String(format: "%.2f", total / Float(band.bins.count)))"
        }
        return "（\(bands.joined(separator: "、"))、区間 \(segments) 個）"
    }

    // 窓をかけた 512 点の実数の FFT。ビン 1..<256 の実部と虚部を返す（ビン 0 は直流とナイキストが詰まっているので使わない）。
    private func spectrum(_ samples: [Int16], _ setup: FFTSetup) -> (re: [Float], im: [Float]) {
        let n = Self.fftSize
        var windowed = [Float](repeating: 0, count: n)
        for i in 0..<n {
            windowed[i] = Float(samples[i]) * window[i]
        }
        var re = [Float](repeating: 0, count: n / 2)
        var im = [Float](repeating: 0, count: n / 2)
        re.withUnsafeMutableBufferPointer { rePtr in
            im.withUnsafeMutableBufferPointer { imPtr in
                var split = DSPSplitComplex(realp: rePtr.baseAddress!, imagp: imPtr.baseAddress!)
                windowed.withUnsafeBufferPointer { wPtr in
                    wPtr.baseAddress!.withMemoryRebound(to: DSPComplex.self, capacity: n / 2) { complex in
                        vDSP_ctoz(complex, 2, &split, 1, vDSP_Length(n / 2))
                    }
                }
                vDSP_fft_zrip(setup, &split, 1, vDSP_Length(Self.fftLog2), FFTDirection(kFFTDirection_Forward))
            }
        }
        return (re, im)
    }

    // stateLock の中で呼ぶ。渡してよいかが変わったら、新しい値を返す。
    private func updatePasses() -> Bool? {
        let now = useOutput && active && apm != nil && referenceSeconds >= Self.warmupSeconds
        guard now != passes else { return nil }
        passes = now
        return now
    }

    // stateLock の中で呼ぶ。返答中の「エコーの成分の減衰」の直近の中央値が useOutputDb 以上の間だけ、AEC の出力を使う。
    // 満たさない間は、ビルド 520 までと同じく、出力を使わず、返答の再生中も SpeechAnalyzer に渡さない。判断が変わったら、理由を返す。
    private func updateOutputDecision() -> String? {
        guard attenuations.count >= Self.attenuationMinimum, let median = Self.median(attenuations) else { return nil }
        let now = median >= Self.useOutputDb
        guard now != useOutput else { return nil }
        useOutput = now
        return "AEC の出力を\(now ? "使う" : "使わない"): 返答中のエコーの成分の減衰の直近 \(attenuations.count) 秒の中央値 \(Self.seconds(median)) dB（基準 \(Self.seconds(Self.useOutputDb)) dB 以上）"
    }

    // 「通す前の電力 − 雑音」を「通したあとの電力 − 雑音」で割った比（dB）。通す前と通したあとの電力の比そのものは、雑音で上限が
    // 決まる（雑音が −48 dBFS、返答中の入力が −45 dBFS なら、エコーを完全に消しても約 3 dB）ので、雑音を引いて、エコーの成分だけを比べる。
    // 通す前が雑音より echoAboveNoiseDb 以上大きい行だけを使う（それ未満は、エコーの成分が雑音に埋もれて測れない）。
    // 通したあとが雑音以下の行は、「通したあとの電力 − 雑音」が 0 以下で、比を計算できない。その行は、通したあとの電力がすべて
    // 残留エコーだとみなした比（下限。通したあとには雑音も含まれるので、実際の減衰はこれ以上）を返し、lowerBound を true にする。
    private static func measureAttenuation(inPower: Double, outPower: Double, noisePower: Double, floorPower: Double) -> (db: Double, lowerBound: Bool)? {
        guard noisePower > 0, outPower > 0, inPower >= floorPower * pow(10, echoAboveNoiseDb / 10) else { return nil }
        let echoIn = inPower - noisePower
        if outPower > noisePower {
            return (10 * log10(echoIn / (outPower - noisePower)), false)
        }
        return (10 * log10(echoIn / outPower), true)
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

    // フレームの電力（サンプルの二乗の平均）。
    private static func power(_ samples: [Int16]) -> Double {
        var sum = 0.0
        for s in samples {
            sum += Double(s) * Double(s)
        }
        return sum / Double(samples.count)
    }

    private static func db(_ power: Double) -> Double {
        10 * log10(max(power, 1) / (32768.0 * 32768.0))
    }

    // db の逆。
    private static func squares(_ db: Double) -> Double {
        pow(10, db / 10) * 32768.0 * 32768.0
    }

    // stateLock の中で呼ぶ。
    private func destroyStates() {
        if let apm {
            srdApmDestroy(apm)
        }
        apm = nil
    }

    private static func seconds(_ value: Double) -> String {
        String(format: "%.2f", value)
    }

    private static func optional(_ value: Double, _ format: String = "%.1f") -> String {
        value.isFinite ? String(format: format, value) : "なし"
    }
}
