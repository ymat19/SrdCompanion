import AVFoundation
import Foundation
import os
import UIKit

// SrdMicrophone.cs から呼ぶ。マイクの音声を 16000Hz、1ch、Float32 に変換してため、SrdMicrophone.cs が ChatdollKit の
// MicrophoneManager に渡す（IMicrophoneProvider）。出来事は 1 件ずつ JSON（NativeEvent）で C# に返す。C# は JsonUtility で読む。
public typealias SrdMicrophoneCallback = @convention(c) (UnsafePointer<CChar>?) -> Void

// kind は permission、session、format、app、listening（listening に状態）、engine（engineRunning に状態）、
// level（levelDb と engineRunning）、voiceProcessing（エンジンを付け直すたびの voice processing の状態と、無効なら理由）、
// echoCancelledInput、error、obsLevel（変換後の音声の 512 サンプルごとの peak と RMS を、約 1 秒ごとに 1 行）。
// text は人が読む説明で、状態を見るのには使わない。
// C# の SrdMicrophoneEvent と同じ形。JsonUtility は欠けた欄を既定値にするので、使わない欄も常に入れる。
struct NativeEvent: Encodable {
    var kind: String
    var text = ""
    var listening = false
    var engineRunning = false
    var levelDb = 0.0
}

@_cdecl("SrdMicrophone_Start")
public func SrdMicrophone_Start(_ callback: SrdMicrophoneCallback) {
    SrdMicrophone.shared.start(callback: callback)
}

// ミュートと試し聞きの間は 0。その間の音声はためない。
@_cdecl("SrdMicrophone_SetListening")
public func SrdMicrophone_SetListening(_ listening: Int32) {
    SrdMicrophone.shared.setListening(listening != 0)
}

// ためた音声を、古い順に最大 capacity サンプル destination に移し、移した数を返す。
@_cdecl("SrdMicrophone_Read")
public func SrdMicrophone_Read(_ destination: UnsafeMutablePointer<Float>, _ capacity: Int32) -> Int32 {
    Int32(SrdMicrophone.shared.read(into: destination, capacity: Int(capacity)))
}

final class SrdMicrophone: @unchecked Sendable {
    static let shared = SrdMicrophone()
    // 端末のシステムログ（Console や log stream）で、subsystem と category を絞って読めるようにする。
    private static let permissionLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "permission")
    private static let audioLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "audio")

    // ChatdollKit の AIAvatarKitStreamSpeechListener が /ws/stt に送る形式（TargetSampleRate の既定 16000、1ch）。ここで
    // 変換しておけば、C# の側の線形補間（AIAvatarKitStreamSpeechListener.Resample）を通らない。
    static let sampleRate = 16000.0
    private static let outputFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sampleRate, channels: 1, interleaved: false)!
    // ためる上限。C# は、ChatdollKit の MicrophoneManager が作る 1 秒のループの AudioClip に書くので、1 秒より多くためても
    // 書けない。読まれない間（Unity のフレームが止まった間）は、古い分から破棄する。
    private static let maxBufferedSamples = Int(sampleRate)

    private var callback: SrdMicrophoneCallback?
    // voice processing を外せなかったときに作り直すので var。メインスレッドだけが触る。
    private var engine = AVAudioEngine()
    private var configurationObserver: NSObjectProtocol?

    // 以下はマイクのスレッド、C# の読み出し、画面へ知らせるループが触るので、lock の中で触る。
    private let lock = NSLock()
    private var listening = true
    private var converter: AVAudioConverter?
    // 変換したが、C# がまだ読んでいない音声。
    private var buffered: [Float] = []
    // 読まれないまま上限を超えて破棄したサンプルの数（obsLevel の行に出して、0 に戻す）。
    private var droppedSamples = 0
    // 変換した音声の通算のフレーム数。obsLevel の行の位置に使う。
    private var convertedFrames: Int64 = 0
    private var peak: Float = 0
    private var feedError: String?
    // 16000Hz に変換した音声の、512 サンプル（32ms）ごとの peak と RMS。31 区間（約 1 秒）で 1 行にする。feed の中だけで触る。
    private static let observeChunkFrames = 512
    private static let observeChunksPerLine = 31
    private var observeChunkPeak: Float = 0
    private var observeChunkSquares: Double = 0
    private var observeChunkFill = 0
    private var observeLineStart: Double?
    private var observeValues: [(peak: Int, rms: Int)] = []
    // 付け直せない理由が前と同じなら、250ms ごとに同じ出来事を送らない。メインスレッドだけが触る。
    private var lastRestartProblem: String?
    // 内蔵の経路で、voice processing を有効にしたまま入力の形式が 0 の状態が続いたら、外して始める。メインスレッドだけが触る。
    // 3 秒は、経路が変わった直後の一時的な 0 を待つ長さ。入れる前のビルドの Sentry のログ（2026-12-15 までの 30 日）では、
    // 前面への復帰や経路の変更から付け直しまでが 1 秒以内で、「入力の経路を待っている」は 1 件も出ていない。
    // ELF-MN1 の経路にも同じ値を使う（ELF-MN1 の経路の根拠は無い）。
    private static let voiceProcessingWaitSeconds: TimeInterval = 3
    private var voiceWaitStartedAt: TimeInterval?
    // voice processing をやめた理由。有効にできない、有効にすると始められない、形式が 0 のまま、試さない経路で外した、の
    // どれでも入れる。nil でなければ内蔵の経路で試さない。機器の抜き差しの通知で nil に戻す。
    private var voiceDropReason: String?
    // ELF-MN1 の経路で voice processing をやめた理由。抜き差しの通知でも nil に戻さず、アプリを開き直すまで試さない。
    // 有効にすること自体が経路を変え、その通知が抜き差しと同じ理由で届くと、voiceDropReason の扱いでは有効と無効を
    // 繰り返しうる（Item 36 の設計書の 4。未確定）。ELF-MN1 の経路で有効にするのは、起動ごとに最大 1 回にする。
    private var elfDropReason: String?
    // いま voice processing を有効にしている経路。有効にしたときに入れ、dropVoiceProcessing で nil に戻す。
    private var voiceEnabledFor: VoiceRoute?
    // 音声のセッションを有効にできているか（setCategory と setActive(true) が成功したか）。できていなければ、前面にいて
    // 割り込みの最中でない間、restartEngineIfStopped のたびに有効にし直す。回数や時間であきらめない。メインスレッドだけが触る。
    private var sessionActive = false
    // setCategory（applyCategory）が成功したか。失敗していれば、activateSession が setActive の前に設定し直す。
    private var categoryApplied = false
    // 割り込みの状態。Apple の文書「Handling audio interruptions」の手順に合わせ、began では有効にし直さない。ended では、
    // shouldResume の有無にかかわらず有効にし直す。理由は、observe で ended を処理する箇所に書いた。ended が通知されなかった
    // 場合は、次の didBecomeActive で有効にし直す。メインスレッドだけが触る。
    private enum InterruptionState { case none, ongoing }
    private var interruption = InterruptionState.none
    // 有効にできなかった理由が前と同じなら、250ms ごとに同じ行を出さない。メインスレッドだけが触る。
    private var lastSessionProblem: String?

    func start(callback: SrdMicrophoneCallback) {
        self.callback = callback
        Task {
            do {
                try await run()
            } catch {
                emit("error", "\(error)")
            }
        }
    }

    private func run() async throws {
        emit("session", "起動時: \(Self.describe(AVAudioSession.sharedInstance()))")
        emit("permission", "確認中")
        guard await AVAudioApplication.requestRecordPermission() else {
            emit("permission", "拒否された。設定 > SrdCompanion でマイクを許可する")
            return
        }
        emit("permission", "許可された")

        let session = AVAudioSession.sharedInstance()
        emit("session", "設定前: \(Self.describe(session))")
        // setCategory か setActive が失敗しても抜けずに、通知の登録と 250ms のループに進む。抜けると、起動し直すまで
        // 聞き取りが始まらない（Sentry の SRDCOMPANION-APP-7。起動の直後に setActive が 561015905 で失敗した）。
        // 有効にし直すのは、前面に戻ったとき（didBecomeActive）と、前面にいて割り込みの最中でない間の restartEngineIfStopped。
        let activated = await MainActor.run {
            activateSession(session, "起動")
        }
        emit("session", "\(activated ? "設定後" : "設定できなかった（前面に戻るか、前面にいる間にやり直す）"): \(Self.describe(session))")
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
            lock.lock()
            let level = peak > 0 ? 20 * log10(peak) : -160
            let error = feedError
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
        let session = AVAudioSession.sharedInstance()
        // セッションを有効にできていなければ、フォアグラウンドにいる間、ここで有効にし直す。フォアグラウンドのまま
        // 失敗した場合は、didBecomeActive が来ないため。割り込み中は呼ばない（Apple の文書「Handling audio interruptions」:
        // began では「Update the UI as necessary」）。
        if !sessionActive {
            guard interruption == .none, activateSession(session, reason) else { return }
        }
        guard !engine.isRunning else { return }
        var node = engine.inputNode
        node.removeTap(onBus: 0)
        // voice processing を試すのは、内蔵の経路と ELF-MN1 の経路（VoiceRoute）だけ。ほかの経路（ELF-MN1 以外の USB と
        // HDMI、イヤホン、Bluetooth）で使えるかは Apple の文書で確認できておらず、入れる前と同じ動きのままにする。
        // 受話口（builtInReceiver）も試さない。defaultToSpeaker を付けているので、返答の声が受話口から出るのは意図した
        // 経路ではなく、そこで有効にしたままにすると、声が受話口から出る状態を保つことになる。
        // 経路の入力か出力が空のあいだ（バックグラウンドから戻った直後など）は、どの経路かをまだ言えないので、
        // 有効にも外しもしない。
        // やめる規則は 1 つ: うまくいかなければ外して始め（入れる前と同じ動き）、理由を覚えて試さない。覚えないと、外すことや
        // 設定を戻すこと自体が起こす経路の変更で、試すことを繰り返す。有効にした経路から変わったときも外す。ELF-MN1 の経路で
        // 有効にしたあと、出力が HDMIOutput でなくなった場合も、ここで外す。
        let route = Self.voiceRoute(session)
        if route.settled, node.isVoiceProcessingEnabled, route.kind != voiceEnabledFor {
            let from = voiceEnabledFor == .elf ? "ELF-MN1" : "内蔵"
            dropVoiceProcessing(session, reason, because: "\(from)の経路で有効にしたあと、経路が変わった（\(route.text)）")
            node = engine.inputNode
        } else if let kind = route.kind, dropReason(kind) == nil, !node.isVoiceProcessingEnabled {
            do {
                // 有効にすると入力の形式が変わりうるので、機器の形式を読む前に行う。
                try node.setVoiceProcessingEnabled(true)
                voiceEnabledFor = kind
            } catch {
                voiceDropReason = "有効にできなかった: \(error)"
                if kind == .elf {
                    elfDropReason = voiceDropReason
                }
            }
        }
        if !attachTap(node, session, reason) {
            // 3 秒を数えるのは、voice processing を有効にしているときだけ。それ以外は、入れる前と同じく、経路が使えるように
            // なるのを待つだけ。
            guard node.isVoiceProcessingEnabled else {
                voiceWaitStartedAt = nil
                return
            }
            let now = ProcessInfo.processInfo.systemUptime
            let started = voiceWaitStartedAt ?? now
            voiceWaitStartedAt = started
            guard now - started >= Self.voiceProcessingWaitSeconds else { return }
            dropVoiceProcessing(session, reason, because: "有効にすると入力の形式が \(Int(Self.voiceProcessingWaitSeconds)) 秒 0 のままだった")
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
            node.removeTap(onBus: 0)
            dropVoiceProcessing(session, reason, because: "有効にするとエンジンを始められなかった: \(error)")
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
        // ログに出す、無効の理由。試す経路ならやめた理由、それ以外は、いまの経路で試していない理由。
        var voiceProblem: String?
        if !node.isVoiceProcessingEnabled {
            if let kind = route.kind {
                voiceProblem = dropReason(kind)
            } else {
                voiceProblem = route.settled ? "この経路では試さない（\(route.text)）" : "経路がまだ決まっていない（\(route.text)）"
            }
        }
        lastRestartProblem = nil
        let reasonText = voiceProblem.map { " 理由: \($0)" } ?? ""
        let available = session.availableInputs?.map(\.portType.rawValue).joined(separator: ",") ?? "なし"
        emit("voiceProcessing", "enabled=\(node.isVoiceProcessingEnabled) bypassed=\(node.isVoiceProcessingBypassed)\(reasonText) \(Self.describe(session))（\(reason)）。availableInputs=[\(available)]")
        lock.lock()
        let active = listening
        lock.unlock()
        // ミュートか試し聞きの間にエンジンを付け直しても（前面に戻ったときなど）、聞き取りを止めていることは変わらない。
        emit(NativeEvent(kind: "engine", text: "付け直した（\(reason)）", engineRunning: true))
        emit(NativeEvent(kind: "listening", text: "エンジンを付け直した（\(reason)）", listening: active))
    }

    // 音声のセッションを有効にする。成功したら true。失敗の行は理由が変わったときだけ、有効にし直せたときは 1 行出す。
    // 前面に戻ったあとに呼び直せば成功することは、Apple の文書に書いていない（未確定）。文書が書くのは失敗の条件で、
    // setActive(_:options:) は優先度の高いセッション（通話など）があり、どちらも mix しないとき、ErrorCode の
    // cannotStartPlaying は「in the background and using a category that doesn't allow background audio」のとき。
    // このため、あきらめずに、前面にいる間は呼び直す。setCategory が失敗していれば、その前に設定し直す。メインスレッドで呼ぶ。
    private func activateSession(_ session: AVAudioSession, _ reason: String) -> Bool {
        do {
            if !categoryApplied {
                try Self.applyCategory(session)
                categoryApplied = true
            }
            try session.setActive(true, options: .notifyOthersOnDeactivation)
        } catch {
            sessionActive = false
            let problem = "\(error)"
            if problem != lastSessionProblem {
                lastSessionProblem = problem
                emit("error", "音声のセッションを有効にできなかった（\(reason)）: \(problem)")
            }
            return false
        }
        if lastSessionProblem != nil {
            emit("session", "音声のセッションを有効にし直せた（\(reason)）: \(Self.describe(session))")
        }
        lastSessionProblem = nil
        sessionActive = true
        return true
    }

    // voice processing を試す経路。builtIn は入力が内蔵マイクだけで出力が内蔵スピーカーだけ、elf は ELF-MN1 をつないだ
    // 経路（入力が USBAudio だけで出力が HDMIOutput だけ）。
    enum VoiceRoute { case builtIn, elf }

    // いまの経路。settled は入力も出力も 1 つ以上あること。kind は試す経路のどれに当たるか（どれでもなければ nil）。
    private static func voiceRoute(_ session: AVAudioSession) -> (settled: Bool, kind: VoiceRoute?, text: String) {
        let inputs = session.currentRoute.inputs.map(\.portType)
        let outputs = session.currentRoute.outputs.map(\.portType)
        let settled = !inputs.isEmpty && !outputs.isEmpty
        var kind: VoiceRoute?
        if settled, inputs.allSatisfy({ $0 == .builtInMic }), outputs.allSatisfy({ $0 == .builtInSpeaker }) {
            kind = .builtIn
        } else if settled, inputs.allSatisfy({ $0 == .usbAudio }), outputs.allSatisfy({ $0 == .HDMI }) {
            kind = .elf
        }
        let text = "in=[\(inputs.map(\.rawValue).joined(separator: ","))] out=[\(outputs.map(\.rawValue).joined(separator: ","))]"
        return (settled, kind, text)
    }

    // その経路で voice processing をやめた理由。nil なら試す。
    private func dropReason(_ kind: VoiceRoute) -> String? {
        kind == .elf ? elfDropReason : voiceDropReason
    }

    // voice processing を外し、有効にしたことで音声のセッションの mode が変わっていれば、入れる前の設定に戻す
    // （Apple の文書: Voice-Processing I/O を使うと、mode が暗黙に voiceChat になり、使える経路が絞られる）。
    // 外せなければ、エンジンを新しく作り直す。内蔵の経路で有効にしたあと ELF-MN1 をつないだときに通る道なので、
    // 外せないままマイクが始まらない、という終わり方を残さない。呼んだあとは engine.inputNode を取り直す。
    // やめた理由は voiceDropReason に入れ、ELF-MN1 の経路で有効にしていたなら elfDropReason にも入れる。
    // メインスレッドで呼ぶ。
    private func dropVoiceProcessing(_ session: AVAudioSession, _ reason: String, because problem: String) {
        voiceDropReason = problem
        if voiceEnabledFor == .elf {
            elfDropReason = problem
        }
        voiceEnabledFor = nil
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
            reportRestartProblem("入力の経路を待っている: \(Self.describe(hardware)) voiceProcessing=\(node.isVoiceProcessingEnabled) \(Self.describe(session))", reason)
            return false
        }
        node.installTap(onBus: 0, bufferSize: 4096, format: hardware) { [weak self] buffer, _ in
            self?.feed(buffer)
        }
        emit("format", "マイク \(Self.describe(hardware)) → 送る音声 \(Self.describe(Self.outputFormat))（\(reason)）")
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
            MainActor.assumeIsolated {
                // ended が通知されなかった割り込みも、フォアグラウンドに戻ったら終わったとみなして有効にし直す。Apple の文書
                // 「Handling audio interruptions」は、legacy の通知について「the system can't deliver an end event」場合が
                // あると書いている。
                self.interruption = .none
                _ = self.activateSession(session, "became active")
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
            let info = note.userInfo
            let type = (info?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
            let options = AVAudioSession.InterruptionOptions(rawValue: (info?[AVAudioSessionInterruptionOptionKey] as? UInt) ?? 0)
            let wasSuspended = (info?[AVAudioSessionInterruptionWasSuspendedKey] as? Bool) ?? false
            MainActor.assumeIsolated {
                switch type {
                case .began:
                    // 文書（interruptionNotification）: began のとき「the system interrupted your app's audio session and
                    // it's no longer active」。
                    self.sessionActive = false
                    if wasSuspended {
                        // プロセスの一時停止でセッションが外された知らせで、再開したあとに遅れて来る（文書の
                        // AVAudioSessionInterruptionWasSuspendedKey）。ほかのセッションの割り込みは続いていないので、前面に
                        // いれば有効にし直す。遅れて来るので、前面に戻った（didBecomeActive）あとに来ることがあり、割り込みの
                        // 最中として扱うと、次に前面に戻るまで聞き取りが止まる。この扱いは文書に書いていない（未確定）。
                        self.emit("session", "割り込みが始まった（一時停止で外された知らせ）")
                        self.restartEngineIfStopped("interruption began (was suspended)")
                    } else {
                        self.interruption = .ongoing
                        self.emit("session", "割り込みが始まった。終わるまで有効にし直さない")
                    }
                case .ended:
                    // shouldResume の有無にかかわらず、有効にし直す。このアプリは、利用者の操作なしに聞き取りを続ける。
                    // Apple の文書（https://developer.apple.com/documentation/avfaudio/avaudiosession/interruptionoptions/shouldresume）:
                    // 「Apps that don't require user input to begin audio playback (such as games) can ignore this flag and
                    // resume playback when an interruption ends.」。失敗したら、フォアグラウンドにいる間、250ms ごとの
                    // restartEngineIfStopped がリトライする。
                    self.interruption = .none
                    self.emit("session", "割り込みが終わった（shouldResume \(options.contains(.shouldResume) ? "あり" : "なし")）。有効にし直す")
                    self.restartEngineIfStopped("interruption ended")
                default:
                    self.emit("session", "割り込みの通知（種類が読めない）")
                }
            }
        }
        // AVAudioEngineConfigurationChange は、入出力の機器のチャンネル数かサンプルレートが変わったときにしか来ない
        // （Apple のドキュメント）。ELF-MN1 をつないだ iPad では、routeConfigurationChange（理由 8）の経路の変更で
        // サンプルレートが変わらないままエンジンが止まった（ビルド 336）。
        center.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            let reason = (note.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt) ?? 0
            emit("session", "経路が変わった（理由 \(reason)、エンジン \(engine.isRunning ? "running" : "stopped")）: \(Self.describe(session))")
            // 内蔵の経路で voice processing をもう一度試すのは、機器の抜き差し（newDeviceAvailable と oldDeviceUnavailable）の
            // ときだけ。voice processing を外すことや設定を戻すこと自体が経路の変更の通知（categoryChange など）を起こしうるので、
            // どの理由でも戻すと、外す → 通知 → 試す → 3 秒待つ、を繰り返す。elfDropReason は戻さない（宣言の箇所に理由）。
            let change = AVAudioSession.RouteChangeReason(rawValue: reason)
            if change == .newDeviceAvailable || change == .oldDeviceUnavailable {
                voiceDropReason = nil
                voiceWaitStartedAt = nil
            }
            // 有効にした経路から変わっても、エンジンが動き続けることがある（止まるかは機器と形式による）。付け直しは
            // 止まっているエンジンにしか働かないので、止めて、外す道を通す。
            let route = Self.voiceRoute(session)
            if route.settled, engine.isRunning, engine.inputNode.isVoiceProcessingEnabled, route.kind != voiceEnabledFor {
                engine.stop()
            }
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("route changed (reason \(reason))")
            }
        }
    }

    // マイクのスレッドから呼ぶ。変換して、聞き取っている間だけためる。
    private func feed(_ buffer: AVAudioPCMBuffer) {
        var bufferPeak: Float = 0
        if let samples = buffer.floatChannelData?[0] {
            for i in 0..<Int(buffer.frameLength) {
                bufferPeak = max(bufferPeak, abs(samples[i]))
            }
        }
        var converted: AVAudioPCMBuffer?
        var startFrame: Int64 = 0
        lock.lock()
        do {
            if converter == nil || converter?.inputFormat != buffer.format {
                converter = AVAudioConverter(from: buffer.format, to: Self.outputFormat)
                converter?.primeMethod = .none
            }
            let output = try Self.convert(buffer, with: converter)
            converted = output
            startFrame = convertedFrames
            convertedFrames += Int64(output.frameLength)
            peak = max(peak, bufferPeak)
            if listening, let samples = output.floatChannelData?[0] {
                buffered.append(contentsOf: UnsafeBufferPointer(start: samples, count: Int(output.frameLength)))
                let excess = buffered.count - Self.maxBufferedSamples
                if excess > 0 {
                    buffered.removeFirst(excess)
                    droppedSamples += excess
                }
            }
        } catch {
            feedError = "\(error)"
        }
        lock.unlock()
        // 行の文字列は lock の外で作る（C# の読み出しを待たせない）。
        if let converted, let line = observeLevel(converted, startFrame: startFrame) {
            emit("obsLevel", line)
        }
    }

    // Apple のサンプル（"Bringing advanced speech-to-text capabilities to your app" の BufferConverter）と同じ。
    // primeMethod = .none なので、変換後の音声は前にずれない。
    private static func convert(_ buffer: AVAudioPCMBuffer, with converter: AVAudioConverter?) throws -> AVAudioPCMBuffer {
        guard let converter else {
            throw MicrophoneError("\(describe(buffer.format)) を \(describe(outputFormat)) に変えられない")
        }
        let capacity = AVAudioFrameCount((Double(buffer.frameLength) * outputFormat.sampleRate / buffer.format.sampleRate).rounded(.up))
        guard let converted = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: capacity) else {
            throw MicrophoneError("\(capacity) フレームのバッファを確保できない")
        }
        var conversionError: NSError?
        var supplied = false
        let status = converter.convert(to: converted, error: &conversionError) { _, status in
            defer { supplied = true }
            status.pointee = supplied ? .noDataNow : .haveData
            return supplied ? nil : buffer
        }
        if status == .error {
            throw MicrophoneError("形式の変換に失敗した: \(String(describing: conversionError))")
        }
        return converted
    }

    // 変換後の音声を 512 サンプルの区間に分け、区間ごとの peak と RMS（dBFS、整数）をためる。31 区間たまったら 1 行の
    // 文字列を返す。聞き取りを止めている間も数える。
    private func observeLevel(_ buffer: AVAudioPCMBuffer, startFrame: Int64) -> String? {
        let count = Int(buffer.frameLength)
        guard count > 0, let floats = buffer.floatChannelData?[0] else { return nil }
        var line: String?
        for i in 0..<count {
            let sample = floats[i]
            if observeChunkFill == 0, observeValues.isEmpty {
                observeLineStart = Double(startFrame + Int64(i)) / Self.sampleRate
            }
            observeChunkPeak = max(observeChunkPeak, abs(sample))
            observeChunkSquares += Double(sample * sample)
            observeChunkFill += 1
            guard observeChunkFill == Self.observeChunkFrames else { continue }
            let rms = Float((observeChunkSquares / Double(Self.observeChunkFrames)).squareRoot())
            observeValues.append((Self.decibels(observeChunkPeak), Self.decibels(rms)))
            observeChunkPeak = 0
            observeChunkSquares = 0
            observeChunkFill = 0
            guard observeValues.count == Self.observeChunksPerLine else { continue }
            let values = observeValues.map { "\($0.peak)/\($0.rms)" }.joined(separator: " ")
            lock.lock()
            let dropped = droppedSamples
            droppedSamples = 0
            lock.unlock()
            line = "位置 \(Self.seconds(observeLineStart ?? 0)) 秒から \(observeValues.count) 区間（\(Self.observeChunkFrames) サンプル、\(Int(Self.sampleRate))Hz）の peak/RMS dBFS: \(values)。読まれずに破棄した音声 \(dropped) サンプル"
            observeValues = []
        }
        return line
    }

    // C# から、Unity のメインスレッドで呼ぶ。
    func read(into destination: UnsafeMutablePointer<Float>, capacity: Int) -> Int {
        lock.lock()
        defer { lock.unlock() }
        let count = min(capacity, buffered.count)
        guard count > 0 else { return 0 }
        buffered.withUnsafeBufferPointer { source in
            destination.update(from: source.baseAddress!, count: count)
        }
        buffered.removeFirst(count)
        return count
    }

    // ミュートと試し聞きの間は false。止めるときは、ためていた音声も破棄する（再開したときに、止める前の音声を送らない）。
    func setListening(_ value: Bool) {
        lock.lock()
        let dropped = value ? 0 : buffered.count
        if !value {
            buffered = []
        }
        listening = value
        lock.unlock()
        emit(NativeEvent(kind: "listening", text: value ? "聞き取りに戻した" : "聞き取りを止めた（ためていた音声 \(dropped) サンプルを破棄した）", listening: value))
    }

    private static func decibels(_ value: Float) -> Int {
        value > 0 ? max(-99, Int((20 * log10(value)).rounded())) : -99
    }

    private static func seconds(_ value: Double) -> String {
        String(format: "%.2f", value)
    }

    static func describe(_ format: AVAudioFormat) -> String {
        "\(Int(format.sampleRate))Hz \(format.channelCount)ch \(format.commonFormat.rawValue) interleaved=\(format.isInterleaved)"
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
        case "error":
            Self.audioLog.error("\(text, privacy: .public)")
        default:
            Self.audioLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        }
        guard let callback else { return }
        // C# のコールバックは、Unity のプレイヤーループが回っているメインスレッドからだけ呼ぶ。Swift のタスクの
        // スレッドから直接呼んでいたビルド 314 は、その経路（タスクのスレッドから C の文字列を渡して UnityFramework に
        // 入る所）で番地 0 を踏んで落ちていた。Unity の文書は、ほかのスレッドからの呼び出しを保証していない。
        guard let data = try? JSONEncoder().encode(event), let json = String(data: data, encoding: .utf8) else {
            Self.audioLog.error("出来事を JSON にできなかった: \(kind, privacy: .public)")
            return
        }
        DispatchQueue.main.async {
            json.withCString { callback($0) }
        }
    }
}

struct MicrophoneError: Error, CustomStringConvertible {
    let description: String
    init(_ description: String) { self.description = description }
}
