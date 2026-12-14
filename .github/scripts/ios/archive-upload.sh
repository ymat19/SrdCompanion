#!/usr/bin/env bash
# 署名を当てた Xcode プロジェクトを archive し、-exportArchive で App Store Connect に送る。
# 使い方: archive-upload.sh <Xcode プロジェクトのディレクトリ> <プロファイル名>
# ExportOptions.plist の destination が upload なので、-exportArchive が ipa を作って、そのまま送る
# （Xcode 10 からの xcodebuild の機能）。認証は ASC_KEY_ID・ASC_ISSUER_ID・ASC_KEY_P8 の API キー。
# fastlane の gym は毎回 resolvePackageDependencies と showBuildSettings を走らせて遅いので、xcodebuild を直接呼ぶ。
set -euo pipefail
project="$1/Unity-iPhone.xcodeproj"
archive="$RUNNER_TEMP/SrdCompanion.xcarchive"
options="$RUNNER_TEMP/ExportOptions.plist"
key="$RUNNER_TEMP/AuthKey_$ASC_KEY_ID.p8"
trap 'rm -f "$key"' EXIT
(umask 077; printf '%s\n' "$ASC_KEY_P8" > "$key")
# dSYM は作らない。MVP の間はクラッシュの記号化より配布の速さを取る。
SECONDS=0
xcodebuild archive -project "$project" -scheme Unity-iPhone -configuration Release \
  -destination generic/platform=iOS -archivePath "$archive" -derivedDataPath "$RUNNER_TEMP/dd" \
  DEBUG_INFORMATION_FORMAT=dwarf | xcbeautify --is-ci
echo "archive: ${SECONDS} 秒"
cp "$(dirname "$0")/ExportOptions.plist" "$options"
plutil -replace teamID -string "$TEAM_ID" "$options"
plutil -replace provisioningProfiles -json "{\"$BUNDLE_ID\": \"$2\"}" "$options"
SECONDS=0
xcodebuild -exportArchive -archivePath "$archive" -exportOptionsPlist "$options" -exportPath "$RUNNER_TEMP/export" \
  -authenticationKeyPath "$key" -authenticationKeyID "$ASC_KEY_ID" -authenticationKeyIssuerID "$ASC_ISSUER_ID" \
  | xcbeautify --is-ci
echo "export と送信: ${SECONDS} 秒"
