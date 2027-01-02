#!/usr/bin/env bash
# LiveKit WakeWord の Swift クライアントを、ローカルの Swift Package にする。ソースは変えず、リポジトリにもコピーしない。
# LiveKit WakeWord の Package.swift をそのまま使わないのは、依存する ONNX Runtime（tryAGI/onnxruntime-swift-package-manager）と、
# sherpa-onnx が依存する ONNX Runtime（csukuangfj/onnxruntime-libs）が、どちらも onnxruntime.framework という名前の静的ライブラリで、
# 1 つのアプリに両方をリンクできないためである。ONNX Runtime の本体だけを、sherpa-onnx と同じものに替える。
# 使い方: wake-word.sh package <出力先>                    <出力先>/LiveKitWakeWord に Swift Package を作る
#         wake-word.sh install <Xcode プロジェクトのディレクトリ>   Xcode プロジェクトの中に作り、UnityFramework にリンクする
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
# shellcheck source=wake-word.env
source "$here/wake-word.env"

fetch() {
  local actual try
  # CI のランナーから github.com に接続できず、1 回で失敗したことがある（ios-plugins の 53261676008）。git clone には、接続をリトライする
  # オプションが無い。失敗した clone は、作りかけのディレクトリを自分で消す。
  for try in 1 2 3; do
    git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$2" "$1" "$4" && break
    [ "$try" -lt 3 ] || { echo "$1 を 3 回 clone できなかった" >&2; exit 1; }
    sleep $((try * 10))
  done
  actual=$(git -C "$4" rev-parse HEAD)
  [ "$actual" = "$3" ] || { echo "$1 のタグ $2 のコミットが $actual で、wake-word.env の $3 と違う" >&2; exit 1; }
}

package() {
  local out="$1/LiveKitWakeWord" work
  work=$(mktemp -d)
  fetch "$WAKE_WORD_URL" "$WAKE_WORD_TAG" "$WAKE_WORD_COMMIT" "$work/wakeword"
  fetch "$ORT_BINDINGS_URL" "$ORT_BINDINGS_TAG" "$ORT_BINDINGS_COMMIT" "$work/ort"
  rm -rf "$out"
  mkdir -p "$out"
  cp -R "$work/wakeword/client/swift/Sources/LiveKitWakeWord" "$out/LiveKitWakeWord"
  cp "$work/wakeword/LICENSE" "$out/LICENSE-LiveKitWakeWord"
  cp -R "$work/ort/objectivec" "$out/objectivec"
  cp "$work/ort/LICENSE" "$out/LICENSE-onnxruntime" 2>/dev/null || true
  rm -rf "$work"
  # OnnxRuntimeBindings の exclude と SPM_BUILD は、tryAGI/onnxruntime-swift-package-manager の Package.swift と同じ。
  cat > "$out/Package.swift" <<SWIFT
// swift-tools-version: 5.9
import PackageDescription

let package = Package(
  name: "LiveKitWakeWord",
  platforms: [.iOS(.v16)],
  products: [.library(name: "LiveKitWakeWord", type: .static, targets: ["LiveKitWakeWord"])],
  dependencies: [.package(url: "$ORT_LIBS_URL", exact: "$ORT_LIBS_VERSION")],
  targets: [
    .target(
      name: "OnnxRuntimeBindings",
      dependencies: [.product(name: "onnxruntime-ios", package: "onnxruntime-libs")],
      path: "objectivec",
      exclude: [
        "ReadMe.md", "format_objc.sh", "test", "docs", "ort_checkpoint.mm", "ort_checkpoint_internal.h",
        "ort_training_session_internal.h", "ort_training_session.mm", "include/ort_checkpoint.h",
        "include/ort_training_session.h", "include/onnxruntime_training.h",
      ],
      cxxSettings: [.define("SPM_BUILD")]
    ),
    .target(name: "LiveKitWakeWord", dependencies: ["OnnxRuntimeBindings"], path: "LiveKitWakeWord"),
  ],
  cxxLanguageStandard: .cxx17
)
SWIFT
}

case "$1" in
  package)
    package "$2"
    ;;
  install)
    package "$2"
    # Unity の PBXProject には、ローカルの Swift Package を足す API が無い（AddRemotePackageReferenceAtVersion など、URL の API だけ）
    # ので、fastlane が依存している xcodeproj で足す。
    bundle exec ruby "$here/wake-word-link.rb" "$2/Unity-iPhone.xcodeproj" LiveKitWakeWord
    ;;
  *)
    echo "使い方: $0 package <出力先> | install <Xcode プロジェクト>" >&2
    exit 2
    ;;
esac
