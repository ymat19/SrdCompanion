// local モードの音声経路（iOS 26 以降）。
// マイク入力と TTS 音声の再生を同じ AVAudioEngine で受け持ち、入力に voice processing（回り込み除去）を掛ける。
// マイクは SpeechAnalyzer + SpeechTranscriber（ja_JP、途中結果あり）に流す。
// 返事の再生は、マイクや音声認識が使えなくても（未許可・非対応・準備失敗）必ず動かす。
// Unity とは C 関数（srdc_voice_*）とコールバック1本でやり取りする。

import AVFoundation
import Foundation
import Speech

/// kind: 1=利用者が話し始めた 2=認識結果 3=相手の声が鳴り始めた 4=相手の声が止んだ 9=エラー
public typealias SrdcVoiceCallback = @convention(c) (Int32, Int32, Float, UnsafePointer<CChar>?, UnsafePointer<CChar>?, Int32) -> Void

enum EventKind: Int32 {
    case userSpeechStart = 1, userText = 2, remoteStart = 3, remoteEnd = 4, error = 9
}

final class SrdcVoiceEngine: @unchecked Sendable {
    static let shared = SrdcVoiceEngine()

    private let queue = DispatchQueue(label: "srdc.voice")
    private let engine = AVAudioEngine()
    private let player = AVAudioPlayerNode()
    private let ttsFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48000, channels: 1, interleaved: false)!
    private var callback: SrdcVoiceCallback?
    /// start ごとに増やす。古い start の続きや古い認識結果を捨てるため（queue 上で読み書き）
    private var session = 0
    private var running = false

    // 認識
    private var analyzer: SpeechAnalyzer?
    private var transcriber: SpeechTranscriber?
    private var inputContinuation: AsyncStream<AnalyzerInput>.Continuation?
    private var analyzerFormat: AVAudioFormat?
    private var converter: AVAudioConverter?
    private var resultsTask: Task<Void, Never>?
    private var utteranceSeq = 0
    private var inUtterance = false
    private var usesInput = false

    // 再生
    private var currentReply: Int32 = -1
    /// これより小さい replyId の音声は捨てる（割り込んだ返答や前の返答の残り）。start ごとに 0 に戻す
    private var minReply: Int32 = 0
    private var scheduledFrames: AVAudioFramePosition = 0
    /// 返答の先頭フレームを鳴らした player のサンプル時刻。TTS が途切れた間の分だけ後ろへずらす
    private var replyOrigin: AVAudioFramePosition = 0
    /// 出力遅延（フレーム）。開始時と出力先が変わったときに取り直す（queue 上で読み書き）
    private var latencyFrames: AVAudioFramePosition = 0
    private var routeObserver: NSObjectProtocol?
    private var playedFrames: AVAudioFramePosition = 0
    private var replyEnded = false
    private var pendingBuffers = 0
    private var generation = 0
    private var level: Float = 0

    var outputLevel: Float { queue.sync { level } }

    func start(callback: SrdcVoiceCallback?) {
        let id: Int = queue.sync {
            self.callback = callback
            self.session += 1
            self.minReply = 0
            return self.session
        }
        Task { await self.startAsync(session: id) }
    }

    private func isCurrent(_ id: Int) -> Bool { queue.sync { self.session == id } }

    private func emit(_ kind: EventKind, reply: Int32 = 0, ms: Float = 0, id: String? = nil, text: String? = nil, final: Bool = false) {
        guard let cb = callback else { return }
        let idC = id.map { strdup($0) } ?? nil
        let textC = text.map { strdup($0) } ?? nil
        cb(kind.rawValue, reply, ms, idC, textC, final ? 1 : 0)
        free(idC)
        free(textC)
    }

    private struct Recognition {
        let transcriber: SpeechTranscriber
        let analyzer: SpeechAnalyzer
        let format: AVAudioFormat?
    }

    /// 声の入力（マイク→認識）の準備。使えなければ理由をエラーで知らせて nil（再生はそれでも動かす）
    private func prepareRecognition() async -> Recognition? {
        // e2e（シミュレータ）: マイクも許可ダイアログを押す人もいないので、声の入力は使わず文字入力と再生だけで動かす
        if ProcessInfo.processInfo.environment["SRDC_E2E_TEXT_ONLY"] == "1" { return nil }
        guard await AVAudioApplication.requestRecordPermission() else {
            emit(.error, text: "マイクが許可されていないので、声の入力は使えない（返事の声は鳴る）")
            return nil
        }
        let auth = await withCheckedContinuation { c in SFSpeechRecognizer.requestAuthorization { c.resume(returning: $0) } }
        guard auth == .authorized else {
            emit(.error, text: "音声認識が許可されていないので、声の入力は使えない（返事の声は鳴る）")
            return nil
        }
        guard SpeechTranscriber.isAvailable else {
            emit(.error, text: "この端末では SpeechTranscriber が使えない（返事の声は鳴る）")
            return nil
        }
        guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: Locale(identifier: "ja_JP")) else {
            emit(.error, text: "ja_JP の音声認識に対応していない（返事の声は鳴る）")
            return nil
        }
        do {
            let transcriber = SpeechTranscriber(locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults], attributeOptions: [])
            if let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) {
                try await request.downloadAndInstall()
            }
            let analyzer = SpeechAnalyzer(modules: [transcriber])
            let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber])
            return Recognition(transcriber: transcriber, analyzer: analyzer, format: format)
        } catch {
            emit(.error, text: "音声認識を準備できない: \(error.localizedDescription)（返事の声は鳴る）")
            return nil
        }
    }

    /// 返事の再生は必ず動かす。声の入力は準備できたときだけ、同じエンジンに voice processing 付きでつなぐ
    private func startAsync(session id: Int) async {
        let recognition = await prepareRecognition()
        guard isCurrent(id) else { return }
        do {
            let session = AVAudioSession.sharedInstance()
            if recognition != nil {
                try session.setCategory(.playAndRecord, mode: .default, options: [.defaultToSpeaker, .allowBluetoothA2DP])
            } else {
                try session.setCategory(.playback, mode: .spokenAudio)
            }
            try session.setActive(true)

            if player.engine == nil { engine.attach(player) }
            engine.connect(player, to: engine.mainMixerNode, format: ttsFormat)
            engine.mainMixerNode.removeTap(onBus: 0)
            engine.mainMixerNode.installTap(onBus: 0, bufferSize: 1024, format: nil) { [weak self] buffer, _ in
                self?.measure(buffer)
            }

            var listening: Recognition?
            if let r = recognition {
                do {
                    // 入力に voice processing を掛ける（自分の声を認識に入れない）
                    let input = engine.inputNode
                    try input.setVoiceProcessingEnabled(true)
                    let micFormat = input.outputFormat(forBus: 0)
                    converter = nil
                    if let format = r.format, format != micFormat {
                        converter = AVAudioConverter(from: micFormat, to: format)
                    }
                    analyzerFormat = r.format
                    let (stream, continuation) = AsyncStream<AnalyzerInput>.makeStream()
                    input.removeTap(onBus: 0)
                    input.installTap(onBus: 0, bufferSize: 2048, format: micFormat) { [weak self] buffer, _ in
                        self?.feed(buffer)
                    }
                    usesInput = true
                    self.transcriber = r.transcriber
                    self.analyzer = r.analyzer
                    self.inputContinuation = continuation
                    try await r.analyzer.prepareToAnalyze(in: r.format)
                    try await r.analyzer.start(inputSequence: stream)
                    listening = r
                } catch {
                    emit(.error, text: "声の入力を始められない: \(error.localizedDescription)（返事の声は鳴る）")
                    removeInput()
                }
            }
            guard isCurrent(id) else {
                removeInput()
                engine.mainMixerNode.removeTap(onBus: 0)
                return
            }
            engine.prepare()
            try engine.start()
            player.play()
            queue.sync { self.running = true }
            updateLatency()
            if routeObserver == nil {
                routeObserver = NotificationCenter.default.addObserver(
                    forName: AVAudioSession.routeChangeNotification, object: nil, queue: nil
                ) { [weak self] _ in self?.updateLatency() }
            }

            if let r = listening {
                resultsTask = Task { [weak self] in
                    do {
                        for try await result in r.transcriber.results {
                            self?.onResult(text: String(result.text.characters), isFinal: result.isFinal, session: id)
                        }
                    } catch {
                        if self?.isCurrent(id) == true, !Task.isCancelled {
                            self?.emit(.error, text: "認識が止まった: \(error.localizedDescription)")
                        }
                    }
                }
            }
        } catch {
            emit(.error, text: "音声の開始に失敗: \(error.localizedDescription)")
        }
    }

    /// 声の入力を外す（入力ノードを使っていないときは触らない）
    private func removeInput() {
        if usesInput { engine.inputNode.removeTap(onBus: 0) }
        usesInput = false
        inputContinuation?.finish()
        inputContinuation = nil
        let analyzer = self.analyzer
        self.analyzer = nil
        self.transcriber = nil
        Task { try? await analyzer?.finalizeAndFinishThroughEndOfInput() }
    }

    private func feed(_ buffer: AVAudioPCMBuffer) {
        guard let continuation = inputContinuation else { return }
        if let converter, let format = analyzerFormat {
            let ratio = format.sampleRate / buffer.format.sampleRate
            let capacity = AVAudioFrameCount(Double(buffer.frameLength) * ratio) + 16
            guard let out = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else { return }
            var consumed = false
            var error: NSError?
            converter.convert(to: out, error: &error) { _, status in
                if consumed {
                    status.pointee = .noDataNow
                    return nil
                }
                consumed = true
                status.pointee = .haveData
                return buffer
            }
            if error == nil, out.frameLength > 0 { continuation.yield(AnalyzerInput(buffer: out)) }
        } else {
            continuation.yield(AnalyzerInput(buffer: buffer))
        }
    }

    private func onResult(text: String, isFinal: Bool, session id: Int) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        queue.async {
            guard id == self.session, self.running else { return }
            if trimmed.isEmpty && !isFinal { return }
            // 発話が始まっていないのに空の確定結果だけ来たら無視する
            if trimmed.isEmpty && !self.inUtterance { return }
            if !self.inUtterance {
                self.inUtterance = true
                self.utteranceSeq += 1
                self.emit(.userSpeechStart)
            }
            let id = "u\(self.utteranceSeq)"
            self.emit(.userText, id: id, text: trimmed, final: isFinal)
            if isFinal { self.inUtterance = false }
        }
    }

    private func measure(_ buffer: AVAudioPCMBuffer) {
        guard let data = buffer.floatChannelData?[0] else { return }
        let n = Int(buffer.frameLength)
        if n == 0 { return }
        var sum: Float = 0
        for i in 0..<n { sum += data[i] * data[i] }
        let rms = (sum / Float(n)).squareRoot()
        queue.async { self.level = min(1, rms * 4) }
    }

    // MARK: 再生

    func enqueue(reply: Int32, pcm: UnsafePointer<UInt8>, length: Int) {
        let frames = length / 2
        guard frames > 0, let buffer = AVAudioPCMBuffer(pcmFormat: ttsFormat, frameCapacity: AVAudioFrameCount(frames)) else { return }
        buffer.frameLength = AVAudioFrameCount(frames)
        let out = buffer.floatChannelData![0]
        pcm.withMemoryRebound(to: Int16.self, capacity: frames) { src in
            for i in 0..<frames { out[i] = Float(Int16(littleEndian: src[i])) / 32768 }
        }
        queue.async {
            guard self.running, reply >= self.minReply else { return }
            if reply != self.currentReply {
                if self.currentReply >= 0 {
                    // 前の返答がまだ鳴っていれば止めて新しい返答に替える
                    self.generation += 1
                    self.player.stop()
                    self.player.play()
                    self.finishReply(interrupted: true)
                }
                self.currentReply = reply
                self.minReply = reply
                self.scheduledFrames = 0
                self.playedFrames = 0
                // stop() で player の時刻は 0 に戻る。止まっていた player の最初の音は「すぐ」鳴る
                self.replyOrigin = self.playerSampleTime().map { max(0, $0) } ?? 0
                self.replyEnded = false
                self.emit(.remoteStart, reply: reply)
            } else if let now = self.playerSampleTime(), now > self.replyOrigin + self.scheduledFrames {
                // 予約分を鳴らし終えて待っていた（TTS の到着が遅れた）。player の時刻は無音の間も進むので、その分ずらす
                self.replyOrigin = now - self.scheduledFrames
            }
            self.scheduledFrames += AVAudioFramePosition(frames)
            self.pendingBuffers += 1
            let gen = self.generation
            self.player.scheduleBuffer(buffer, completionCallbackType: .dataPlayedBack) { [weak self] _ in
                guard let self else { return }
                self.queue.async {
                    guard gen == self.generation, reply == self.currentReply else { return }
                    self.pendingBuffers -= 1
                    self.playedFrames += AVAudioFramePosition(frames)
                    if self.replyEnded && self.pendingBuffers == 0 { self.finishReply(interrupted: false) }
                }
            }
            if !self.player.isPlaying { self.player.play() }
        }
    }

    func endOfReply(reply: Int32) {
        queue.async {
            guard reply == self.currentReply else { return }
            self.replyEnded = true
            if self.pendingBuffers == 0 { self.finishReply(interrupted: false) }
        }
    }

    /// 再生中の返答を止め、その返答の残りの音声は捨てる
    func interrupt(reply: Int32) {
        queue.async {
            if reply >= self.minReply { self.minReply = reply + 1 }
            self.generation += 1
            self.player.stop()
            self.player.play()
            self.finishReply(interrupted: true)
        }
    }

    /// player の今のサンプル時刻（最後に描画した時点）。止まっていれば nil
    private func playerSampleTime() -> AVAudioFramePosition? {
        guard let nodeTime = player.lastRenderTime, let t = player.playerTime(forNodeTime: nodeTime) else { return nil }
        return t.sampleTime
    }

    private func updateLatency() {
        let frames = AVAudioFramePosition(AVAudioSession.sharedInstance().outputLatency * ttsFormat.sampleRate)
        queue.async { self.latencyFrames = frames }
    }

    /// 今の返答の、スピーカーから出た位置（ms）。Cue・表情・口の形の時計はこれ1本。
    /// player の時刻は無音の間も進むので、出力遅延を引いたうえで予約済みの音の終わりで止める。
    /// 返答が無い・まだ鳴っていなければ負の値
    func playbackMs(reply: Int32) -> Float {
        queue.sync {
            guard running, reply == currentReply, let now = playerSampleTime() else { return -1 }
            let frames = min(now - replyOrigin - latencyFrames, scheduledFrames)
            return Float(Double(frames) / ttsFormat.sampleRate * 1000)
        }
    }

    /// queue 上で呼ぶ
    private func finishReply(interrupted: Bool) {
        guard currentReply >= 0 else { return }
        let ms = Float(playedFrames) / Float(ttsFormat.sampleRate) * 1000
        emit(.remoteEnd, reply: currentReply, ms: ms, final: interrupted)
        currentReply = -1
        pendingBuffers = 0
        level = 0
    }

    func stop() {
        let wasRunning: Bool = queue.sync {
            session += 1
            generation += 1
            let r = running
            running = false
            inUtterance = false
            if r { player.stop() }
            finishReply(interrupted: true)
            return r
        }
        guard wasRunning else { return }
        engine.mainMixerNode.removeTap(onBus: 0)
        engine.stop()
        resultsTask?.cancel()
        removeInput()
    }
}

@_cdecl("srdc_voice_start")
public func srdc_voice_start(_ callback: SrdcVoiceCallback?) {
    SrdcVoiceEngine.shared.start(callback: callback)
}

@_cdecl("srdc_voice_stop")
public func srdc_voice_stop() {
    SrdcVoiceEngine.shared.stop()
}

@_cdecl("srdc_voice_enqueue")
public func srdc_voice_enqueue(_ reply: Int32, _ pcm: UnsafePointer<UInt8>, _ length: Int32) {
    SrdcVoiceEngine.shared.enqueue(reply: reply, pcm: pcm, length: Int(length))
}

@_cdecl("srdc_voice_end_of_reply")
public func srdc_voice_end_of_reply(_ reply: Int32) {
    SrdcVoiceEngine.shared.endOfReply(reply: reply)
}

@_cdecl("srdc_voice_interrupt")
public func srdc_voice_interrupt(_ reply: Int32) {
    SrdcVoiceEngine.shared.interrupt(reply: reply)
}

@_cdecl("srdc_voice_playback_ms")
public func srdc_voice_playback_ms(_ reply: Int32) -> Float {
    SrdcVoiceEngine.shared.playbackMs(reply: reply)
}

@_cdecl("srdc_voice_output_level")
public func srdc_voice_output_level() -> Float {
    SrdcVoiceEngine.shared.outputLevel
}
