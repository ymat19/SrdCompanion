#!/usr/bin/env bash
# sherpa-onnx と LiveKit WakeWord を、ios-testflight と同じバージョンと同じ手順で、最小の iOS アプリにリンクし、シミュレーターで両方の
# モデルを動かす。どちらも ONNX Runtime を使うので、片方の更新で、もう片方とリンクできなくなることがある。
# Unity がエクスポートした Xcode プロジェクト全体のリンクは、ios-testflight の ship だけが確認する。
# 使い方: link-check.sh project <作業ディレクトリ>     Xcode プロジェクトを作る
#         link-check.sh device <作業ディレクトリ>      実機向けにリンクする
#         link-check.sh simulator <作業ディレクトリ>   シミュレーターで動かす
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
# shellcheck source=wake-word.env
source "$here/wake-word.env"
work=$2
target=$(awk '/iOSTargetOSVersionString:/ {print $2}' "$root/app/ProjectSettings/ProjectSettings.asset")

project() {
  mkdir -p "$work/Framework" "$work/App/Resources"
  cat > "$work/Framework/LinkCheck.swift" <<'SWIFT'
import Foundation
import LiveKitWakeWord
import SherpaOnnx

// 音声は、ヘッダーの無い 16000 Hz、16 bit、モノラルの PCM で渡す。
@objc public final class LinkCheck: NSObject {
    @objc public static func run() -> Int32 {
        do {
            let positive = try score("positive"), negative = try score("negative"), voiced = try hearsVoice("positive")
            // LiveKit WakeWord 2.2.0 の Python のクライアントに、同じ音声を同じ長さずつ渡したときの値（onnxruntime 1.32.0 で計算）。
            // ONNX Runtime の本体を替えても、結果が変わらないことを確認する。
            let ok = voiced && abs(positive - 0.9517) < 0.01 && abs(negative - 0.3416) < 0.01
            print("LINKCHECK \(ok ? "ok" : "ng") sherpa-onnx の VAD が発話を検出 \(voiced)、LiveKit WakeWord のスコアの最大 positive \(positive)、negative \(negative)")
            return ok ? 0 : 1
        } catch {
            print("LINKCHECK ng \(error)")
            return 1
        }
    }

    private static func resource(_ name: String) -> URL { Bundle.main.bundleURL.appendingPathComponent(name) }

    // 前後に 2 秒の無音を足す。
    private static func audio(_ name: String) throws -> [Int16] {
        let silence = [Int16](repeating: 0, count: 32_000)
        return silence + (try Data(contentsOf: resource(name + ".pcm"))).withUnsafeBytes { Array($0.bindMemory(to: Int16.self)) } + silence
    }

    private static func score(_ name: String) throws -> Float {
        let model = try WakeWordModel(models: [resource("hey_livekit.onnx")], sampleRate: WakeWordModel.modelSampleRate, executionProvider: .cpu)
        let input = try audio(name)
        return try stride(from: 0, to: input.count - 1280, by: 1280).map { try model.predict(Array(input[$0..<$0 + 1280]))["hey_livekit"] ?? 0 }.max() ?? 0
    }

    private static func hearsVoice(_ name: String) throws -> Bool {
        var config = sherpaOnnxVadModelConfig(sileroVad: sherpaOnnxSileroVadModelConfig(model: resource("silero_vad.onnx").path))
        let vad = SherpaOnnxVoiceActivityDetectorWrapper(config: &config, buffer_size_in_seconds: 30)
        let samples = try audio(name).map { Float($0) / 32768 }
        for start in stride(from: 0, to: samples.count - 512, by: 512) { vad.acceptWaveform(samples: Array(samples[start..<start + 512])) }
        return !vad.isEmpty()
    }
}
SWIFT
  cat > "$work/App/main.swift" <<'SWIFT'
import Foundation
import UnityFramework

setvbuf(stdout, nil, _IONBF, 0)
exit(LinkCheck.run())
SWIFT

  # sherpa-onnx の VAD が使うモデルは、非公開の素材リポジトリのものと同じ版を、配布元から取得する。
  curl -fsSL -o "$work/App/Resources/silero_vad.onnx" https://raw.githubusercontent.com/snakers4/silero-vad/v6.2.1/src/silero_vad/data/silero_vad.onnx
  curl -fsSL -o "$work/App/Resources/hey_livekit.onnx" "https://raw.githubusercontent.com/livekit/livekit-wakeword/$WAKE_WORD_COMMIT/models/hey_livekit.onnx"
  for name in positive negative; do
    curl -fsSL -o "$work/$name.wav" "https://raw.githubusercontent.com/livekit/livekit-wakeword/$WAKE_WORD_COMMIT/client/python/tests/fixtures/$name.wav"
    python3 -I -c 'import sys, wave; w = wave.open(sys.argv[1]); open(sys.argv[2], "wb").write(w.readframes(w.getnframes()))' "$work/$name.wav" "$work/App/Resources/$name.pcm"
  done

  bundle exec ruby "$here/link-check-project.rb" "$work" "$target" "$root/app/Assets/SrdCompanion/Editor/XcodePostprocess.cs"
  "$here/wake-word.sh" install "$work"
}

build() {
  xcodebuild -quiet -project "$work/Unity-iPhone.xcodeproj" -scheme Unity-iPhone -configuration Release \
    -derivedDataPath "$work/derived" -clonedSourcePackagesDirPath "$work/packages" CODE_SIGNING_ALLOWED=NO "$@" build
}

simulator() {
  device=$(xcrun simctl list devices available -j | python3 -I -c 'import json, sys
found = [d["udid"] for name, ds in json.load(sys.stdin)["devices"].items() if "iOS" in name for d in ds if d["name"].startswith("iPhone")]
print(found[-1])')
  build -destination "id=$device"
  xcrun simctl bootstatus "$device" -b > /dev/null
  # アプリとして起動（simctl launch）せず、コマンドとして実行（simctl spawn）する。launch は、確認の結果を出さずに終わることがあった
  # （run 53194738596、53216400423。起動の時間切れか、出力の取りこぼしか、異常終了かは、ログから区別できない）。main.swift は画面を出さないので、
  # アプリとして起動する必要が無い。spawn は、起動の時間の制限を受けず、プロセスの終了コードを返す。
  xcrun simctl spawn "$device" "$work/derived/Build/Products/Release-iphonesimulator/Unity-iPhone.app/Unity-iPhone"
  xcrun simctl shutdown "$device"
}

case "$1" in
  project)
    project
    ;;
  device)
    # ship と同じ、実機の arm64 のリンク。
    build -destination generic/platform=iOS
    ;;
  simulator)
    simulator
    ;;
  *)
    echo "使い方: $0 project | device | simulator <作業ディレクトリ>" >&2
    exit 2
    ;;
esac
