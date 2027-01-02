import AVFoundation
import AudioToolbox
import ExternalAccessory
import Foundation
import OSLog

@_silgen_name("SrdXrGetDeviceState") private func srdXrGetDeviceState(_ index: UInt32) -> Int32
@_silgen_name("SrdXrGetHeadTrackingStatus") private func srdXrGetHeadTrackingStatus(_ status: UnsafeMutablePointer<UInt32>) -> Int32
@_silgen_name("SrdXrGetLastErrorLog") private func srdXrGetLastErrorLog(_ text: UnsafeMutablePointer<CChar>, _ capacity: UInt32) -> Int32
@_silgen_name("SrdXrGetAudioVolume") private func srdXrGetAudioVolume(_ volume: UnsafeMutablePointer<UInt32>) -> Int32
@_silgen_name("SrdXrSetAudioVolume") private func srdXrSetAudioVolume(_ volume: UInt32) -> Int32

// ELF-MN1 の状態を読む（Item 92）。SRD プラグインの C# は、機器への命令をメインスレッドから送る。命令は 1 台に同時に 1 つしか
// 送れないので、ここもメインスレッドだけで呼ぶ。
enum SrdElfDevice {
    private static let inUse: Int32 = 4
    // 応答しない機器を待つと、1 つの命令で最大 2 秒、画面が止まる。1 つの命令がこの秒より長くかかったら、アプリを
    // 開き直すまで、状態を読む命令を送らない。正常な応答は、最長で約 0.5 秒だった。
    private static let unresponsiveSeconds: TimeInterval = 1
    private static var unresponsive = false

    static var state: Int32 { srdXrGetDeviceState(0) }
    static var isConnected: Bool { state == inUse }

    // 音量を変えないので、返答の声の大きさは変わらない。
    static func rewriteVolume() -> String {
        var volume: UInt32 = 0
        let read = srdXrGetAudioVolume(&volume)
        guard read == 0 else { return "音量を読めなかった（結果 \(read)）" }
        return "音量 \(volume) を書いた（結果 \(srdXrSetAudioVolume(volume))）"
    }

    static func describe() -> String {
        let state = srdXrGetDeviceState(0)
        var error = [CChar](repeating: 0, count: 256)
        let errorResult = srdXrGetLastErrorLog(&error, UInt32(error.count))
        error[error.count - 1] = 0
        let errorText = errorResult == 0 ? maskLongNumbers(String(cString: error)) : "結果 \(errorResult)"
        var text = "DeviceState \(state)、LastErrorLog「\(errorText)」"
        guard state == inUse else { return text + "、接続していないので命令は送らない" }
        guard !unresponsive else { return text + "、前に応答が遅かったので命令は送らない" }
        let started = ProcessInfo.processInfo.systemUptime
        var tracking: UInt32 = 0
        let trackingResult = srdXrGetHeadTrackingStatus(&tracking)
        text += "、HeadTrackingStatus \(trackingResult == 0 ? "\(tracking)" : "結果 \(trackingResult)")"
        unresponsive = ProcessInfo.processInfo.systemUptime - started >= unresponsiveSeconds
        // SrdXrGetLoggingData は読まない。ビルド 699〜729 の 4 回の起動で 1 度も値を返さず、そのたびに画面を 2 秒止めた。
        return text
    }

    // シリアル番号や機器の識別子を、ログに出さない。
    static func maskLongNumbers(_ text: String) -> String {
        text.replacingOccurrences(of: "[0-9A-Za-z_:-]*[0-9]{5,}[0-9A-Za-z_:-]*", with: "#", options: .regularExpression)
    }

    // connectionID は、USB を挿し直すと変わる（Apple の文書の EAAccessory.connectionID）。
    static var connectionID: Int? { accessory?.connectionID }

    // describeConnection が覚えた値と比べる。値は更新しない。
    static func compareConnectionID() -> String {
        guard let connectionID else { return "読めない" }
        guard let before = UserDefaults.standard.string(forKey: "SrdSpeech.connectionID") else { return "初回" }
        return before == "\(connectionID)" ? "前回と同じ" : "前回から変わった"
    }

    private static var accessory: EAAccessory? {
        EAAccessoryManager.shared().connectedAccessories.first { !$0.protocolStrings.isEmpty }
    }

    // 値はログに出さず、端末の中の前回の値と比べた結果だけを出す。
    static func describeConnection(_ session: AVAudioSession) -> String {
        let defaults = UserDefaults.standard
        func compare(_ key: String, _ value: String?) -> String {
            guard let value else { return "読めない" }
            let before = defaults.string(forKey: key)
            defaults.set(value, forKey: key)
            return before.map { $0 == value ? "前回と同じ" : "前回から変わった" } ?? "初回"
        }
        let uid = session.availableInputs?.first { $0.portType == .usbAudio }?.uid
        return "connectionID \(compare("SrdSpeech.connectionID", connectionID.map { "\($0)" }))、入力の uid \(compare("SrdSpeech.inputUID", uid))、ファームウェア \(accessory?.firmwareRevision ?? "読めない")"
    }
}

// 自分のプロセスの統合ログのうち、iOS の音声のフレームワークが出した行を読む。SrdNativeLog.mm は、subsystem のある行を転記しない。
enum SrdAudioLog {
    private static let lineLimit = 60
    // 数字だけが違う行を、ほかの行より先に選ぶ件数。ビルド 845 では、60 件のうち 56 件が「Endpoint Value Converter failed to find a match」で、ほかの
    // 行が上限に入らなかった。
    private static let sameLineLimit = 3
    // 音声の入出力の開始、停止、経路、エラーの行。通知を受けたことだけを示す行が多く、先頭から出すと、入力を開いた行が上限に入らなかった
    // （ビルド 699 では 355 件のうち、先頭の 60 件だけを出した）。
    private static let important = #"aurioc|AURemoteIO|IOThread|\bHAL|USB|\berr(or)?\b[ :=]+-?[1-9]|fail|Activated|Deactivat|RouteChangeNotification|CategoryDidChange|sample rate"#

    // USB の機器の uid は、シリアル番号を含むことがある。
    private static func mask(_ text: String, _ uids: [String]) -> String {
        let hidden = uids.reduce(text) { $0.replacingOccurrences(of: $1, with: "#") }
            .replacingOccurrences(of: #"AppleUSBAudioEngine:[^,\]\)"'>]*|[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}"#, with: "#", options: .regularExpression)
        return SrdElfDevice.maskLongNumbers(hidden)
    }

    static func read(from: Date, to: Date, _ done: @escaping @Sendable ([String]) -> Void) {
        DispatchQueue.global(qos: .utility).async {
            do {
                let session = AVAudioSession.sharedInstance()
                let ports = (session.availableInputs ?? []) + session.currentRoute.inputs + session.currentRoute.outputs
                let builtIn: [AVAudioSession.Port] = [.builtInMic, .builtInSpeaker, .builtInReceiver]
                let uids = Set(ports.filter { !builtIn.contains($0.portType) }.map(\.uid)).filter { $0.count >= 8 }.sorted { $0.count > $1.count }
                let store = try OSLogStore(scope: .currentProcessIdentifier)
                var found: [(date: Date, text: String, important: Bool)] = []
                var scanned = 0
                var first: Date?
                var last: Date?
                // 読み始める位置は正確ではなく、範囲より前の行も返る（ビルド 699）。日時が前後する行で読み終えると、残りを読めないので、
                // 範囲を大きく過ぎるまで読む。
                for entry in try store.getEntries(at: store.position(date: from.addingTimeInterval(-10))) {
                    scanned += 1
                    first = first ?? entry.date
                    last = entry.date
                    if entry.date > to.addingTimeInterval(10) { break }
                    guard entry.date >= from, entry.date <= to, let log = entry as? OSLogEntryLog, log.subsystem.hasPrefix("com.apple."),
                          log.subsystem.range(of: "audio|avf|coremedia", options: [.regularExpression, .caseInsensitive]) != nil else { continue }
                    let message = log.composedMessage
                    let matches = log.level == .error || log.level == .fault
                        || "\(log.category) \(message)".range(of: important, options: [.regularExpression, .caseInsensitive]) != nil
                    found.append((log.date, "\(log.subsystem) \(log.category): \(mask(message, uids).prefix(300))", matches))
                }
                // 入力を開いた時点に近い行を残すため、範囲の中央に近い順に選び、時刻の順に出す。
                let middle = from.addingTimeInterval(to.timeIntervalSince(from) / 2)
                var counts: [String: Int] = [:]
                var repeated: [(date: Date, text: String, important: Bool)] = []
                let kept = found.sorted {
                    $0.important != $1.important ? $0.important : abs($0.date.timeIntervalSince(middle)) < abs($1.date.timeIntervalSince(middle))
                }.filter { line in
                    let key = line.text.replacingOccurrences(of: "0x[0-9a-fA-F]+|[0-9]+", with: "", options: .regularExpression)
                    counts[key, default: 0] += 1
                    if counts[key, default: 0] <= sameLineLimit { return true }
                    repeated.append(line)
                    return false
                }
                // エラーコードだけが違う行もあるので、上限に空きがあれば出す。
                let chosen = (kept + repeated).prefix(lineLimit).sorted { $0.date < $1.date }
                func offset(_ date: Date?) -> String { date.map { String(format: "%+.3f 秒", $0.timeIntervalSince(from)) } ?? "なし" }
                done(["iOS の音声のログ \(found.count) 件（出したのは \(chosen.count) 件。数字だけが違う行の \(sameLineLimit + 1) 件目からは \(repeated.count) 件。時刻は、読んだ範囲の先頭から。調べた行 \(scanned) 件、\(offset(first)) から \(offset(last)) まで）"]
                    + chosen.map { "\(offset($0.date)) \($0.text)" })
            } catch {
                done(["iOS の音声のログを読めなかった: \(error)"])
            }
        }
    }
}

// アプリの普段の入力とは別の方法で録音し、音か 0 のサンプルかだけを調べる（Item 92）。録音した音声は、認識に渡さず、保存もしない。
protocol SrdMicProbe: AnyObject {
    // peak と秒数を渡す。呼ばれるスレッドは決まっていない。
    func start(_ onSamples: @escaping @Sendable (Float, Double) -> Void) throws
    func stop()
    var note: String { get }
}

enum SrdMicProbeKind {
    case capture, recorder, queue, remoteIO, voiceProcessing

    func make() -> SrdMicProbe {
        switch self {
        case .capture: return CaptureProbe()
        case .recorder: return RecorderProbe()
        case .queue: return QueueProbe()
        case .remoteIO: return DuplexProbe(voiceProcessing: false)
        case .voiceProcessing: return DuplexProbe(voiceProcessing: true)
        }
    }
}

struct SrdMicProbeError: Error, CustomStringConvertible {
    let description: String

    init(_ description: String) {
        self.description = description
    }

    static func check(_ status: OSStatus, _ what: String) throws {
        guard status == noErr else { throw SrdMicProbeError("\(what): OSStatus \(status)") }
    }
}

private final class CaptureProbe: NSObject, SrdMicProbe, AVCaptureAudioDataOutputSampleBufferDelegate, @unchecked Sendable {
    private let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "com.ymat19.srdcompanion.capture-probe")
    private var onSamples: (@Sendable (Float, Double) -> Void)?
    private(set) var note = ""

    func start(_ onSamples: @escaping @Sendable (Float, Double) -> Void) throws {
        self.onSamples = onSamples
        let found = AVCaptureDevice.DiscoverySession(deviceTypes: [.microphone, .external], mediaType: .audio, position: .unspecified).devices
        guard let device = found.first(where: { $0.deviceType == .external }) ?? AVCaptureDevice.default(for: .audio) else {
            throw SrdMicProbeError("録音の機器が無い")
        }
        note = "機器 [\(found.map { "\($0.localizedName) \($0.deviceType.rawValue)" }.joined(separator: ", "))]、使った機器 \(device.localizedName)"
        session.beginConfiguration()
        session.usesApplicationAudioSession = false
        let input = try AVCaptureDeviceInput(device: device)
        let output = AVCaptureAudioDataOutput()
        guard session.canAddInput(input), session.canAddOutput(output) else {
            session.commitConfiguration()
            throw SrdMicProbeError("AVCaptureSession に入力か出力を追加できない")
        }
        session.addInput(input)
        session.addOutput(output)
        output.setSampleBufferDelegate(self, queue: queue)
        session.commitConfiguration()
        // startRunning は、開始が終わるまで戻らない。
        queue.async { [session] in session.startRunning() }
    }

    func stop() {
        queue.async { [self] in
            onSamples = nil
            session.stopRunning()
        }
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard let onSamples, let description = CMSampleBufferGetFormatDescription(sampleBuffer) else { return }
        let format = AVAudioFormat(cmAudioFormatDescription: description)
        let frames = AVAudioFrameCount(CMSampleBufferGetNumSamples(sampleBuffer))
        guard frames > 0, let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames) else { return }
        buffer.frameLength = frames
        guard CMSampleBufferCopyPCMDataIntoAudioBufferList(sampleBuffer, at: 0, frameCount: Int32(frames), into: buffer.mutableAudioBufferList) == noErr else { return }
        onSamples(Self.peak(buffer), Double(frames) / format.sampleRate)
    }

    private static func peak(_ buffer: AVAudioPCMBuffer) -> Float {
        var peak: Float = 0
        for list in UnsafeMutableAudioBufferListPointer(buffer.mutableAudioBufferList) {
            guard let data = list.mData else { continue }
            let bytes = Int(list.mDataByteSize)
            switch buffer.format.commonFormat {
            case .pcmFormatInt16:
                for value in UnsafeBufferPointer(start: data.assumingMemoryBound(to: Int16.self), count: bytes / 2) { peak = max(peak, Float(value.magnitude) / 32768) }
            case .pcmFormatFloat32:
                for value in UnsafeBufferPointer(start: data.assumingMemoryBound(to: Float.self), count: bytes / 4) { peak = max(peak, abs(value)) }
            default:
                // ほかの形式では、0 かどうかだけを調べる。
                if UnsafeRawBufferPointer(start: data, count: bytes).contains(where: { $0 != 0 }) { peak = 1 }
            }
        }
        return peak
    }
}

private final class RecorderProbe: SrdMicProbe {
    private static let interval = 0.1
    // 16 bit で 0 でない最小の値は約 -90 dB。それより小さければ、0 のサンプルだけとみなす。
    private static let silentPower: Float = -110
    private var recorder: AVAudioRecorder?
    private var timer: Timer?
    let note = "AVAudioRecorder"

    func start(_ onSamples: @escaping @Sendable (Float, Double) -> Void) throws {
        // /dev/null に書くと、音声がファイルに残らない。
        let recorder = try AVAudioRecorder(url: URL(fileURLWithPath: "/dev/null"), settings: [
            AVFormatIDKey: kAudioFormatAppleLossless, AVSampleRateKey: AVAudioSession.sharedInstance().sampleRate, AVNumberOfChannelsKey: 1,
        ])
        recorder.isMeteringEnabled = true
        guard recorder.record() else { throw SrdMicProbeError("AVAudioRecorder の record が false を返した") }
        self.recorder = recorder
        timer = Timer.scheduledTimer(withTimeInterval: Self.interval, repeats: true) { [weak recorder] _ in
            guard let recorder, recorder.isRecording else { return }
            recorder.updateMeters()
            let power = recorder.peakPower(forChannel: 0)
            onSamples(power <= Self.silentPower ? 0 : pow(10, power / 20), Self.interval)
        }
    }

    func stop() {
        timer?.invalidate()
        timer = nil
        recorder?.stop()
        recorder = nil
    }
}

private final class QueueProbe: SrdMicProbe {
    private var queue: AudioQueueRef?
    let note = "Audio Queue"

    func start(_ onSamples: @escaping @Sendable (Float, Double) -> Void) throws {
        let rate = AVAudioSession.sharedInstance().sampleRate
        var format = AudioStreamBasicDescription(
            mSampleRate: rate, mFormatID: kAudioFormatLinearPCM, mFormatFlags: kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
            mBytesPerPacket: 2, mFramesPerPacket: 1, mBytesPerFrame: 2, mChannelsPerFrame: 1, mBitsPerChannel: 16, mReserved: 0)
        var created: AudioQueueRef?
        try SrdMicProbeError.check(AudioQueueNewInputWithDispatchQueue(&created, &format, 0, DispatchQueue(label: "com.ymat19.srdcompanion.queue-probe")) { queue, buffer, _, _, _ in
            let count = Int(buffer.pointee.mAudioDataByteSize) / 2
            let samples = UnsafeBufferPointer(start: buffer.pointee.mAudioData.assumingMemoryBound(to: Int16.self), count: count)
            let peak = samples.reduce(Float(0)) { max($0, Float($1.magnitude) / 32768) }
            if count > 0 { onSamples(peak, Double(count) / rate) }
            AudioQueueEnqueueBuffer(queue, buffer, 0, nil)
        }, "AudioQueueNewInput")
        guard let created else { throw SrdMicProbeError("AudioQueueNewInput がキューを返さない") }
        queue = created
        for _ in 0..<3 {
            var buffer: AudioQueueBufferRef?
            try SrdMicProbeError.check(AudioQueueAllocateBuffer(created, UInt32(rate / 10) * 2, &buffer), "AudioQueueAllocateBuffer")
            if let buffer { try SrdMicProbeError.check(AudioQueueEnqueueBuffer(created, buffer, 0, nil), "AudioQueueEnqueueBuffer") }
        }
        try SrdMicProbeError.check(AudioQueueStart(created, nil), "AudioQueueStart")
    }

    func stop() {
        guard let queue else { return }
        AudioQueueStop(queue, true)
        AudioQueueDispose(queue, true)
        self.queue = nil
    }
}

// 入力と出力を 1 つの Audio Unit で同時に開く。出力は 0 のサンプルだけにする。
private final class DuplexProbe: SrdMicProbe {
    private let voiceProcessing: Bool
    private var unit: AUAudioUnit?
    private var samples: UnsafeMutablePointer<Float>?
    private var list: UnsafeMutablePointer<AudioBufferList>?
    private static let maxFrames: AUAudioFrameCount = 4096

    var note: String { voiceProcessing ? "VoiceProcessingIO" : "RemoteIO（入力と出力）" }

    init(voiceProcessing: Bool) {
        self.voiceProcessing = voiceProcessing
    }

    func start(_ onSamples: @escaping @Sendable (Float, Double) -> Void) throws {
        let unit = try AUAudioUnit(componentDescription: AudioComponentDescription(
            componentType: kAudioUnitType_Output, componentSubType: voiceProcessing ? kAudioUnitSubType_VoiceProcessingIO : kAudioUnitSubType_RemoteIO,
            componentManufacturer: kAudioUnitManufacturer_Apple, componentFlags: 0, componentFlagsMask: 0))
        unit.isInputEnabled = true
        unit.isOutputEnabled = true
        let rate = AVAudioSession.sharedInstance().sampleRate
        guard rate > 0, let format = AVAudioFormat(standardFormatWithSampleRate: rate, channels: 1) else {
            throw SrdMicProbeError("セッションのサンプルレートが \(rate) Hz")
        }
        try unit.outputBusses[1].setFormat(format)
        try unit.inputBusses[0].setFormat(format)
        unit.maximumFramesToRender = Self.maxFrames
        let samples = UnsafeMutablePointer<Float>.allocate(capacity: Int(Self.maxFrames))
        let list = UnsafeMutablePointer<AudioBufferList>.allocate(capacity: 1)
        list.initialize(to: AudioBufferList(mNumberBuffers: 1, mBuffers: AudioBuffer(mNumberChannels: 1, mDataByteSize: 0, mData: nil)))
        self.samples = samples
        self.list = list
        self.unit = unit
        unit.outputProvider = { flags, _, _, _, data in
            for buffer in UnsafeMutableAudioBufferListPointer(data) {
                if let bytes = buffer.mData { memset(bytes, 0, Int(buffer.mDataByteSize)) }
            }
            flags.pointee.insert(.unitRenderAction_OutputIsSilence)
            return noErr
        }
        let render = unit.renderBlock
        let deliver = DispatchQueue(label: "com.ymat19.srdcompanion.duplex-probe")
        unit.inputHandler = { flags, timestamp, frames, bus in
            guard frames <= Self.maxFrames else { return }
            list.pointee.mBuffers.mData = UnsafeMutableRawPointer(samples)
            list.pointee.mBuffers.mDataByteSize = frames * UInt32(MemoryLayout<Float>.size)
            guard render(flags, timestamp, frames, bus, list, nil) == noErr else { return }
            var peak: Float = 0
            for i in 0..<Int(frames) { peak = max(peak, abs(samples[i])) }
            let seconds = Double(frames) / rate
            // 数秒だけの確認なので、SrdInputUnit のようにロックもメモリの確保も避ける実装にはしていない。
            deliver.async { onSamples(peak, seconds) }
        }
        try unit.allocateRenderResources()
        try unit.startHardware()
    }

    func stop() {
        guard let unit else { return }
        unit.stopHardware()
        unit.inputHandler = nil
        unit.outputProvider = nil
        unit.deallocateRenderResources()
        self.unit = nil
        samples?.deallocate()
        list?.deallocate()
        samples = nil
        list = nil
    }
}
