#!/usr/bin/env bash
# sherpa-onnx と LiveKit WakeWord を、ios-testflight と同じバージョンと同じ手順で、最小の iOS アプリにリンクし、シミュレーターで両方の
# モデルを動かす。どちらも ONNX Runtime を使うので、片方の更新で、もう片方とリンクできなくなることがある。
# Unity がエクスポートした Xcode プロジェクト全体のリンクは、ios-testflight の ship だけが確認する。
# 使い方: link-check.sh <作業ディレクトリ>
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
# shellcheck source=wake-word.env
source "$here/wake-word.env"
work=$1
target=$(awk '/iOSTargetOSVersionString:/ {print $2}' "$root/app/ProjectSettings/ProjectSettings.asset")
mkdir -p "$work/Framework" "$work/App/Resources"

cat > "$work/Framework/LinkCheck.swift" <<'SWIFT'
import Foundation
import LiveKitWakeWord
import SherpaOnnx

// 音声は、ヘッダーの無い 16000 Hz、16 bit、モノラルの PCM で渡す。
@objc public final class LinkCheck: NSObject {
    @objc public static func run() -> Int32 {
        let resources = Bundle.main.bundleURL
        let pcm = try! Data(contentsOf: resources.appendingPathComponent("hey_livekit.pcm")).withUnsafeBytes { Array($0.bindMemory(to: Int16.self)) }
        let silence = [Int16](repeating: 0, count: 32_000)

        let silero = sherpaOnnxSileroVadModelConfig(model: resources.appendingPathComponent("silero_vad.onnx").path)
        var config = sherpaOnnxVadModelConfig(sileroVad: silero)
        let vad = SherpaOnnxVoiceActivityDetectorWrapper(config: &config, buffer_size_in_seconds: 30)
        let samples = (silence + pcm + silence).map { Float($0) / 32768 }
        for start in stride(from: 0, to: samples.count - 512, by: 512) { vad.acceptWaveform(samples: Array(samples[start..<start + 512])) }
        let voiced = !vad.isEmpty()

        var best: Float = 0
        do {
            let model = try WakeWordModel(models: [resources.appendingPathComponent("hey_livekit.onnx")], sampleRate: WakeWordModel.modelSampleRate, executionProvider: .cpu)
            let input = silence + pcm + silence
            for start in stride(from: 0, to: input.count - 1280, by: 1280) {
                best = max(best, try model.predict(Array(input[start..<start + 1280]))["hey_livekit"] ?? 0)
            }
        } catch {
            print("LINKCHECK WakeWordModel: \(error)")
        }
        let ok = voiced && best >= 0.5
        print("LINKCHECK \(ok ? "ok" : "ng") sherpa-onnx の VAD が発話を検出 \(voiced)、LiveKit WakeWord のスコアの最大 \(best)")
        return ok ? 0 : 1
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
say -v Samantha "hey livekit" -o "$work/voice.aiff"
afconvert -f WAVE -d LEI16@16000 -c 1 "$work/voice.aiff" "$work/voice.wav"
python3 -I -c 'import sys, wave; w = wave.open(sys.argv[1]); open(sys.argv[2], "wb").write(w.readframes(w.getnframes()))' "$work/voice.wav" "$work/App/Resources/hey_livekit.pcm"

bundle exec ruby "$here/link-check-project.rb" "$work" "$target" "$root/app/Assets/SrdCompanion/Editor/XcodePostprocess.cs"
"$here/wake-word.sh" install "$work"

build() {
  xcodebuild -quiet -project "$work/Unity-iPhone.xcodeproj" -scheme Unity-iPhone -configuration Release \
    -derivedDataPath "$work/derived" -clonedSourcePackagesDirPath "$work/packages" CODE_SIGNING_ALLOWED=NO "$@" build
}
# ship と同じ、実機の arm64 のリンク。
build -destination generic/platform=iOS
echo "実機向けにリンクできた"

device=$(xcrun simctl list devices available -j | python3 -I -c 'import json, sys
found = [d["udid"] for name, ds in json.load(sys.stdin)["devices"].items() if "iOS" in name for d in ds if d["name"].startswith("iPhone")]
print(found[-1])')
build -destination "id=$device"
xcrun simctl bootstatus "$device" -b > /dev/null
xcrun simctl install "$device" "$work/derived/Build/Products/Release-iphonesimulator/Unity-iPhone.app"
xcrun simctl launch --console-pty "$device" com.example.linkcheck | tee "$work/result.txt"
xcrun simctl shutdown "$device"
grep -q "LINKCHECK ok" "$work/result.txt"
