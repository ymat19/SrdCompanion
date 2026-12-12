#!/usr/bin/env bash
# unityci/editor コンテナの中で実行する: ライセンス認証 → iOS 用 Xcode プロジェクトの書き出し → ライセンス返却。
# 環境変数: UNITY_LICENSE（.ulf の中身）、UNITY_EMAIL、UNITY_PASSWORD（あればシリアル認証）、PROJECT_PATH、BUILD_OUTPUT、BUILD_OUTPUT_SIM（あれば e2e 用のシミュレータ版も）
# 秘密情報は表示しない。
set -euo pipefail

PROJECT_PATH="${PROJECT_PATH:-/github/workspace/unity}"
BUILD_OUTPUT="${BUILD_OUTPUT:-/github/workspace/build/ios}"
export BUILD_OUTPUT
SERIAL_ACTIVATED=0

activate() {
  if [[ -n "${UNITY_PASSWORD:-}" && -n "${UNITY_EMAIL:-}" && -n "${UNITY_LICENSE:-}" ]]; then
    # GameCI と同じく、.ulf からシリアルを取り出してアカウントで認証する
    local serial
    serial=$(printf '%s' "$UNITY_LICENSE" | grep -oP '(?<=<DeveloperData Value=")[^"]*' | base64 -d | tail -c +5)
    echo "::add-mask::$serial"
    echo "Activating with serial (account)"
    unity-editor -batchmode -nographics -quit -logFile /dev/stdout \
      -serial "$serial" -username "$UNITY_EMAIL" -password "$UNITY_PASSWORD" -projectPath /tmp/blank >/tmp/activate.log 2>&1 || {
        grep -iE "licens|error" /tmp/activate.log | grep -viE "serial|password" | tail -30
        return 1
      }
    SERIAL_ACTIVATED=1
  elif [[ -n "${UNITY_LICENSE:-}" ]]; then
    # パスワードなし: 登録済みの .ulf をそのまま置く
    echo "::warning::UNITY_PASSWORD が無いので .ulf をそのまま使う（作ったマシン以外では Machine bindings で失敗する）"
    echo "Installing license file (.ulf)"
    for dir in "$HOME/.local/share/unity3d/Unity" /root/.local/share/unity3d/Unity; do
      mkdir -p "$dir"
      printf '%s' "$UNITY_LICENSE" > "$dir/Unity_lic.ulf"
      chmod 600 "$dir/Unity_lic.ulf"
    done
    mkdir -p /tmp/ulf && printf '%s' "$UNITY_LICENSE" > /tmp/ulf/Unity_lic.ulf
    unity-editor -batchmode -nographics -quit -logFile /dev/stdout -manualLicenseFile /tmp/ulf/Unity_lic.ulf >/tmp/activate.log 2>&1 || true
    rm -f /tmp/ulf/Unity_lic.ulf
    grep -iE "licens" /tmp/activate.log | tail -20 || true
  else
    echo "::error::UNITY_LICENSE が無い"
    return 1
  fi
}

return_license() {
  if [[ "$SERIAL_ACTIVATED" == 1 ]]; then
    unity-editor -batchmode -nographics -quit -logFile /dev/stdout -returnlicense \
      -username "$UNITY_EMAIL" -password "$UNITY_PASSWORD" -projectPath /tmp/blank >/dev/null 2>&1 || true
  fi
}
trap return_license EXIT

# UNITY_LICENSE は .ulf の XML そのものか、その base64
if [[ -n "${UNITY_LICENSE:-}" && "${UNITY_LICENSE:0:1}" != "<" ]]; then
  UNITY_LICENSE=$(printf '%s' "$UNITY_LICENSE" | base64 -d)
fi
mkdir -p /tmp/blank/Assets
activate

echo "Building iOS Xcode project"
set +e
unity-editor -batchmode -nographics -logFile /tmp/build.log \
  -projectPath "$PROJECT_PATH" -buildTarget iOS \
  -executeMethod SrdCompanion.Editor.BuildIOS.Build
code=$?
set -e
# ログはライセンス周りの行を除いて出す
grep -viE "serial|password|DeveloperData" /tmp/build.log | tail -400
# 体の動きのアセットの取り込み結果（Editor/MotionAssetsBuildStep.cs）
grep -E "^MotionAssets:" /tmp/build.log || true
if [[ $code -ne 0 ]]; then
  echo "::error::Unity build failed (exit $code)"
  grep -E "error CS|Error|Exception|BuildFailed|License" /tmp/build.log | grep -viE "serial|password" | head -60 || true
  exit $code
fi
test -d "$BUILD_OUTPUT/Unity-iPhone.xcodeproj"
echo "Xcode project: $BUILD_OUTPUT"

# e2e テスト用: 同じプロジェクトから iOS シミュレータ用も書き出す（BUILD_OUTPUT_SIM があるとき）
if [[ -n "${BUILD_OUTPUT_SIM:-}" ]]; then
  echo "Building iOS Simulator Xcode project (e2e)"
  export BUILD_OUTPUT_SIM
  set +e
  unity-editor -batchmode -nographics -logFile /tmp/build-sim.log \
    -projectPath "$PROJECT_PATH" -buildTarget iOS \
    -executeMethod SrdCompanion.Editor.BuildIOS.BuildSimulator
  code=$?
  set -e
  grep -viE "serial|password|DeveloperData" /tmp/build-sim.log | grep -E "^simulator:|Simulator build|error|Error|Exception" | tail -80 || true
  if [[ $code -ne 0 ]]; then
    echo "::error::Unity simulator build failed (exit $code)"
    grep -viE "serial|password|DeveloperData" /tmp/build-sim.log | tail -150
    exit $code
  fi
  test -d "$BUILD_OUTPUT_SIM/Unity-iPhone.xcodeproj"
  echo "Simulator Xcode project: $BUILD_OUTPUT_SIM"
fi
