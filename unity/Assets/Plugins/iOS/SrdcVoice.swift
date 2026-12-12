// local モードの音声経路（iOS 26 以降）。
// マイク入力と TTS 音声の再生を同じ AVAudioEngine で受け持ち、入力に voice processing（回り込み除去）を掛ける。
// マイクは SpeechAnalyzer + SpeechTranscriber（ja_JP、途中結果あり）に流す。SpeechTranscriber に対応しない端末
// （シミュレータを含む）では、Apple の文書どおり DictationTranscriber に切り替える。
// 返事の再生は、マイクや音声認識が使えなくても（未許可・非対応・準備失敗）必ず動かす。
// Unity とは C 関数（srdc_voice_*）とコールバック1本でやり取りする。

import AVFoundation
import Foundation
import os
import Speech
import UIKit

/// kind: 1=利用者が話し始めた 2=認識結果 3=相手の声が鳴り始めた 4=相手の声が止んだ 9=エラー
public typealias SrdcVoiceCallback = @convention(c) (Int32, Int32, Float, UnsafePointer<CChar>?, UnsafePointer<CChar>?, Int32) -> Void

enum EventKind: Int32 {
    case userSpeechStart = 1, userText = 2, remoteStart = 3, remoteEnd = 4, error = 9
}

final class SrdcVoiceEngine: @unchecked Sendable {
    static let shared = SrdcVoiceEngine()

    private let queue = DispatchQueue(label: "srdc.voice")
    /// メディアサービスのリセット後は player と一緒に作り直す（Apple の指示どおり。古いオーディオのオブジェクトは使えない）
    private var engine = AVAudioEngine()
    private var player = AVAudioPlayerNode()
    private let ttsFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48000, channels: 1, interleaved: false)!
    private var callback: SrdcVoiceCallback?
    /// start ごとに増やす。古い start の続きや古い認識結果を捨てるため（queue 上で読み書き）
    private var session = 0
    private var running = false

    // 認識
    private var analyzer: SpeechAnalyzer?
    private var transcriber: (any SpeechModule)?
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
    private var playedFrames: AVAudioFramePosition = 0
    private var replyEnded = false
    private var pendingBuffers = 0
    private var generation = 0
    private var level: Float = 0
    /// マイクの入力の大きさ（0〜1）。画面のマイク表示用。音の中身は外に出さない
    private var micLevel: Float = 0
    /// 利用者がマイクを切った（画面のマイクボタン）。オーディオのスレッドから読むのでロックで守る
    private let mutedState = OSAllocatedUnfairLock(initialState: false)

    /// マイクを切る・戻す。切っている間は認識に流さず、入力の大きさも 0 にする（再生は続ける）
    func setMuted(_ muted: Bool) {
        mutedState.withLock { $0 = muted }
        if muted { queue.async { self.micLevel = 0 } }
    }

    var outputLevel: Float { queue.sync { level } }
    var inputLevel: Float { queue.sync { micLevel } }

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
        let transcriber: any SpeechModule
        let analyzer: SpeechAnalyzer
        let format: AVAudioFormat?
        /// 選んだモジュールの結果を（文字列, 確定か）で順に渡す
        let readResults: @Sendable (_ onResult: @escaping (String, Bool) -> Void) async throws -> Void
    }

    /// 声の入力（マイク→認識）の準備。使えなければ理由をエラーで知らせて nil（再生はそれでも動かす）
    private func prepareRecognition() async -> Recognition? {
        guard await AVAudioApplication.requestRecordPermission() else {
            emit(.error, text: "マイクが許可されていないので、声の入力は使えない（返事の声は鳴る）")
            return nil
        }
        let auth = await withCheckedContinuation { c in SFSpeechRecognizer.requestAuthorization { c.resume(returning: $0) } }
        guard auth == .authorized else {
            emit(.error, text: "音声認識が許可されていないので、声の入力は使えない（返事の声は鳴る）")
            return nil
        }
        // モジュールは準備の時に1回だけ選ぶ。SpeechTranscriber を使えない端末では、Apple の文書
        // （SpeechTranscriber の "Check device support"）にあるとおり DictationTranscriber を使う
        let ja = Locale(identifier: "ja_JP")
        let transcriber: any SpeechModule
        let readResults: @Sendable (_ onResult: @escaping (String, Bool) -> Void) async throws -> Void
        if SpeechTranscriber.isAvailable {
            guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: ja) else {
                emit(.error, text: "ja_JP の音声認識に対応していない（返事の声は鳴る）")
                return nil
            }
            let t = SpeechTranscriber(locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults], attributeOptions: [])
            transcriber = t
            readResults = { onResult in
                for try await result in t.results { onResult(String(result.text.characters), result.isFinal) }
            }
        } else {
            guard let locale = await DictationTranscriber.supportedLocale(equivalentTo: ja) else {
                emit(.error, text: "ja_JP の音声認識に対応していない（返事の声は鳴る）")
                return nil
            }
            let t = DictationTranscriber(locale: locale, preset: .progressiveShortDictation)
            transcriber = t
            readResults = { onResult in
                for try await result in t.results { onResult(String(result.text.characters), result.isFinal) }
            }
        }
        do {
            if let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) {
                try await request.downloadAndInstall()
            }
            let analyzer = SpeechAnalyzer(modules: [transcriber])
            let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber])
            return Recognition(transcriber: transcriber, analyzer: analyzer, format: format, readResults: readResults)
        } catch {
            emit(.error, text: "音声認識を準備できない: \(error.localizedDescription)（返事の声は鳴る）")
            return nil
        }
    }

    /// 返事の再生をすぐ始める。声の入力（許可ダイアログ、初回の認識モデルの取得を含む）は裏で準備し、
    /// 返事が鳴っていない時にエンジンへつなぐ。許可が無い・準備に失敗しても再生は止めない
    private func startAsync(session id: Int) async {
        do {
            // カテゴリは .playback で始め、声の入力をつなぐ時に1回だけ .playAndRecord へ切り替える。以後は戻さない
            let session = AVAudioSession.sharedInstance()
            if session.category != .playAndRecord { try session.setCategory(.playback, mode: .spokenAudio) }
            try session.setActive(true)

            if player.engine == nil { engine.attach(player) }
            engine.connect(player, to: engine.mainMixerNode, format: ttsFormat)
            engine.mainMixerNode.removeTap(onBus: 0)
            engine.mainMixerNode.installTap(onBus: 0, bufferSize: 1024, format: nil) { [weak self] buffer, _ in
                self?.measure(buffer)
            }
            guard isCurrent(id) else {
                engine.mainMixerNode.removeTap(onBus: 0)
                return
            }
            engine.prepare()
            try engine.start()
            player.play()
            queue.sync { self.running = true }
            updateLatency()
            observeSession()
        } catch {
            emit(.error, text: "音声の開始に失敗: \(error.localizedDescription)")
            return
        }

        guard let r = await prepareRecognition(), isCurrent(id) else { return }
        do {
            let (stream, continuation) = AsyncStream<AnalyzerInput>.makeStream()
            try await r.analyzer.prepareToAnalyze(in: r.format)
            try await r.analyzer.start(inputSequence: stream)
            queue.async {
                guard id == self.session, self.running else {
                    continuation.finish()
                    Task { try? await r.analyzer.finalizeAndFinishThroughEndOfInput() }
                    return
                }
                self.pendingInput = PendingInput(recognition: r, continuation: continuation, session: id)
                self.attachInputIfIdle()
            }
        } catch {
            emit(.error, text: "声の入力を始められない: \(error.localizedDescription)（返事の声は鳴る）")
        }
    }

    private struct PendingInput {
        let recognition: Recognition
        let continuation: AsyncStream<AnalyzerInput>.Continuation
        let session: Int
    }
    /// 準備ができて、つなぐのを待っている声の入力（queue 上で読み書き）
    private var pendingInput: PendingInput?

    /// queue 上で呼ぶ。返事が鳴っていなければ、エンジンを止めて voice processing 付きの入力をつなぎ、また動かす
    /// （VP の切替はエンジン停止中に行う。鳴っている返事は切らない）
    private func attachInputIfIdle() {
        guard let p = pendingInput, p.session == session, running, currentReply < 0 else { return }
        pendingInput = nil
        let r = p.recognition
        do {
            engine.stop()
            let session = AVAudioSession.sharedInstance()
            if session.category != .playAndRecord {
                try session.setCategory(.playAndRecord, mode: .default, options: [.defaultToSpeaker, .allowBluetoothA2DP])
            }
            try session.setActive(true)
            // 入力に voice processing を掛ける（自分の声を認識に入れない）
            let input = engine.inputNode
            try input.setVoiceProcessingEnabled(true)
            engine.connect(player, to: engine.mainMixerNode, format: ttsFormat)
            analyzerFormat = r.format
            // 入力形式が無効（前面に戻った直後など）なら、再生だけで動かし、経路・構成の変化の通知で試し直す
            guard installInputTap() else {
                pendingInput = p
                engine.prepare()
                try engine.start()
                player.play()
                return
            }
            tapInstalled = true
            usesInput = true
            transcriber = r.transcriber
            analyzer = r.analyzer
            inputContinuation = p.continuation
            engine.prepare()
            try engine.start()
            player.play()
            updateLatency()
            let id = p.session
            resultsTask = Task { [weak self] in
                do {
                    try await r.readResults { text, isFinal in
                        self?.onResult(text: text, isFinal: isFinal, session: id)
                    }
                } catch {
                    if self?.isCurrent(id) == true, !Task.isCancelled {
                        self?.emit(.error, text: "認識が止まった: \(error.localizedDescription)")
                    }
                }
            }
        } catch {
            emit(.error, text: "声の入力を始められない: \(error.localizedDescription)（返事の声は鳴る）")
            if inputContinuation == nil { p.continuation.finish() }
            removeInput()
            // 再生だけで動かし直す（カテゴリは戻さない）
            engine.connect(player, to: engine.mainMixerNode, format: ttsFormat)
            if (try? engine.start()) != nil { player.play() }
        }
    }

    private var sessionObservers: [NSObjectProtocol] = []

    /// 出力先の変更で遅延を取り直す。割り込み（着信、Siri など）の終わりと構成の変化では、Apple の推奨どおりエンジンを動かし直す
    private func observeSession() {
        guard sessionObservers.isEmpty else { return }
        let nc = NotificationCenter.default
        sessionObservers.append(nc.addObserver(forName: AVAudioSession.routeChangeNotification, object: nil, queue: nil) { [weak self] _ in
            self?.updateLatency()
            self?.retryInput()
        })
        sessionObservers.append(nc.addObserver(forName: AVAudioSession.interruptionNotification, object: nil, queue: nil) { [weak self] note in
            guard let raw = note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt,
                  AVAudioSession.InterruptionType(rawValue: raw) == .ended else { return }
            self?.resume()
        })
        sessionObservers.append(nc.addObserver(forName: .AVAudioEngineConfigurationChange, object: nil, queue: nil) { [weak self] note in
            guard let self, (note.object as? AVAudioEngine) === self.engine else { return }
            self.resume()
        })
        sessionObservers.append(nc.addObserver(forName: AVAudioSession.mediaServicesWereResetNotification, object: nil, queue: nil) { [weak self] _ in
            self?.rebuildAfterReset()
        })
    }

    /// マイクのタップが付いているか（queue 上で読み書き）
    private var tapInstalled = false

    /// queue 上で呼ぶ。今の入力形式が有効なら、古いタップを外して今の形式で付け直す（経路の変化で
    /// サンプルレートが変わることがあるため）。前面に戻った直後などは入力の経路がまだ無く形式が 0 Hz / 0 ch になり、
    /// そのまま付けると AVFAudio が例外で落ちるので、その時は付けずに false を返す
    private func installInputTap() -> Bool {
        let input = engine.inputNode
        input.removeTap(onBus: 0)
        let hardware = input.inputFormat(forBus: 0)
        let micFormat = input.outputFormat(forBus: 0)
        guard hardware.sampleRate > 0, hardware.channelCount > 0, micFormat.sampleRate > 0, micFormat.channelCount > 0 else {
            return false
        }
        converter = nil
        if let format = analyzerFormat, format != micFormat {
            converter = AVAudioConverter(from: micFormat, to: format)
        }
        input.installTap(onBus: 0, bufferSize: 2048, format: micFormat) { [weak self] buffer, _ in
            guard let self, !self.mutedState.withLock({ $0 }) else { return }
            self.measureInput(buffer)
            self.feed(buffer)
        }
        return true
    }

    /// 入力形式が無効で付けられなかったタップや、待っていた声の入力を、もう一度つなぎにいく
    private func retryInput() {
        queue.async {
            if self.usesInput, !self.tapInstalled { self.tapInstalled = self.installInputTap() }
            self.attachInputIfIdle()
        }
    }

    /// メディアサービスがリセットされたら、Apple の指示どおりオーディオのオブジェクト（エンジンと player）を
    /// 捨てて作り直す。作り直しは常に行い、動いていた時だけ始め直す
    private func rebuildAfterReset() {
        let (wasRunning, cb): (Bool, SrdcVoiceCallback?) = queue.sync { (running, callback) }
        stop()
        queue.sync {
            engine = AVAudioEngine()
            player = AVAudioPlayerNode()
            usesInput = false
            tapInstalled = false
        }
        if wasRunning { start(callback: cb) }
    }

    private func resume() {
        queue.async {
            guard self.running, !self.engine.isRunning else { return }
            try? AVAudioSession.sharedInstance().setActive(true)
            // 構成の変化で入力の形式が変わっていることがある。古い形式のタップのまま動かすと落ちるので付け直す
            if self.usesInput { self.tapInstalled = self.installInputTap() }
            self.engine.prepare()
            if (try? self.engine.start()) != nil { self.player.play() }
            self.updateLatency()
            self.attachInputIfIdle()
        }
    }

    /// 声の入力を外す（入力ノードを使っていないときは触らない）
    private func removeInput() {
        if usesInput {
            engine.inputNode.removeTap(onBus: 0)
            try? engine.inputNode.setVoiceProcessingEnabled(false)
        }
        usesInput = false
        tapInstalled = false
        queue.async { self.micLevel = 0 }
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

    private func measureInput(_ buffer: AVAudioPCMBuffer) {
        guard let data = buffer.floatChannelData?[0] else { return }
        let n = Int(buffer.frameLength)
        if n == 0 { return }
        var sum: Float = 0
        for i in 0..<n { sum += data[i] * data[i] }
        let rms = (sum / Float(n)).squareRoot()
        queue.async { self.micLevel = min(1, rms * 8) }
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
                    if self.replyEnded && self.pendingBuffers == 0 {
                        self.finishReply(interrupted: false)
                        self.attachInputIfIdle()
                    }
                }
            }
            if !self.player.isPlaying { self.player.play() }
        }
    }

    func endOfReply(reply: Int32) {
        queue.async {
            guard reply == self.currentReply else { return }
            self.replyEnded = true
            if self.pendingBuffers == 0 {
                self.finishReply(interrupted: false)
                self.attachInputIfIdle()
            }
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
            if let p = pendingInput {
                pendingInput = nil
                p.continuation.finish()
                Task { try? await p.recognition.analyzer.finalizeAndFinishThroughEndOfInput() }
            }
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

@_cdecl("srdc_voice_input_level")
public func srdc_voice_input_level() -> Float {
    SrdcVoiceEngine.shared.inputLevel
}

@_cdecl("srdc_voice_output_level")
public func srdc_voice_output_level() -> Float {
    SrdcVoiceEngine.shared.outputLevel
}

// MARK: アプリの準備と状態

/// kind: 0=許可の要求が済んだ 1=バックグラウンドに入った 2=前面に戻る
public typealias SrdcAppCallback = @convention(c) (Int32) -> Void

private var appObservers: [NSObjectProtocol] = []

/// 起動時に接続より前に1回だけ呼ぶ。マイクと音声認識の許可を求め（済んでいればすぐ返る）、済んだら 0 を返す。
/// バックグラウンド入り（1）と前面復帰（2）はメインスレッドで知らせる
@_cdecl("srdc_app_prepare")
public func srdc_app_prepare(_ callback: SrdcAppCallback?) {
    guard let callback else { return }
    DispatchQueue.main.async {
        if appObservers.isEmpty {
            let nc = NotificationCenter.default
            appObservers.append(nc.addObserver(forName: UIApplication.didEnterBackgroundNotification, object: nil, queue: .main) { _ in callback(1) })
            appObservers.append(nc.addObserver(forName: UIApplication.willEnterForegroundNotification, object: nil, queue: .main) { _ in callback(2) })
        }
    }
    Task {
        // 断られても続ける（返事の再生は許可なしで動く）
        if await AVAudioApplication.requestRecordPermission() {
            _ = await withCheckedContinuation { c in SFSpeechRecognizer.requestAuthorization { c.resume(returning: $0) } }
        }
        callback(0)
    }
}
