import AVFoundation
import Foundation
import os
import UIKit

// TranscriptionView.cs から呼ぶ。マイクの音声を SpeechPipeline に流し、出来事を (種類, 文字) の組で C# に返す。
// 種類は permission、session、model、format、listening、level（"音量 dB|渡した秒数|タップの回数|AnalyzerInput の回数|エンジンの状態"）、
// delay（5 秒ごと。結果が指す音声を渡してから結果が届くまでの秒数）、partial、final、error。
public typealias SrdSpeechCallback = @convention(c) (UnsafePointer<CChar>?, UnsafePointer<CChar>?) -> Void

@_cdecl("SrdSpeech_Start")
public func SrdSpeech_Start(_ callback: SrdSpeechCallback, _ locale: UnsafePointer<CChar>) {
    SrdSpeech.shared.start(callback: callback, localeIdentifier: String(cString: locale))
}

final class SrdSpeech: @unchecked Sendable {
    static let shared = SrdSpeech()
    // 端末のシステムログ（Console や log stream）で、subsystem と category を絞って読めるようにする。
    private static let permissionLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "permission")
    private static let audioLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "audio")
    private static let speechLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "speech")

    private var callback: SrdSpeechCallback?
    private let engine = AVAudioEngine()
    private var pipeline: SpeechPipeline?

    // 以下はマイクのスレッドと、画面へ知らせるループの両方が触るので、lock の中で触る。
    private let lock = NSLock()
    private var peak: Float = 0
    private var fedSeconds: Double = 0
    private var feedError: String?
    private var tapCount = 0
    private var inputCount = 0
    private var partialDelays: [Double] = []
    private var finalDelays: [Double] = []

    func start(callback: SrdSpeechCallback, localeIdentifier: String) {
        self.callback = callback
        Task {
            do {
                try await run(localeIdentifier: localeIdentifier)
            } catch {
                emit("error", "\(error)")
            }
        }
    }

    private func run(localeIdentifier: String) async throws {
        emit("session", "at launch: \(Self.describe(AVAudioSession.sharedInstance()))")
        emit("permission", "waiting")
        guard await AVAudioApplication.requestRecordPermission() else {
            emit("permission", "DENIED - allow Microphone in Settings > SrdCompanion")
            return
        }
        emit("permission", "granted")

        let pipeline = SpeechPipeline { [weak self] kind, text in self?.emit(kind, text) }
        pipeline.onDelay = { [weak self] isFinal, seconds in
            guard let self else { return }
            lock.lock()
            if isFinal { finalDelays.append(seconds) } else { partialDelays.append(seconds) }
            lock.unlock()
        }
        self.pipeline = pipeline
        try await pipeline.start(localeIdentifier: localeIdentifier)

        let session = AVAudioSession.sharedInstance()
        emit("session", "before: \(Self.describe(session))")
        try session.setCategory(.playAndRecord, mode: .spokenAudio)
        try session.setActive(true, options: .notifyOthersOnDeactivation)
        emit("session", "after: \(Self.describe(session))")
        await MainActor.run {
            observe(session)
            restartEngine("start")
        }

        var tick = 0
        while true {
            try await Task.sleep(for: .milliseconds(250))
            tick += 1
            // 5 秒ごとに、その間に届いた結果の遅れをまとめて出す（結果ごとに出すとログが多すぎる）。
            if tick % 20 == 0 {
                lock.lock()
                let partials = partialDelays
                let finals = finalDelays
                partialDelays = []
                finalDelays = []
                lock.unlock()
                emit("delay", "partial \(Self.summarize(partials))  final \(Self.summarize(finals))")
            }
            lock.lock()
            let level = peak > 0 ? 20 * log10(peak) : -160
            let seconds = fedSeconds
            let error = feedError
            let taps = tapCount
            let inputs = inputCount
            peak = 0
            feedError = nil
            lock.unlock()
            let running = engine.isRunning ? "running" : "stopped"
            emit("level", String(format: "%.0f|%.1f", level, seconds) + "|\(taps)|\(inputs)|\(running)")
            if let error {
                emit("error", error)
            }
        }
    }

    // マイクのタップを付け直してエンジンを起動する。メインスレッドで呼ぶ。
    // 入力のノードは形式を変換しないので、タップの形式は、いまの機器の形式（inputFormat）と同じでなければならず、
    // 違うと AVAudioEngine が NSException を投げて落ちる（Swift では捕まえられない）。経路が変わった直後は
    // outputFormat に前の形式が残りうるので、機器の形式を確かめてから、それでタップを付ける。
    private func restartEngine(_ reason: String) {
        let node = engine.inputNode
        let session = AVAudioSession.sharedInstance()
        if engine.isRunning {
            engine.stop()
            emit("listening", "engine stopped (\(reason))")
        }
        node.removeTap(onBus: 0)
        let hardware = node.inputFormat(forBus: 0)
        guard session.isInputAvailable, hardware.sampleRate > 0, hardware.channelCount > 0 else {
            emit("listening", "waiting for an audio input (\(reason)): \(SpeechPipeline.describe(hardware)) \(Self.describe(session))")
            return
        }
        node.installTap(onBus: 0, bufferSize: 4096, format: hardware) { [weak self] buffer, _ in
            self?.feed(buffer)
        }
        if let analyzerFormat = pipeline?.format {
            emit("format", "mic \(SpeechPipeline.describe(hardware)) -> analyzer \(SpeechPipeline.describe(analyzerFormat)) (\(reason))")
        }
        engine.prepare()
        do {
            try engine.start()
            emit("listening", "open (\(reason))")
        } catch {
            emit("error", "starting the microphone failed (\(reason)): \(error)")
        }
    }

    // 付け直しは、アプリが前面にあるときだけ行う。背景では入力の経路がなくなることがあり、前面に戻ったときに
    // 経路も形式も変わる（ビルド 317 では、背景で 48000Hz・入力なし、戻ると 24000Hz・内蔵マイクだった）。
    private func observe(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        center.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main) { [weak self] _ in
            guard let self else { return }
            MainActor.assumeIsolated {
                if UIApplication.shared.applicationState == .active {
                    self.restartEngine("audio configuration changed")
                } else {
                    self.emit("listening", "audio configuration changed while not active; restarting on return")
                }
            }
        }
        center.addObserver(forName: UIApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("app", "became active (engine \(engine.isRunning ? "running" : "stopped")): \(Self.describe(session))")
            do {
                try session.setActive(true, options: .notifyOthersOnDeactivation)
            } catch {
                emit("error", "reactivating the audio session failed: \(error)")
            }
            if !engine.isRunning {
                restartEngine("became active")
            }
        }
        center.addObserver(forName: UIApplication.willResignActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("app", "resigning active (engine \(engine.isRunning ? "running" : "stopped"))")
        }
        center.addObserver(forName: UIApplication.didEnterBackgroundNotification, object: nil, queue: .main) { [weak self] _ in
            self?.emit("app", "entered background")
        }
        center.addObserver(forName: AVAudioSession.interruptionNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            let type = (note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
            emit("session", "interruption \(type == .began ? "began" : "ended")")
            MainActor.assumeIsolated {
                if type == .ended, UIApplication.shared.applicationState == .active, !self.engine.isRunning {
                    self.restartEngine("interruption ended")
                }
            }
        }
        center.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: .main) { [weak self] note in
            let reason = (note.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt) ?? 0
            self?.emit("session", "route changed (reason \(reason)): \(Self.describe(session))")
        }
    }

    private func feed(_ buffer: AVAudioPCMBuffer) {
        lock.lock()
        tapCount += 1
        lock.unlock()
        var bufferPeak: Float = 0
        if let samples = buffer.floatChannelData?[0] {
            for i in 0..<Int(buffer.frameLength) {
                bufferPeak = max(bufferPeak, abs(samples[i]))
            }
        }
        do {
            let seconds = try pipeline?.feed(buffer) ?? 0
            lock.lock()
            inputCount = pipeline?.inputCount ?? 0
            peak = max(peak, bufferPeak)
            fedSeconds += seconds
            lock.unlock()
        } catch {
            lock.lock()
            feedError = "\(error)"
            lock.unlock()
        }
    }

    // 件数と、最小・中央・最大の秒数。
    private static func summarize(_ delays: [Double]) -> String {
        guard !delays.isEmpty else { return "n=0" }
        let sorted = delays.sorted()
        return String(format: "n=%d min %.2f s med %.2f s max %.2f s", sorted.count, sorted[0], sorted[sorted.count / 2], sorted[sorted.count - 1])
    }

    private static func describe(_ session: AVAudioSession) -> String {
        let inputs = session.currentRoute.inputs.map(\.portType.rawValue).joined(separator: ",")
        let outputs = session.currentRoute.outputs.map(\.portType.rawValue).joined(separator: ",")
        return "\(session.category.rawValue) \(session.mode.rawValue) \(Int(session.sampleRate))Hz inputAvailable=\(session.isInputAvailable) in=[\(inputs)] out=[\(outputs)]"
    }

    private func emit(_ kind: String, _ text: String) {
        switch kind {
        case "permission":
            Self.permissionLog.notice("\(text, privacy: .public)")
        case "level":
            Self.audioLog.debug("level: \(text, privacy: .public)")
        case "session", "format", "listening":
            Self.audioLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        case "partial", "final":
            // 認識した文字は話した内容そのものなので、中身は private にし、長さだけを出す。
            Self.speechLog.notice("\(kind, privacy: .public): \(text.count, privacy: .public) chars \(text, privacy: .private)")
        case "error":
            Self.speechLog.error("\(text, privacy: .public)")
        default:
            Self.speechLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        }
        guard let callback else { return }
        // C# のコールバックは、Unity のプレイヤーループが回っているメインスレッドからだけ呼ぶ。Swift のタスクの
        // スレッドから直接呼んでいたビルド 314 は、その経路（タスクのスレッドから C の文字列を渡して UnityFramework に
        // 入る所）で番地 0 を踏んで落ちていた。Unity の文書は、ほかのスレッドからの呼び出しを保証していない。
        DispatchQueue.main.async {
            kind.withCString { k in
                text.withCString { t in callback(k, t) }
            }
        }
    }
}
