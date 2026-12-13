import AVFoundation
import Foundation
import Speech

// TranscriptionView.cs から呼ぶ。出来事は (種類, 文字) の組で C# に返す。
// 種類は permission、model、format、listening、level（"音量 dB|認識に渡した秒数"）、partial、final、error。
// 音声の流し方は、Apple の見本 "Bringing advanced speech-to-text capabilities to your app" に合わせている。
public typealias SrdSpeechCallback = @convention(c) (UnsafePointer<CChar>?, UnsafePointer<CChar>?) -> Void

@_cdecl("SrdSpeech_Start")
public func SrdSpeech_Start(_ callback: SrdSpeechCallback, _ locale: UnsafePointer<CChar>) {
    SrdSpeech.shared.start(callback: callback, localeIdentifier: String(cString: locale))
}

final class SrdSpeech: @unchecked Sendable {
    static let shared = SrdSpeech()

    private var callback: SrdSpeechCallback?
    private let engine = AVAudioEngine()
    private var converter: AVAudioConverter?
    private var progressObservation: NSKeyValueObservation?

    // 以下はマイクのスレッドと、画面へ知らせるループの両方が触るので、lock の中で触る。
    private let lock = NSLock()
    private var peak: Float = 0
    private var fedSeconds: Double = 0
    private var conversionFailed = false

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
        emit("permission", "waiting")
        guard await AVAudioApplication.requestRecordPermission() else {
            emit("permission", "DENIED - allow Microphone in Settings > SrdCompanion")
            return
        }
        emit("permission", "granted")

        guard SpeechTranscriber.isAvailable else {
            emit("error", "SpeechTranscriber is not available on this device")
            return
        }
        guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: Locale(identifier: localeIdentifier)) else {
            emit("error", "SpeechTranscriber does not support \(localeIdentifier)")
            return
        }
        let transcriber = SpeechTranscriber(
            locale: locale, transcriptionOptions: [], reportingOptions: [.volatileResults], attributeOptions: [])
        let analyzer = SpeechAnalyzer(modules: [transcriber])

        if let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) {
            emit("model", "downloading 0%")
            progressObservation = request.progress.observe(\.fractionCompleted) { [weak self] progress, _ in
                self?.emit("model", "downloading \(Int(progress.fractionCompleted * 100))%")
            }
            try await request.downloadAndInstall()
            progressObservation = nil
        }
        emit("model", "installed (\(locale.identifier))")

        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber]) else {
            emit("error", "SpeechAnalyzer has no compatible audio format")
            return
        }
        let (sequence, input) = AsyncStream.makeStream(of: AnalyzerInput.self)

        Task {
            do {
                for try await result in transcriber.results {
                    emit(result.isFinal ? "final" : "partial", String(result.text.characters))
                }
                emit("error", "transcriber results ended")
            } catch {
                emit("error", "transcriber failed: \(error)")
            }
        }
        try await analyzer.start(inputSequence: sequence)

        let session = AVAudioSession.sharedInstance()
        try session.setCategory(.playAndRecord, mode: .spokenAudio)
        try session.setActive(true, options: .notifyOthersOnDeactivation)

        let node = engine.inputNode
        let micFormat = node.outputFormat(forBus: 0)
        emit("format", "mic \(Self.describe(micFormat)) -> analyzer \(Self.describe(format))")
        node.installTap(onBus: 0, bufferSize: 4096, format: micFormat) { [weak self] buffer, _ in
            self?.feed(buffer, format: format, input: input)
        }
        engine.prepare()
        try engine.start()
        emit("listening", "open")

        while true {
            try await Task.sleep(for: .milliseconds(250))
            lock.lock()
            let level = peak > 0 ? 20 * log10(peak) : -160
            let seconds = fedSeconds
            let failed = conversionFailed
            peak = 0
            lock.unlock()
            emit("level", String(format: "%.0f|%.1f", level, seconds))
            if failed {
                emit("error", "audio conversion to the analyzer format failed")
            }
        }
    }

    private func feed(_ buffer: AVAudioPCMBuffer, format: AVAudioFormat, input: AsyncStream<AnalyzerInput>.Continuation) {
        var bufferPeak: Float = 0
        if let samples = buffer.floatChannelData?[0] {
            for i in 0..<Int(buffer.frameLength) {
                bufferPeak = max(bufferPeak, abs(samples[i]))
            }
        }
        do {
            let converted = try convert(buffer, to: format)
            input.yield(AnalyzerInput(buffer: converted))
            lock.lock()
            peak = max(peak, bufferPeak)
            fedSeconds += Double(converted.frameLength) / format.sampleRate
            lock.unlock()
        } catch {
            lock.lock()
            conversionFailed = true
            lock.unlock()
        }
    }

    // Apple の見本の BufferConverter と同じ。
    private func convert(_ buffer: AVAudioPCMBuffer, to format: AVAudioFormat) throws -> AVAudioPCMBuffer {
        guard buffer.format != format else {
            return buffer
        }
        if converter == nil || converter?.outputFormat != format {
            converter = AVAudioConverter(from: buffer.format, to: format)
            converter?.primeMethod = .none
        }
        guard let converter else {
            throw NSError(domain: "SrdSpeech", code: 1)
        }
        let capacity = AVAudioFrameCount((Double(buffer.frameLength) * format.sampleRate / buffer.format.sampleRate).rounded(.up))
        guard let converted = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else {
            throw NSError(domain: "SrdSpeech", code: 2)
        }
        var conversionError: NSError?
        var supplied = false
        let status = converter.convert(to: converted, error: &conversionError) { _, status in
            defer { supplied = true }
            status.pointee = supplied ? .noDataNow : .haveData
            return supplied ? nil : buffer
        }
        if status == .error {
            throw conversionError ?? NSError(domain: "SrdSpeech", code: 3)
        }
        return converted
    }

    private static func describe(_ format: AVAudioFormat) -> String {
        "\(Int(format.sampleRate))Hz \(format.channelCount)ch \(format.commonFormat.rawValue)"
    }

    private func emit(_ kind: String, _ text: String) {
        guard let callback else { return }
        kind.withCString { k in
            text.withCString { t in callback(k, t) }
        }
    }
}
