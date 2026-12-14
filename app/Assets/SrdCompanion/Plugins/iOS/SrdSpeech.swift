import AVFoundation
import Foundation
import os
import UIKit

// SpeechAnalyzerListener.cs から呼ぶ。マイクの音声を SpeechPipeline に流し、出来事を 1 件ずつ JSON（NativeEvent）で
// C# に返す。C# は JsonUtility で読む。
public typealias SrdSpeechCallback = @convention(c) (UnsafePointer<CChar>?) -> Void

// kind は permission、session、model、format、app、listening（listening に状態）、engine（engineRunning に状態）、
// level（levelDb と engineRunning）、partial、final（聞き取っている間の SpeechTranscriber の結果）、turn（話し終えたと
// みなした文）、error。text は人が読む説明か、認識した文字で、状態の判定には使わない。
// C# の SrdSpeechEvent と同じ形。JsonUtility は欠けた欄を既定値にするので、使わない欄も常に入れる。
struct NativeEvent: Encodable {
    var kind: String
    var text = ""
    var listening = false
    var engineRunning = false
    var levelDb = 0.0
}

@_cdecl("SrdSpeech_Start")
public func SrdSpeech_Start(_ callback: SrdSpeechCallback, _ locale: UnsafePointer<CChar>, _ silenceSeconds: Double) {
    SrdSpeech.shared.start(callback: callback, localeIdentifier: String(cString: locale), silenceSeconds: silenceSeconds)
}

// アバターが返答している間は false にする。その間の結果は、次の発話に混ぜない。
@_cdecl("SrdSpeech_SetListening")
public func SrdSpeech_SetListening(_ listening: Int32) {
    SrdSpeech.shared.setListening(listening != 0)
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
    private var feedError: String?
    // 話し終えたかの判定。秒は解析器の時間軸の上の位置。
    private var listening = true
    private var silenceSeconds: Double = 0
    private var finalizedText = ""
    private var volatileText = ""
    private var lastChangeAt = TimeInterval.infinity
    private var latestEnd: Double = 0
    private var ignoreBefore: Double = 0
    // 付け直せない理由が前と同じなら、250ms ごとに同じ出来事を送らない。メインスレッドだけが触る。
    private var lastRestartProblem: String?

    func start(callback: SrdSpeechCallback, localeIdentifier: String, silenceSeconds: Double) {
        self.callback = callback
        self.silenceSeconds = silenceSeconds
        Task {
            do {
                try await run(localeIdentifier: localeIdentifier)
            } catch {
                emit("error", "\(error)")
            }
        }
    }

    private func run(localeIdentifier: String) async throws {
        emit("session", "起動時: \(Self.describe(AVAudioSession.sharedInstance()))")
        emit("permission", "確認中")
        guard await AVAudioApplication.requestRecordPermission() else {
            emit("permission", "拒否された。設定 > SrdCompanion でマイクを許可する")
            return
        }
        emit("permission", "許可された")

        let pipeline = SpeechPipeline { [weak self] kind, text in self?.emit(kind, text) }
        pipeline.onResult = { [weak self] isFinal, text, start, end in
            self?.receive(isFinal: isFinal, text: text, start: start, end: end)
        }
        self.pipeline = pipeline
        try await pipeline.start(localeIdentifier: localeIdentifier)

        let session = AVAudioSession.sharedInstance()
        emit("session", "設定前: \(Self.describe(session))")
        // 音声のセッションはここだけで決める。playAndRecord の既定の出力は受話口なので、返答の声（Unity が鳴らす）が
        // 内蔵スピーカーから出るよう defaultToSpeaker を付ける。Unity の Player Settings の側も同じ向きにそろえてある
        // （ProjectConfig の Prepare IOS For Recording と Force IOS Speakers When Recording）。
        try session.setCategory(.playAndRecord, mode: .spokenAudio, options: [.defaultToSpeaker])
        try session.setActive(true, options: .notifyOthersOnDeactivation)
        emit("session", "設定後: \(Self.describe(session))")
        await MainActor.run {
            observe(session)
        }

        while true {
            // エンジンの付け直しの規則はここだけに置く。止まる理由（音声の構成の変更、経路の変更、割り込み、バックグラウンドから
            // の復帰）ごとに通知の来方と時点が違い、通知ごとに分岐して待つ形では取りこぼした（ビルド 336）。
            await MainActor.run {
                restartEngineIfStopped("定期の確認")
            }
            try await Task.sleep(for: .milliseconds(250))
            finishTurnIfSilent()
            lock.lock()
            let level = peak > 0 ? 20 * log10(peak) : -160
            let error = feedError
            peak = 0
            feedError = nil
            lock.unlock()
            emit(NativeEvent(kind: "level", engineRunning: engine.isRunning, levelDb: Double(level)))
            if let error {
                emit("error", error)
            }
        }
    }

    // 前面にあってエンジンが止まっていれば、マイクのタップを付け直してエンジンを起動する。メインスレッドで呼ぶ。
    // 付け直しは前面にあるときだけ行う。バックグラウンドでは入力の経路がなくなることがあり、前面に戻ったときに経路も形式も
    // 変わる（ビルド 317 では、バックグラウンドで 48000Hz・入力なし、戻ると 24000Hz・内蔵マイクだった）。
    // 入力のノードは形式を変換しないので、タップの形式は、いまの機器の形式（inputFormat）と同じでなければならず、
    // 違うと AVAudioEngine が NSException を投げて落ちる（Swift では捕まえられない）。経路が変わった直後は
    // outputFormat に前の形式が残りうるので、機器の形式を確認してから、それでタップを付ける。
    private func restartEngineIfStopped(_ reason: String) {
        guard UIApplication.shared.applicationState == .active, !engine.isRunning else { return }
        let node = engine.inputNode
        let session = AVAudioSession.sharedInstance()
        node.removeTap(onBus: 0)
        let hardware = node.inputFormat(forBus: 0)
        guard session.isInputAvailable, hardware.sampleRate > 0, hardware.channelCount > 0 else {
            reportRestartProblem("入力の経路を待っている: \(SpeechPipeline.describe(hardware)) \(Self.describe(session))", reason)
            return
        }
        node.installTap(onBus: 0, bufferSize: 4096, format: hardware) { [weak self] buffer, _ in
            self?.feed(buffer)
        }
        if let analyzerFormat = pipeline?.format {
            emit("format", "マイク \(SpeechPipeline.describe(hardware)) → 解析器 \(SpeechPipeline.describe(analyzerFormat))（\(reason)）")
        }
        engine.prepare()
        do {
            try engine.start()
        } catch {
            reportRestartProblem("マイクを始められなかった: \(error)", reason)
            return
        }
        lastRestartProblem = nil
        lock.lock()
        let active = listening
        lock.unlock()
        // 返答の間にエンジンを付け直しても（前面に戻ったときなど）、聞き取りを止めていることは変わらない。
        emit(NativeEvent(kind: "engine", text: "付け直した（\(reason)）", engineRunning: true))
        emit(NativeEvent(kind: "listening", text: "エンジンを付け直した（\(reason)）", listening: active))
    }

    private func reportRestartProblem(_ problem: String, _ reason: String) {
        guard problem != lastRestartProblem else { return }
        lastRestartProblem = problem
        emit(NativeEvent(kind: "engine", text: "\(problem)（\(reason)）", engineRunning: false))
    }

    // 通知はログに出し、付け直しの規則（restartEngineIfStopped）を次の確認を待たずに呼ぶだけにする。
    private func observe(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        center.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("session", "音声の構成が変わった（エンジン \(engine.isRunning ? "running" : "stopped")）: \(Self.describe(session))")
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("audio configuration changed")
            }
        }
        center.addObserver(forName: UIApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("app", "前面に戻った（エンジン \(engine.isRunning ? "running" : "stopped")）: \(Self.describe(session))")
            do {
                try session.setActive(true, options: .notifyOthersOnDeactivation)
            } catch {
                emit("error", "音声のセッションを有効にし直せなかった: \(error)")
            }
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("became active")
            }
        }
        center.addObserver(forName: UIApplication.willResignActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("app", "前面から外れる（エンジン \(engine.isRunning ? "running" : "stopped")）")
        }
        center.addObserver(forName: UIApplication.didEnterBackgroundNotification, object: nil, queue: .main) { [weak self] _ in
            self?.emit("app", "バックグラウンドに回った")
        }
        center.addObserver(forName: AVAudioSession.interruptionNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            let type = (note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
            emit("session", "割り込み\(type == .began ? "が始まった" : "が終わった")")
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("interruption ended")
            }
        }
        // AVAudioEngineConfigurationChange は、入出力の機器のチャンネル数かサンプルレートが変わったときにしか来ない
        // （Apple のドキュメント）。ELF-MN1 をつないだ iPad では、routeConfigurationChange（理由 8）の経路の変更で
        // サンプルレートが変わらないままエンジンが止まった（ビルド 336）。
        center.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            let reason = (note.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt) ?? 0
            emit("session", "経路が変わった（理由 \(reason)、エンジン \(engine.isRunning ? "running" : "stopped")）: \(Self.describe(session))")
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("route changed (reason \(reason))")
            }
        }
    }

    private func feed(_ buffer: AVAudioPCMBuffer) {
        var bufferPeak: Float = 0
        if let samples = buffer.floatChannelData?[0] {
            for i in 0..<Int(buffer.frameLength) {
                bufferPeak = max(bufferPeak, abs(samples[i]))
            }
        }
        do {
            try pipeline?.feed(buffer)
            lock.lock()
            peak = max(peak, bufferPeak)
            lock.unlock()
        } catch {
            lock.lock()
            feedError = "\(error)"
            lock.unlock()
        }
    }

    func setListening(_ value: Bool) {
        let now = pipeline?.fedSeconds ?? 0
        lock.lock()
        listening = value
        // 止めている間に確定した文や、止める前の言いかけは、次の発話に混ぜない。
        finalizedText = ""
        volatileText = ""
        lastChangeAt = .infinity
        ignoreBefore = now
        lock.unlock()
        emit(NativeEvent(kind: "listening", text: "\(value ? "返答が終わった" : "アバターが返答している"): \(Self.describe(AVAudioSession.sharedInstance()))", listening: value))
    }

    // 返答の間（listening が false）と、渡し終えた範囲より前を指す結果は捨て、画面にも出さない。SpeechTranscriber は
    // 止めずに動かし続けるので、捨てないと返答中の声や話しかけが、応答しないまま画面に残る（ビルド 325）。
    private func receive(isFinal: Bool, text: String, start: Double, end: Double) {
        lock.lock()
        guard listening, start >= ignoreBefore else {
            lock.unlock()
            return
        }
        if isFinal {
            finalizedText += text
            volatileText = ""
        } else {
            volatileText = text
        }
        latestEnd = max(latestEnd, end)
        lastChangeAt = ProcessInfo.processInfo.systemUptime
        lock.unlock()
        emit(isFinal ? "final" : "partial", text)
    }

    // SpeechTranscriber は文を確定させる時機を自分で決め、話し終えたかは知らせないので、文字がしばらく
    // 変わらなければ話し終えたとみなす。確定を待たず、途中経過の文字も含めて渡す。
    private func finishTurnIfSilent() {
        lock.lock()
        let text = (finalizedText + volatileText).trimmingCharacters(in: .whitespacesAndNewlines)
        guard listening, !text.isEmpty, ProcessInfo.processInfo.systemUptime - lastChangeAt >= silenceSeconds else {
            lock.unlock()
            return
        }
        finalizedText = ""
        volatileText = ""
        lastChangeAt = .infinity
        // 渡した範囲が後から確定して届いても、次の発話に混ぜない。
        ignoreBefore = latestEnd
        lock.unlock()
        emit("turn", text)
    }

    private static func describe(_ session: AVAudioSession) -> String {
        let inputs = session.currentRoute.inputs.map(\.portType.rawValue).joined(separator: ",")
        let outputs = session.currentRoute.outputs.map(\.portType.rawValue).joined(separator: ",")
        return "\(session.category.rawValue) \(session.mode.rawValue) \(Int(session.sampleRate))Hz inputAvailable=\(session.isInputAvailable) in=[\(inputs)] out=[\(outputs)]"
    }

    private func emit(_ kind: String, _ text: String) {
        emit(NativeEvent(kind: kind, text: text))
    }

    private func emit(_ event: NativeEvent) {
        let kind = event.kind
        let text = event.text
        switch kind {
        case "permission":
            Self.permissionLog.notice("\(text, privacy: .public)")
        case "level":
            Self.audioLog.debug("level: \(event.levelDb, privacy: .public) dB engineRunning=\(event.engineRunning, privacy: .public)")
        case "listening":
            Self.audioLog.notice("listening=\(event.listening, privacy: .public): \(text, privacy: .public)")
        case "engine":
            Self.audioLog.notice("engineRunning=\(event.engineRunning, privacy: .public): \(text, privacy: .public)")
        case "session", "format":
            Self.audioLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        case "partial", "final", "turn":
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
        guard let data = try? JSONEncoder().encode(event), let json = String(data: data, encoding: .utf8) else {
            Self.speechLog.error("出来事を JSON にできなかった: \(kind, privacy: .public)")
            return
        }
        DispatchQueue.main.async {
            json.withCString { callback($0) }
        }
    }
}
