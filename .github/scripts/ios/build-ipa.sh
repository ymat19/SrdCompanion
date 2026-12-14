#!/usr/bin/env bash
# 署名を当てた Xcode プロジェクトから、App Store デプロイ用の ipa を作る。
# 使い方: build-ipa.sh <Xcode プロジェクトのディレクトリ> <プロファイル名> <ipa の出力先>
# fastlane の gym は毎回 resolvePackageDependencies と showBuildSettings を走らせて遅いので、xcodebuild を直接呼ぶ。
set -euo pipefail
project="$1/Unity-iPhone.xcodeproj"
archive="$RUNNER_TEMP/SrdCompanion.xcarchive"
options="$RUNNER_TEMP/ExportOptions.plist"
# dSYM は作らない。MVP の間はクラッシュの記号化よりデプロイの速さを取る。
xcodebuild archive -project "$project" -scheme Unity-iPhone -configuration Release \
  -destination generic/platform=iOS -archivePath "$archive" -derivedDataPath "$RUNNER_TEMP/dd" \
  DEBUG_INFORMATION_FORMAT=dwarf | xcbeautify --is-ci
cp "$(dirname "$0")/ExportOptions.plist" "$options"
plutil -replace teamID -string "$TEAM_ID" "$options"
plutil -replace provisioningProfiles -json "{\"$BUNDLE_ID\": \"$2\"}" "$options"
xcodebuild -exportArchive -archivePath "$archive" -exportOptionsPlist "$options" -exportPath "$3" | xcbeautify --is-ci
