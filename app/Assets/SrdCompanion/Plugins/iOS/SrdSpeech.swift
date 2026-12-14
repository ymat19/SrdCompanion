import AVFoundation
import Foundation
import os
import UIKit

// SpeechAnalyzerListener.cs から呼ぶ。マイクの音声を SpeechPipeline に流し、出来事を 1 件ずつ JSON（NativeEvent）で
// C# に返す。C# は JsonUtility で読む。
public typealias SrdSpeechCallback = @convention(c) (UnsafePointer<CChar>?) -> Void

// kind は permission、session、model、format、app、listening（listening に状態）、engine（engineRunning に状態）、
// level（levelDb と engineRunning）、partial、final（聞き取っている間の SpeechTranscriber の結果）、turn（話し終えたと
// みなした文）、voiceProcessing（エンジンを付け直すたびの voice processing の状態と、無効なら理由）、discarded（返答の間に捨てた結果の
// 件数と文字数、その間の level の最大。聞き取りに戻したあとに遅れて届いた確定は、届くたびに 1 行）、echoCancelledInput、error。text は人が読む説明か、認識した文字で、状態の判定には使わない。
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
    // voice processing を外せなかったときに作り直すので var。メインスレッドだけが触る。
    private var engine = AVAudioEngine()
    private var configurationObserver: NSObjectProtocol?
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
    // 返答の間（listening が false）に捨てた結果と、その間の level の最大。返答の声がマイクに残っているかを、
    // 聞き取りに戻すときに 1 行で出す。SpeechTranscriber の確定は遅れて届くので、返答の間には、止める前の利用者の
    // 発話の確定も届く。これは返答の声ではないので、止めた位置より前に終わる範囲の結果は、別に数える（Earlier）。
    private var discardedPartials = 0
    private var discardedPartialChars = 0
    private var discardedFinals = 0
    private var discardedFinalChars = 0
    private var discardedEarlier = 0
    private var discardedEarlierChars = 0
    private var maxLevelWhileStopped: Float = -160
    // 直前に聞き取りを止めていた区間（解析器の時間軸の秒）。聞き取りに戻したあとに遅れて届く確定が、この区間に
    // 掛かっていれば、返答の間の音声の結果として、届くたびにログに出す。
    private var stoppedFrom: Double = 0
    private var stoppedUntil: Double = 0
    // 付け直せない理由が前と同じなら、250ms ごとに同じ出来事を送らない。メインスレッドだけが触る。
    private var lastRestartProblem: String?
    // 内蔵の経路で、voice processing を有効にしたまま入力の形式が 0 の状態が続いたら、外して始める。メインスレッドだけが触る。
    // 3 秒は、経路が変わった直後の一時的な 0 を待つ長さ。入れる前のビルドの Sentry のログ（2026-12-15 までの 30 日）では、
    // 前面への復帰や経路の変更から付け直しまでが 1 秒以内で、「入力の経路を待っている」は 1 件も出ていない。
    private static let voiceProcessingWaitSeconds: TimeInterval = 3
    private var voiceWaitStartedAt: TimeInterval?
    // voice processing をやめた理由。有効にできない、有効にすると始められない、形式が 0 のまま、内蔵でない経路で外した、の
    // どれでも入れる。nil でなければ試さない。機器の抜き差しの通知で nil に戻す。
    private var voiceDropReason: String?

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
        try Self.applyCategory(session)
        try session.setActive(true, options: .notifyOthersOnDeactivation)
        emit("session", "設定後: \(Self.describe(session))")
        if #available(iOS 18.2, *) {
            emit("echoCancelledInput", "isEchoCancelledInputAvailable=\(session.isEchoCancelledInputAvailable)")
        }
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
            if !listening {
                maxLevelWhileStopped = max(maxLevelWhileStopped, level)
            }
            peak = 0
            feedError = nil
            lock.unlock()
            let running = await MainActor.run { engine.isRunning }
            emit(NativeEvent(kind: "level", engineRunning: running, levelDb: Double(level)))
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
        guard UIApplication.shared.applicationState == .active else {
            // バックグラウンドにいた時間を、待った時間に数えない。
            voiceWaitStartedAt = nil
            return
        }
        guard !engine.isRunning else { return }
        var node = engine.inputNode
        let session = AVAudioSession.sharedInstance()
        node.removeTap(onBus: 0)
        // voice processing を試すのは、入力が内蔵マイクで出力が内蔵スピーカーの経路だけ。ほかの経路（USB、HDMI、イヤホン、
        // Bluetooth）で使えるかは Apple の文書で確認できておらず、ELF-MN1 をつないだ会話を、入れる前と同じ動きのままにする。
        // 受話口（builtInReceiver）も試さない。defaultToSpeaker を付けているので、返答の声が受話口から出るのは意図した
        // 経路ではなく、そこで有効にしたままにすると、声が受話口から出る状態を保つことになる。
        // 経路の入力か出力が空のあいだ（バックグラウンドから戻った直後など）は、どの経路かをまだ言えないので、
        // 有効にも外しもしない。
        // やめる規則は 1 つ: うまくいかなければ外して始め（入れる前と同じ動き）、理由を voiceDropReason に覚えて、機器が
        // 抜き差しされるまで試さない。覚えないと、外すことや設定を戻すこと自体が起こす経路の変更で、試すことを繰り返す。
        let route = Self.voiceRoute(session)
        if route.settled, !route.builtIn, node.isVoiceProcessingEnabled {
            voiceDropReason = "この経路では試さない（\(route.text)）"
            dropVoiceProcessing(session, reason)
            node = engine.inputNode
        } else if route.builtIn, voiceDropReason == nil, !node.isVoiceProcessingEnabled {
            do {
                // 有効にすると入力の形式が変わりうるので、機器の形式を読む前に行う。
                try node.setVoiceProcessingEnabled(true)
            } catch {
                voiceDropReason = "有効にできなかった: \(error)"
            }
        }
        if !attachTap(node, session, reason) {
            // 3 秒を数えるのは、内蔵の経路で有効にしているときだけ。それ以外は、入れる前と同じく、経路が使えるように
            // なるのを待つだけ。
            guard route.builtIn, node.isVoiceProcessingEnabled else {
                voiceWaitStartedAt = nil
                return
            }
            let now = ProcessInfo.processInfo.systemUptime
            let started = voiceWaitStartedAt ?? now
            voiceWaitStartedAt = started
            guard now - started >= Self.voiceProcessingWaitSeconds else { return }
            voiceDropReason = "有効にすると入力の形式が \(Int(Self.voiceProcessingWaitSeconds)) 秒 0 のままだった"
            dropVoiceProcessing(session, reason)
            node = engine.inputNode
            guard attachTap(node, session, reason) else { return }
        }
        voiceWaitStartedAt = nil
        engine.prepare()
        do {
            try engine.start()
        } catch {
            guard node.isVoiceProcessingEnabled else {
                reportRestartProblem("マイクを始められなかった: \(error)", reason)
                return
            }
            voiceDropReason = "有効にするとエンジンを始められなかった: \(error)"
            node.removeTap(onBus: 0)
            dropVoiceProcessing(session, reason)
            node = engine.inputNode
            guard attachTap(node, session, reason) else { return }
            engine.prepare()
            do {
                try engine.start()
            } catch {
                reportRestartProblem("マイクを始められなかった: \(error)（voice processing は外した: \(voiceDropReason ?? "")）", reason)
                return
            }
        }
        // ログに出す、無効の理由。やめた理由があればそれ、なければ、いまの経路で試していない理由。
        var voiceProblem = voiceDropReason
        if voiceProblem == nil, !route.builtIn {
            voiceProblem = route.settled ? "この経路では試さない（\(route.text)）" : "経路がまだ決まっていない（\(route.text)）"
        }
        lastRestartProblem = nil
        let reasonText = voiceProblem.map { " 理由: \($0)" } ?? ""
        emit("voiceProcessing", "enabled=\(node.isVoiceProcessingEnabled) bypassed=\(node.isVoiceProcessingBypassed)\(reasonText)（\(reason)）")
        lock.lock()
        let active = listening
        lock.unlock()
        // 返答の間にエンジンを付け直しても（前面に戻ったときなど）、聞き取りを止めていることは変わらない。
        emit(NativeEvent(kind: "engine", text: "付け直した（\(reason)）", engineRunning: true))
        emit(NativeEvent(kind: "listening", text: "エンジンを付け直した（\(reason)）", listening: active))
    }

    // いまの経路。settled は入力も出力も 1 つ以上あること、builtIn は、そのうえで入力が内蔵マイクだけ、出力が
    // 内蔵スピーカーだけであること。
    private static func voiceRoute(_ session: AVAudioSession) -> (settled: Bool, builtIn: Bool, text: String) {
        let inputs = session.currentRoute.inputs.map(\.portType)
        let outputs = session.currentRoute.outputs.map(\.portType)
        let settled = !inputs.isEmpty && !outputs.isEmpty
        let builtIn = settled && inputs.allSatisfy { $0 == .builtInMic } && outputs.allSatisfy { $0 == .builtInSpeaker }
        let text = "in=[\(inputs.map(\.rawValue).joined(separator: ","))] out=[\(outputs.map(\.rawValue).joined(separator: ","))]"
        return (settled, builtIn, text)
    }

    // voice processing を外し、有効にしたことで音声のセッションの mode が変わっていれば、入れる前の設定に戻す
    // （Apple の文書: Voice-Processing I/O を使うと、mode が暗黙に voiceChat になり、使える経路が絞られる）。
    // 外せなければ、エンジンを新しく作り直す。内蔵の経路で有効にしたあと ELF-MN1 をつないだときに通る道なので、
    // 外せないままマイクが始まらない、という終わり方を残さない。呼んだあとは engine.inputNode を取り直す。
    // やめた理由（voiceDropReason）を入れてから、メインスレッドで呼ぶ。
    private func dropVoiceProcessing(_ session: AVAudioSession, _ reason: String) {
        do {
            try engine.inputNode.setVoiceProcessingEnabled(false)
        } catch {
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()
            engine = AVAudioEngine()
            observeConfigurationChange(session)
            emit(NativeEvent(kind: "engine", text: "voice processing を外せなかったので、エンジンを作り直した: \(error)（\(voiceDropReason ?? "")、\(reason)）", engineRunning: false))
        }
        if session.mode != .spokenAudio {
            do {
                try Self.applyCategory(session)
                emit("session", "voice processing を外して設定を戻した: \(Self.describe(session))")
            } catch {
                emit("session", "voice processing を外したが設定を戻せなかった: \(error) \(Self.describe(session))")
            }
        }
    }

    // エンジンを作り直したら、新しいエンジンに登録し直す。メインスレッドで呼ぶ。
    private func observeConfigurationChange(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        if let configurationObserver {
            center.removeObserver(configurationObserver)
        }
        configurationObserver = center.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("session", "音声の構成が変わった（エンジン \(engine.isRunning ? "running" : "stopped")）: \(Self.describe(session))")
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("audio configuration changed")
            }
        }
    }

    // 音声のセッションはここだけで決める。playAndRecord の既定の出力は受話口なので、返答の声（Unity が鳴らす）が
    // 内蔵スピーカーから出るよう defaultToSpeaker を付ける。Unity の Player Settings の側も同じ向きにそろえてある
    // （ProjectConfig の Prepare IOS For Recording と Force IOS Speakers When Recording）。
    private static func applyCategory(_ session: AVAudioSession) throws {
        try session.setCategory(.playAndRecord, mode: .spokenAudio, options: [.defaultToSpeaker])
    }

    // 機器の形式を読み、それでマイクのタップを付ける。入力の経路がまだなければ、付けずに false を返す。
    private func attachTap(_ node: AVAudioInputNode, _ session: AVAudioSession, _ reason: String) -> Bool {
        let hardware = node.inputFormat(forBus: 0)
        guard session.isInputAvailable, hardware.sampleRate > 0, hardware.channelCount > 0 else {
            reportRestartProblem("入力の経路を待っている: \(SpeechPipeline.describe(hardware)) voiceProcessing=\(node.isVoiceProcessingEnabled) \(Self.describe(session))", reason)
            return false
        }
        node.installTap(onBus: 0, bufferSize: 4096, format: hardware) { [weak self] buffer, _ in
            self?.feed(buffer)
        }
        if let analyzerFormat = pipeline?.format {
            emit("format", "マイク \(SpeechPipeline.describe(hardware)) → 解析器 \(SpeechPipeline.describe(analyzerFormat))（\(reason)）")
        }
        return true
    }

    private func reportRestartProblem(_ problem: String, _ reason: String) {
        guard problem != lastRestartProblem else { return }
        lastRestartProblem = problem
        emit(NativeEvent(kind: "engine", text: "\(problem)（\(reason)）", engineRunning: false))
    }

    // 通知はログに出し、付け直しの規則（restartEngineIfStopped）を次の確認を待たずに呼ぶだけにする。
    private func observe(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        observeConfigurationChange(session)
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
            // voice processing をもう一度試すのは、機器の抜き差し（newDeviceAvailable と oldDeviceUnavailable）のときだけ。
            // voice processing を外すことや設定を戻すこと自体が経路の変更の通知（categoryChange など）を起こしうるので、
            // どの理由でも戻すと、外す → 通知 → 試す → 3 秒待つ、を繰り返す。
            let change = AVAudioSession.RouteChangeReason(rawValue: reason)
            if change == .newDeviceAvailable || change == .oldDeviceUnavailable {
                voiceDropReason = nil
                voiceWaitStartedAt = nil
            }
            // 内蔵の経路で有効にしたあと、内蔵でない経路に変わっても、エンジンが動き続けることがある（止まるかは機器と
            // 形式による）。付け直しは止まっているエンジンにしか働かないので、止めて、外す道を通す。
            let route = Self.voiceRoute(session)
            if route.settled, !route.builtIn, engine.isRunning, engine.inputNode.isVoiceProcessingEnabled {
                engine.stop()
            }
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
        let wasListening = listening
        let discarded = "partial \(discardedPartials) 件 \(discardedPartialChars) 文字、final \(discardedFinals) 件 \(discardedFinalChars) 文字、level の最大 \(Int(maxLevelWhileStopped.rounded())) dB、ほかに止める前の音声の結果 \(discardedEarlier) 件 \(discardedEarlierChars) 文字"
        discardedPartials = 0
        discardedPartialChars = 0
        discardedFinals = 0
        discardedFinalChars = 0
        discardedEarlier = 0
        discardedEarlierChars = 0
        maxLevelWhileStopped = -160
        if wasListening, !value {
            stoppedFrom = now
        } else if !wasListening, value {
            stoppedUntil = now
        }
        listening = value
        // 止めている間に確定した文や、止める前の言いかけは、次の発話に混ぜない。
        finalizedText = ""
        volatileText = ""
        lastChangeAt = .infinity
        ignoreBefore = now
        lock.unlock()
        if value, !wasListening {
            emit("discarded", "聞き取りを止めていた間に捨てた結果: \(discarded)")
        }
        emit(NativeEvent(kind: "listening", text: "\(value ? "返答が終わった" : "アバターが返答している"): \(Self.describe(AVAudioSession.sharedInstance()))", listening: value))
    }

    // 返答の間（listening が false）と、渡し終えた範囲より前を指す結果は捨て、画面にも出さない。SpeechTranscriber は
    // 止めずに動かし続けるので、捨てないと返答中の声や話しかけが、応答しないまま画面に残る（ビルド 325）。
    private func receive(isFinal: Bool, text: String, start: Double, end: Double) {
        lock.lock()
        guard listening, start >= ignoreBefore else {
            var late = false
            if !listening {
                if end <= stoppedFrom {
                    discardedEarlier += 1
                    discardedEarlierChars += text.count
                } else if isFinal {
                    discardedFinals += 1
                    discardedFinalChars += text.count
                } else {
                    discardedPartials += 1
                    discardedPartialChars += text.count
                }
            } else {
                // 聞き取りに戻したあとに届いた確定で、止めていた区間に掛かるもの。途中経過は、同じ範囲の確定が必ず
                // 後から届くので、確定だけを出す。
                late = isFinal && start < stoppedUntil && end > stoppedFrom
            }
            lock.unlock()
            if late {
                emit("discarded", "聞き取りに戻したあとに届いた、止めていた間の音声の結果: final 1 件 \(text.count) 文字")
            }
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
