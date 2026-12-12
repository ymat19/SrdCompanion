#!/usr/bin/env bash
# リリースゲート: 作ったアプリ（シミュレータ版）を iOS シミュレータで起動し、本物のバックエンド（上流の LLM と TTS だけ偽物）と
# 会話させて、アバターが描かれていること・返事の声が届いて鳴ること・口が動くことを確かめる。
# 引数: <.app のパス> <バックエンドの URL>
# アプリの状態はアプリ内の E2eProbe（SRDC_E2E ビルドだけ）が Documents/e2e.json に書く。
set -euo pipefail
APP="$1"
BACKEND_URL="$2"
BUNDLE_ID=com.ymat19.srdcompanion
OUT="${RUNNER_TEMP:-/tmp}/e2e"
mkdir -p "$OUT"

# いちばん新しい iOS ランタイムの iPhone を1台作って起動する
read -r RUNTIME DEVTYPE < <(xcrun simctl list -j runtimes devicetypes | python3 -c '
import json, sys
d = json.load(sys.stdin)
rt = [r for r in d["runtimes"] if r.get("isAvailable") and r["identifier"].startswith("com.apple.CoreSimulator.SimRuntime.iOS")]
rt.sort(key=lambda r: [int(x) for x in r["version"].split(".")])
r = rt[-1]
names = {t["identifier"] for t in r.get("supportedDeviceTypes", [])} or {t["identifier"] for t in d["devicetypes"]}
iphones = [t for t in d["devicetypes"] if t["identifier"] in names and t["name"].startswith("iPhone") and "SE" not in t["name"]]
print(r["identifier"], iphones[-1]["identifier"])
')
echo "runtime: $RUNTIME, device: $DEVTYPE"
UDID=$(xcrun simctl create srdc-e2e "$DEVTYPE" "$RUNTIME")
cleanup() { xcrun simctl shutdown "$UDID" >/dev/null 2>&1 || true; xcrun simctl delete "$UDID" >/dev/null 2>&1 || true; }
trap cleanup EXIT
xcrun simctl boot "$UDID"
xcrun simctl bootstatus "$UDID" -b >/dev/null

xcrun simctl install "$UDID" "$APP"
# 実機で利用者が許可したのと同じ状態にして、本番と同じ声の経路（マイク→認識、再生）で動かす。
# シミュレータに声は入れられないので、話しかける言葉だけ E2eProbe が文字で送る
# simctl privacy は GitHub の macOS ランナーで TCC への書き込みを拒否され（Operation not permitted）、音声認識にも対応しない。
# Detox と同じ AppleSimulatorUtils で、シミュレータの TCC に直接書く。付与できなければここで落とす
# 外部の tap は信頼を明示しないと読み込まれない（https://docs.brew.sh/Tap-Trust）。信頼するのは使う formula だけにする
# brew の自動更新（ランナーで約3分）は止める（https://docs.brew.sh/Manpage#environment）
if ! command -v applesimutils >/dev/null; then
  export HOMEBREW_NO_AUTO_UPDATE=1 HOMEBREW_NO_INSTALL_CLEANUP=1
  brew tap -q wix/brew
  brew trust --formula wix/brew/applesimutils
  brew install -q wix/brew/applesimutils
fi
echo "applesimutils $(applesimutils --version)"
TCC_DB="$HOME/Library/Developer/CoreSimulator/Devices/$UDID/data/Library/TCC/TCC.db"
# 付与した結果（TCC の service と auth_value。2 が許可）。許可が効かなかったときに、どの権限かを見分けるために出す
show_tcc() { sqlite3 "$TCC_DB" "select service, auth_value from access where client='$BUNDLE_ID'" 2>&1 | sed 's/^/  TCC: /' || true; }
for perm in microphone speech; do
  applesimutils --byId "$UDID" --bundle "$BUNDLE_ID" --setPermissions "$perm=YES" \
    || { echo "::error::シミュレータに $perm の許可を付与できない"; show_tcc; exit 1; }
done
show_tcc

SIMCTL_CHILD_SRDC_E2E_BACKEND_URL="$BACKEND_URL" \
  xcrun simctl launch --stdout="$OUT/app.log" --stderr="$OUT/app.log" "$UDID" "$BUNDLE_ID"

DATA=$(xcrun simctl get_app_container "$UDID" "$BUNDLE_ID" data)
REPORT="$DATA/Documents/e2e.json"
deadline=$((SECONDS + 150))
result=1
while (( SECONDS < deadline )); do
  sleep 3
  [[ -f "$REPORT" ]] || continue
  if python3 "$(dirname "$0")/check.py" report "$REPORT" --quiet; then result=0; break; fi
done

python3 "$(dirname "$0")/check.py" report "$REPORT" || true
# 画面: アバターが描かれているか（スクリーンショットは保存も公開もしない。許諾上アバターを外に出さない）
xcrun simctl io "$UDID" screenshot "$OUT/screen.png" >/dev/null 2>&1
shot=0
python3 "$(dirname "$0")/check.py" screenshot "$OUT/screen.png" || shot=1
rm -f "$OUT/screen.png"

if (( result != 0 || shot != 0 )); then
  echo "::error::e2e に失敗（アプリの状態・画面の判定は上のとおり）"
  echo "--- 許可（TCC） ---"
  show_tcc
  echo "--- app log (tail) ---"
  tail -150 "$OUT/app.log" || true
  exit 1
fi
echo "e2e passed"
