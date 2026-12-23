import AVFoundation
import AudioToolbox

// ELF-MN1 のマイクを、RemoteIO の Audio Unit（AUAudioUnit）で受け取る（Item 92）。
// AVAudioEngine の inputNode を使わないのは、経路の変更（理由 8）が来るとエンジンが止まり、開始し直したあとの入力が 0 の
// サンプルだけになることがあるため（ビルド 573〜648）。RemoteIO を使う既製の実装は、この経路の変更では Audio Unit を止めない。
// WebRTC（audio_device_ios.mm の HandleSampleRateChange）はサンプルレートとバッファーの長さが同じなら、JUCE
// （juce_Audio_ios.cpp の handleRouteChange）は理由が RouteConfigurationChange なら、何もしない。USB のマイクには、閉じて
// 開き直すと、挿し直すまで音が入らなくなる機種がある（https://bbs.archlinux.org/viewtopic.php?id=275997）。
final class SrdInputUnit: @unchecked Sendable {
    let sampleRate: Double
    let hardwareChannels: Int
    private let unit: AUAudioUnit
    private let ring: InputRing
    private let source: DispatchSourceUserDataAdd
    // 入力を作り直しても、前の入力の音声と並行して処理しないよう、キューは 1 つにする。
    private static let queue = DispatchQueue(label: "com.ymat19.srdcompanion.input", qos: .userInitiated)
    private static let maxFrames: AUAudioFrameCount = 4096

    init(session: AVAudioSession, onBuffer: @escaping (AVAudioPCMBuffer, InputTime) -> Void) throws {
        unit = try AUAudioUnit(componentDescription: AudioComponentDescription(
            componentType: kAudioUnitType_Output, componentSubType: kAudioUnitSubType_RemoteIO,
            componentManufacturer: kAudioUnitManufacturer_Apple, componentFlags: 0, componentFlagsMask: 0))
        // 返答の声は Unity が出力するので、入力だけを使う。
        unit.isInputEnabled = true
        unit.isOutputEnabled = false
        // unit.inputBusses[1].format で機器の形式を読まないのは、経路が USBAudio に決まっていても 0 Hz のままで、入力を 1 度も
        // 開けなかったため（ビルド 683）。WebRTC（audio_device_ios.mm）も、セッションのサンプルレートを使う。
        sampleRate = session.sampleRate
        hardwareChannels = session.inputNumberOfChannels
        guard sampleRate > 0, let format = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 1) else {
            throw PipelineError("セッションのサンプルレートが \(sampleRate) Hz")
        }
        try unit.outputBusses[1].setFormat(format)
        unit.maximumFramesToRender = Self.maxFrames

        let ring = InputRing(maxFrames: Int(Self.maxFrames))
        let source = DispatchSource.makeUserDataAddSource(queue: Self.queue)
        self.ring = ring
        self.source = source
        let render = unit.renderBlock
        // オーディオのスレッドで呼ばれるので、メモリの確保とロックをしない。feed はどちらも行うので、キューに渡す。
        unit.inputHandler = { flags, timestamp, frames, bus in
            guard frames <= Self.maxFrames else { return }
            ring.note(timestamp.pointee, frames: Int(frames))
            if render(flags, timestamp, frames, bus, ring.target(frames: frames), nil) == noErr, ring.commit(frames: Int(frames)) {
                source.add(data: 1)
            }
        }
        // source を強参照する。stop と同時に処理が始まっても、解放済みの source を読まない。循環参照は、stop の cancel で解ける。
        source.setEventHandler {
            ring.read(count: Int(source.data), format: format, onBuffer)
        }
        source.activate()
    }

    var isRunning: Bool { unit.isRunning }

    func start() throws {
        try unit.allocateRenderResources()
        try unit.startHardware()
    }

    func stop() {
        unit.stopHardware()
        unit.inputHandler = nil
        unit.deallocateRenderResources()
        source.cancel()
    }
}

// オーディオのスレッドが書き、キューが読む。書いた数は、DispatchSourceUserDataAdd で渡す。
private final class InputRing: @unchecked Sendable {
    // AVAudioEngine のタップと同じ長さにそろえる。
    private static let framesPerBuffer = 4096
    private static let slotCount = 32
    private let slots: [UnsafeMutablePointer<Float>]
    private let lengths: UnsafeMutablePointer<Int>
    private let list: UnsafeMutablePointer<AudioBufferList>
    // 1 つ分の時刻と、その中でコールバックが始まった位置。飛びは、受け取る側が前の 1 つ分の終わりと比べて調べる。
    private struct Times {
        var sampleTime = 0.0
        var hostTime: UInt64 = 0
        var rateScalar = 0.0
        var callbacks = 0
        var maxHostInterval: UInt64 = 0
        var callbackFrames = 0
    }
    private static let callbackLimit = 256
    private let times: UnsafeMutablePointer<Times>
    private let starts: UnsafeMutablePointer<Int>
    private var lastHostTime: UInt64 = 0
    private var writeIndex = 0
    private var filled = 0
    private var readIndex = 0

    init(maxFrames: Int) {
        let capacity = Self.framesPerBuffer + maxFrames
        slots = (0..<Self.slotCount).map { _ in
            let slot = UnsafeMutablePointer<Float>.allocate(capacity: capacity)
            slot.initialize(repeating: 0, count: capacity)
            return slot
        }
        lengths = .allocate(capacity: Self.slotCount)
        lengths.initialize(repeating: 0, count: Self.slotCount)
        times = .allocate(capacity: Self.slotCount)
        times.initialize(repeating: Times(), count: Self.slotCount)
        starts = .allocate(capacity: Self.slotCount * Self.callbackLimit)
        starts.initialize(repeating: 0, count: Self.slotCount * Self.callbackLimit)
        list = .allocate(capacity: 1)
        list.initialize(to: AudioBufferList(mNumberBuffers: 1, mBuffers: AudioBuffer(mNumberChannels: 1, mDataByteSize: 0, mData: nil)))
    }

    deinit {
        slots.forEach { $0.deallocate() }
        lengths.deallocate()
        times.deallocate()
        starts.deallocate()
        list.deallocate()
    }

    // オーディオのスレッドで、target の前に呼ぶ。
    func note(_ stamp: AudioTimeStamp, frames: Int) {
        let slot = times + writeIndex
        if filled == 0 {
            slot.pointee = Times(sampleTime: stamp.mSampleTime, hostTime: stamp.mHostTime, rateScalar: stamp.mFlags.contains(.rateScalarValid) ? stamp.mRateScalar : 0)
        }
        if lastHostTime > 0, stamp.mHostTime > lastHostTime {
            slot.pointee.maxHostInterval = max(slot.pointee.maxHostInterval, stamp.mHostTime - lastHostTime)
        }
        lastHostTime = stamp.mHostTime
        slot.pointee.callbackFrames = frames
        if slot.pointee.callbacks < Self.callbackLimit {
            starts[writeIndex * Self.callbackLimit + slot.pointee.callbacks] = filled
            slot.pointee.callbacks += 1
        }
    }

    func target(frames: AUAudioFrameCount) -> UnsafeMutablePointer<AudioBufferList> {
        list.pointee.mBuffers.mData = UnsafeMutableRawPointer(slots[writeIndex] + filled)
        list.pointee.mBuffers.mDataByteSize = frames * UInt32(MemoryLayout<Float>.size)
        return list
    }

    // 1 つ分がたまったら true。
    func commit(frames: Int) -> Bool {
        filled += frames
        guard filled >= Self.framesPerBuffer else { return false }
        lengths[writeIndex] = filled
        writeIndex = (writeIndex + 1) % Self.slotCount
        filled = 0
        return true
    }

    func read(count: Int, format: AVAudioFormat, _ onBuffer: (AVAudioPCMBuffer, InputTime) -> Void) {
        // キューが約 3 秒より遅れたら、上書きされた分は読まない。
        let lost = max(0, count - (Self.slotCount - 1))
        readIndex = (readIndex + lost) % Self.slotCount
        for _ in 0..<(count - lost) {
            let length = lengths[readIndex]
            if let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(length)), let samples = buffer.floatChannelData?[0] {
                samples.update(from: slots[readIndex], count: length)
                buffer.frameLength = AVAudioFrameCount(length)
                let time = times[readIndex]
                onBuffer(buffer, InputTime(
                    sampleTime: time.sampleTime, hostSeconds: AVAudioTime.seconds(forHostTime: time.hostTime), rateScalar: time.rateScalar,
                    callbackStarts: (0..<time.callbacks).map { starts[readIndex * Self.callbackLimit + $0] },
                    maxCallbackInterval: AVAudioTime.seconds(forHostTime: time.maxHostInterval),
                    callbackSeconds: Double(time.callbackFrames) / format.sampleRate))
            }
            readIndex = (readIndex + 1) % Self.slotCount
        }
    }
}
