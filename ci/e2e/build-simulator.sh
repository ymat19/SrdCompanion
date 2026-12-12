#!/usr/bin/env bash
# e2e 用のシミュレータ版をビルドする。出力は $RUNNER_TEMP/dd/Build/Products/Release-iphonesimulator。
# このファイルはビルド済みの .app のキャッシュの鍵に入る（ios.yml の e2e）。ビルドの仕方を変えれば鍵も変わる。
# 配信する実機版（TestFlight）と同じ Release 構成で作る。e2e は配る版と同じ作りを確かめる。
# Debug 構成では UnityFramework が Development の扱い（最適化なし）になり、配る版と別物になるうえ、
# 起動の要求からアプリの最初のログまで（Unity のコードが動く前）に約 40 秒かかって XCUITest の起動待ちで落ちていた
set -euo pipefail
xcodebuild -project ios-sim/Unity-iPhone.xcodeproj -scheme Unity-iPhone -configuration Release \
  -sdk iphonesimulator -destination 'generic/platform=iOS Simulator' -derivedDataPath "$RUNNER_TEMP/dd" \
  ARCHS=arm64 CODE_SIGNING_ALLOWED=NO build > "$RUNNER_TEMP/xcodebuild.log" 2>&1 || {
    grep -E "error:|Undefined symbols|ld: " "$RUNNER_TEMP/xcodebuild.log" | head -80
    tail -60 "$RUNNER_TEMP/xcodebuild.log"
    exit 1
  }
tail -5 "$RUNNER_TEMP/xcodebuild.log"
