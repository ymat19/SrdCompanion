import AVFoundation
import Foundation
import os

// TranscriptionView.cs から呼ぶ。マイクの音声を SpeechPipeline に流し、出来事を (種類, 文字) の組で C# に返す。
// 種類は permission、session、model、format、listening、level（"音量 dB|渡した秒数|タップの回数|AnalyzerInput の回数|エンジンの状態"）、
// partial、final、error。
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
        self.pipeline = pipeline
        try await pipeline.start(localeIdentifier: localeIdentifier)

        let session = AVAudioSession.sharedInstance()
        emit("session", "before: \(Self.describe(session))")
        try session.setCategory(.playAndRecord, mode: .spokenAudio)
        try session.setActive(true, options: .notifyOthersOnDeactivation)
        emit("session", "after: \(Self.describe(session))")
        observe(session)

        try startEngine()

        while true {
            try await Task.sleep(for: .milliseconds(250))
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

    // inputNode の形式は、セッションを有効にした後で、そのときの経路に合わせて決まる。経路や構成が変わると
    // AVAudioEngine は止まるので、そのたびにここから付け直す。
    private func startEngine() throws {
        let node = engine.inputNode
        node.removeTap(onBus: 0)
        let micFormat = node.outputFormat(forBus: 0)
        if let analyzerFormat = pipeline?.format {
            emit("format", "mic \(SpeechPipeline.describe(micFormat)) -> analyzer \(SpeechPipeline.describe(analyzerFormat))")
        }
        guard micFormat.sampleRate > 0, micFormat.channelCount > 0 else {
            emit("error", "microphone has no input format (\(SpeechPipeline.describe(micFormat)))")
            return
        }
        node.installTap(onBus: 0, bufferSize: 4096, format: micFormat) { [weak self] buffer, _ in
            self?.feed(buffer)
        }
        engine.prepare()
        try engine.start()
        emit("listening", "open")
    }

    private func observe(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        center.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: nil) { [weak self] _ in
            guard let self else { return }
            emit("listening", "restarting after an audio configuration change")
            do {
                try startEngine()
            } catch {
                emit("error", "restarting the microphone failed: \(error)")
            }
        }
        center.addObserver(forName: AVAudioSession.interruptionNotification, object: session, queue: nil) { [weak self] note in
            let type = (note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
            self?.emit("session", "interruption \(type == .began ? "began" : "ended")")
        }
        center.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: nil) { [weak self] note in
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
        kind.withCString { k in
            text.withCString { t in callback(k, t) }
        }
    }
}
