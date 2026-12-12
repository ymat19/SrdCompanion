// 端末内の音声認識（iOS 26 以降の SpeechAnalyzer）。ChatdollKit の SpeechListener の差し込み口
// （SpeechListenerBase.ProcessTranscriptionAsync: 区切った1発話の音を文字にする）から呼ぶ。
// マイクの取り込みと回り込み除去は ChatdollKit のネイティブマイク（IOSMicrophoneProvider）、再生は Unity の AudioSource。
// SpeechTranscriber に対応しない端末（シミュレータを含む）では、Apple の文書どおり DictationTranscriber を使う。

import AVFoundation
import Foundation
import Speech
import UIKit

/// 認識の結果。id は依頼ごとの番号、text は結果（失敗なら nil）、error は失敗の理由（成功なら nil）
public typealias SrdcSpeechCallback = @convention(c) (Int32, UnsafePointer<CChar>?, UnsafePointer<CChar>?) -> Void

private enum SrdcSpeechError: LocalizedError {
    case unsupportedLocale, noFormat
    var errorDescription: String? {
        switch self {
        case .unsupportedLocale: return "ja_JP の音声認識に対応していない"
        case .noFormat: return "音声認識の入力形式を決められない"
        }
    }
}

private actor SrdcSpeech {
    static let shared = SrdcSpeech()
    private var assetsReady = false

    /// 毎回新しいモジュールと SpeechAnalyzer を作る（1つの解析は入力の終わりで閉じるため）
    private func makeModule() async throws -> (any SpeechModule, @Sendable () async throws -> String) {
        let ja = Locale(identifier: "ja_JP")
        if SpeechTranscriber.isAvailable {
            guard let locale = await SpeechTranscriber.supportedLocale(equivalentTo: ja) else { throw SrdcSpeechError.unsupportedLocale }
            let t = SpeechTranscriber(locale: locale, transcriptionOptions: [], reportingOptions: [], attributeOptions: [])
            return (t, {
                var text = ""
                for try await r in t.results where r.isFinal { text += String(r.text.characters) }
                return text
            })
        }
        guard let locale = await DictationTranscriber.supportedLocale(equivalentTo: ja) else { throw SrdcSpeechError.unsupportedLocale }
        let t = DictationTranscriber(locale: locale, preset: .shortDictation)
        return (t, {
            var text = ""
            for try await r in t.results where r.isFinal { text += String(r.text.characters) }
            return text
        })
    }

    func transcribe(samples: [Float], sampleRate: Double) async throws -> String {
        let (module, read) = try await makeModule()
        if !assetsReady {
            if let request = try await AssetInventory.assetInstallationRequest(supporting: [module]) {
                try await request.downloadAndInstall()
            }
            assetsReady = true
        }
        guard let target = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [module]),
              let srcFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sampleRate, channels: 1, interleaved: false),
              let src = AVAudioPCMBuffer(pcmFormat: srcFormat, frameCapacity: AVAudioFrameCount(samples.count))
        else { throw SrdcSpeechError.noFormat }
        src.frameLength = AVAudioFrameCount(samples.count)
        samples.withUnsafeBufferPointer { src.floatChannelData![0].update(from: $0.baseAddress!, count: samples.count) }

        var input = src
        if target != srcFormat, let converter = AVAudioConverter(from: srcFormat, to: target) {
            let capacity = AVAudioFrameCount(Double(samples.count) * target.sampleRate / sampleRate) + 1024
            guard let out = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: capacity) else { throw SrdcSpeechError.noFormat }
            var consumed = false
            var error: NSError?
            converter.convert(to: out, error: &error) { _, status in
                if consumed { status.pointee = .endOfStream; return nil }
                consumed = true
                status.pointee = .haveData
                return src
            }
            if let error { throw error }
            input = out
        }

        let analyzer = SpeechAnalyzer(modules: [module])
        let (stream, continuation) = AsyncStream<AnalyzerInput>.makeStream()
        async let text = read()
        try await analyzer.prepareToAnalyze(in: target)
        try await analyzer.start(inputSequence: stream)
        continuation.yield(AnalyzerInput(buffer: input))
        continuation.finish()
        try await analyzer.finalizeAndFinishThroughEndOfInput()
        return try await text
    }
}

/// 1発話（モノラル float、-1〜1）を文字にする。結果は callback で（どのスレッドかは決めない）
@_cdecl("srdc_speech_transcribe")
public func srdc_speech_transcribe(_ id: Int32, _ samples: UnsafePointer<Float>?, _ count: Int32, _ sampleRate: Int32, _ callback: SrdcSpeechCallback?) {
    guard let callback else { return }
    let copy = samples.map { Array(UnsafeBufferPointer(start: $0, count: Int(count))) } ?? []
    Task {
        do {
            let text = try await SrdcSpeech.shared.transcribe(samples: copy, sampleRate: Double(sampleRate))
            text.withCString { callback(id, $0, nil) }
        } catch {
            error.localizedDescription.withCString { callback(id, nil, $0) }
        }
    }
}

/// 起動時に1回だけ呼ぶ。マイクと音声認識の許可を求め（済んでいればすぐ返る）、結果を callback で返す。
/// 0: 両方許可、1: マイクが許可されていない、2: 音声認識が許可されていない
public typealias SrdcAppCallback = @convention(c) (Int32) -> Void

@_cdecl("srdc_app_prepare")
public func srdc_app_prepare(_ callback: SrdcAppCallback?) {
    guard let callback else { return }
    Task {
        guard await AVAudioApplication.requestRecordPermission() else { callback(1); return }
        let speech = await withCheckedContinuation { c in SFSpeechRecognizer.requestAuthorization { c.resume(returning: $0) } }
        callback(speech == .authorized ? 0 : 2)
    }
}
