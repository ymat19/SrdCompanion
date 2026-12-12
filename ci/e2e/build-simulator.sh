#!/usr/bin/env bash
# e2e 用のシミュレータ版をビルドする。出力は $RUNNER_TEMP/dd/Build/Products/Debug-iphonesimulator。
# このファイルはビルド済みの .app のキャッシュの鍵に入る（ios.yml の e2e）。ビルドの仕方を変えれば鍵も変わる。
# 検証用のシミュレータ版は Debug 構成で作る（C++ の最適化を省いてコンパイルを短くする）。
# 配信する実機版は Release のまま。シミュレータはもともとアーキテクチャも実行環境も実機と違う検証用のビルド
set -euo pipefail
xcodebuild -project ios-sim/Unity-iPhone.xcodeproj -scheme Unity-iPhone -configuration Debug \
  -sdk iphonesimulator -destination 'generic/platform=iOS Simulator' -derivedDataPath "$RUNNER_TEMP/dd" \
  ARCHS=arm64 CODE_SIGNING_ALLOWED=NO build > "$RUNNER_TEMP/xcodebuild.log" 2>&1 || {
    grep -E "error:|Undefined symbols|ld: " "$RUNNER_TEMP/xcodebuild.log" | head -80
    tail -60 "$RUNNER_TEMP/xcodebuild.log"
    exit 1
  }
tail -5 "$RUNNER_TEMP/xcodebuild.log"
