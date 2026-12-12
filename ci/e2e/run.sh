#!/usr/bin/env bash
# e2e: 作ったアプリ（シミュレータ版）を iOS シミュレータで動かし、WireMock のバックエンドと会話させて XCUITest で確かめる。
# 引数: <.app のパス>
# 確かめること: 起動する／話しかけた言葉（ChatdollKit の SocketServer で送る）に返事が吹き出しに出る（タグは出ない）／
#   /chat と /synthesize にアプリのトークン付きで届く（WireMock の記録）／つながらない表示が出ない。
# 確かめられないこと: 口の動きと声の聞こえ方（XCUITest からは見えない）。
# 必要: SIM_UDID（boot-simulator.sh）、applesimutils、xcodegen、java、APP_TOKEN（アプリに焼いたトークン。WireMock の記録の照合に使う）
set -euo pipefail
APP="$1"
HERE="$(cd "$(dirname "$0")" && pwd)"
BUNDLE_ID=com.ymat19.srdcompanion
OUT="${RUNNER_TEMP:-/tmp}/e2e"
WIREMOCK_PORT=18080
BACKEND_URL="http://127.0.0.1:$WIREMOCK_PORT"
mkdir -p "$OUT"
UDID="$SIM_UDID"

# --- バックエンド（WireMock）。返事の声は短い音の WAV（24 kHz、モノラル、0.6 秒）
WM="$OUT/wiremock"
rm -rf "$WM"; mkdir -p "$WM/__files"
cp -R "$HERE/wiremock/mappings" "$WM/mappings"
python3 - "$WM/__files/reply.wav" <<'PY'
import math, struct, sys, wave
with wave.open(sys.argv[1], "wb") as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(24000)
    w.writeframes(b"".join(struct.pack("<h", int(8000 * math.sin(2 * math.pi * 220 * i / 24000))) for i in range(int(24000 * 0.6))))
PY
nohup java -jar "$WIREMOCK_JAR" --port "$WIREMOCK_PORT" --root-dir "$WM" --disable-banner > "$OUT/wiremock.log" 2>&1 &
for i in $(seq 60); do curl -fs "$BACKEND_URL/__admin/health" >/dev/null && break; sleep 1; done
curl -fs "$BACKEND_URL/__admin/health" >/dev/null || { cat "$OUT/wiremock.log"; exit 1; }

cleanup() { xcrun simctl shutdown "$UDID" >/dev/null 2>&1 || true; xcrun simctl delete "$UDID" >/dev/null 2>&1 || true; }
trap cleanup EXIT
xcrun simctl bootstatus "$UDID" -b >/dev/null
xcrun simctl install "$UDID" "$APP"
# 実機で利用者が許可したのと同じ状態にする。simctl privacy は GitHub の macOS ランナーで TCC への書き込みを拒否され、
# 音声認識にも対応しないので、Detox と同じ AppleSimulatorUtils で付与する
for perm in microphone speech; do
  applesimutils --byId "$UDID" --bundle "$BUNDLE_ID" --setPermissions "$perm=YES" \
    || { echo "::error::シミュレータに $perm の許可を付与できない"; exit 1; }
done

# --- UI テスト（XCUITest）
(cd "$HERE/ui-tests" && xcodegen generate --quiet)
status=0
TEST_RUNNER_SRDC_E2E_BACKEND_URL="$BACKEND_URL" xcodebuild test \
  -project "$HERE/ui-tests/SrdcE2E.xcodeproj" -scheme SrdcE2E \
  -destination "id=$UDID" -derivedDataPath "$OUT/ui-dd" -resultBundlePath "$OUT/e2e.xcresult" \
  CODE_SIGNING_ALLOWED=NO > "$OUT/xcodebuild-test.log" 2>&1 || status=$?
grep -E "Test Case|error:|failed|XCTAssert" "$OUT/xcodebuild-test.log" | tail -40 || true

# --- バックエンドに届いたか（アプリのトークン付きで）
count() {
  curl -fs -X POST "$BACKEND_URL/__admin/requests/count" -H 'Content-Type: application/json' \
    -d "{\"method\":\"POST\",\"urlPath\":\"$1\",\"headers\":{\"Authorization\":{\"equalTo\":\"Bearer $APP_TOKEN\"}}}" \
    | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])'
}
chat=$(count /chat); tts=$(count /synthesize)
echo "WireMock: /chat $chat, /synthesize $tts"
unmatched=$(curl -fs "$BACKEND_URL/__admin/requests/unmatched" | python3 -c 'import json,sys; print(len(json.load(sys.stdin)["requests"]))')
(( chat >= 1 )) || { echo "::error::/chat にアプリのトークン付きで届いていない"; status=1; }
(( tts >= 1 )) || { echo "::error::/synthesize にアプリのトークン付きで届いていない"; status=1; }
(( unmatched == 0 )) || { echo "::error::WireMock に想定外のリクエストが $unmatched 件"; curl -fs "$BACKEND_URL/__admin/requests/unmatched" | head -c 2000; status=1; }

if (( status != 0 )); then
  echo "::error::e2e に失敗（上のとおり）"
  tail -80 "$OUT/xcodebuild-test.log" || true
  # アプリのログ（Unity のログは統合ログに出る）。話した内容・返事は WireMock の固定の文だけ
  xcrun simctl spawn "$UDID" log show --last 5m --style compact --predicate "process == \"SrdCompanion\"" 2>/dev/null | tail -120 || true
  exit 1
fi
echo "e2e passed（口の動きと声の聞こえ方は確かめていない）"
