#!/usr/bin/env bash
# e2e: 作ったアプリ（シミュレータ版）を iOS シミュレータで動かし、本物の会話バックエンド（backend/、AIAvatarKit）と会話させて
# XCUITest で確かめる。バックエンドの上流（LLM の OpenAI 互換 API と Aniwaffle TTS）だけを WireMock の偽物にする。
# 引数: <.app のパス>
# 確かめること: 起動する／声で話しかけると（ホストの仮想オーディオデバイス BlackHole を入力にし、say で日本語を流す）、
#   マイク → VAD → 端末内の音声認識 → /chat の経路で受けて、返事が吹き出しに出る（タグは出ない）／
#   アプリとバックエンドの取り決め（/chat の SSE、/synthesize の WAV、アプリのトークン、system_prompt_params）が通る／
#   バックエンドが LLM と TTS を呼ぶ（WireMock の記録。システムプロンプトの {faces} などがアプリの値で埋まっている）／
#   つながらない表示が出ない。
# 確かめられないこと: 口の動きと声の聞こえ方（XCUITest からは見えない）。本物の Claude と Aniwaffle の応答（偽物で置き換える）。
#   実機のエコー除去つきネイティブマイク（ChatdollKit の libIOSNativeMicrophonePlugin.a は arm64 の実機専用で、シミュレータ版では外す。
#   シミュレータ版は Unity 標準のマイク）。
# 必要: SIM_UDID（boot-simulator.sh）、applesimutils、xcodegen、java、uv、APP_TOKEN（アプリに焼いたトークン。バックエンドに渡す）、
#   ホストの既定の入力が BlackHole 2ch（ios.yml の e2e ジョブが入れて切り替える）、say の日本語の声 Kyoko
set -euo pipefail
APP="$1"
HERE="$(cd "$(dirname "$0")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
BUNDLE_ID=com.ymat19.srdcompanion
OUT="${RUNNER_TEMP:-/tmp}/e2e"
UPSTREAM="http://127.0.0.1:18080"
BACKEND_URL="http://127.0.0.1:8080"
mkdir -p "$OUT"
UDID="$SIM_UDID"

# --- バックエンドの上流の偽物（WireMock）。TTS の声は Aniwaffle と同じ 48 kHz の PCM（16 bit、モノラル、0.6 秒）
WM="$OUT/wiremock"
rm -rf "$WM"; mkdir -p "$WM/__files"
cp -R "$HERE/wiremock/mappings" "$WM/mappings"
python3 - "$WM/__files/reply.pcm" <<'PY'
import math, struct, sys
with open(sys.argv[1], "wb") as f:
    f.write(b"".join(struct.pack("<h", int(8000 * math.sin(2 * math.pi * 220 * i / 48000))) for i in range(int(48000 * 0.6))))
PY
nohup java -jar "$WIREMOCK_JAR" --port 18080 --root-dir "$WM" --disable-banner > "$OUT/wiremock.log" 2>&1 &
for i in $(seq 60); do curl -fs "$UPSTREAM/__admin/health" >/dev/null && break; sleep 1; done
curl -fs "$UPSTREAM/__admin/health" >/dev/null || { cat "$OUT/wiremock.log"; exit 1; }

# --- 会話バックエンド（backend/app.py）。本番と同じ依存（uv.lock）で、上流だけを WireMock に向ける
mkdir -p "$OUT/backend-data"
(cd "$REPO/backend" && uv sync --locked --no-dev --quiet)
(cd "$REPO/backend" && DATA_DIR="$OUT/backend-data" APP_TOKEN="$APP_TOKEN" \
  LLM_BASE_URL="$UPSTREAM/v1" LLM_API_KEY=e2e-llm-key ANIWAFFLE_BASE_URL="$UPSTREAM" ANIWAFFLE_API_KEY=e2e-waffle-key SENTRY_DSN= \
  nohup uv run --no-sync uvicorn app:app --host 127.0.0.1 --port 8080 --log-config logging.json > "$OUT/backend.log" 2>&1 &)
for i in $(seq 120); do curl -fs "$BACKEND_URL/healthz" >/dev/null && break; sleep 1; done
curl -fs "$BACKEND_URL/healthz" >/dev/null || { echo "::error::バックエンドが起動しない"; tail -80 "$OUT/backend.log"; exit 1; }

# --- 話しかける声。XCUITest が WireMock の /e2e/speak に合図を送ったら（WireMock の管理 API の記録で待つ）、say で BlackHole に1回流す。
# アプリの返事の声はホストの既定の出力に出る（BlackHole ではない）ので、マイクには戻らない
SPEECH="こんにちは"
say -v '?' | grep -q '^Kyoko ' || { echo "::error::say に日本語の声 Kyoko が無い（話しかけられない）"; exit 1; }
(
  for i in $(seq 600); do
    n=$(curl -fs -X POST "$UPSTREAM/__admin/requests/count" -H 'Content-Type: application/json' -d '{"method":"POST","urlPath":"/e2e/speak"}' \
      | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])' 2>/dev/null || echo 0)
    if (( n >= 1 )); then
      echo "$(date -u '+%H:%M:%S') say: $SPEECH" >> "$OUT/speak.log"
      say -v Kyoko -a "BlackHole 2ch" "$SPEECH" >> "$OUT/speak.log" 2>&1
      exit 0
    fi
    sleep 0.5
  done
) &
speaker=$!

cleanup() { kill "$speaker" >/dev/null 2>&1 || true; xcrun simctl shutdown "$UDID" >/dev/null 2>&1 || true; xcrun simctl delete "$UDID" >/dev/null 2>&1 || true; }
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
# アプリのログ（Unity の Debug.Log は統合ログに出る）を失敗の調べに使う。統合ログは公開と指定されていない文字列を <private> に伏せるので、
# このシミュレータだけ伏せないようにする（Apple の log config。シミュレータは e2e の後に消す）
xcrun simctl spawn "$UDID" log config --mode "private_data:on" \
  || echo "::warning::シミュレータの統合ログで private_data を有効にできない（失敗時のアプリのログが <private> で伏せられる）"
log_start=$(date '+%Y-%m-%d %H:%M:%S')
status=0
TEST_RUNNER_SRDC_E2E_BACKEND_URL="$BACKEND_URL" TEST_RUNNER_SRDC_E2E_SENTRY_DSN="http://e2e@127.0.0.1:18080/1" \
TEST_RUNNER_SRDC_E2E_SPEAK_URL="$UPSTREAM/e2e/speak" xcodebuild test \
  -project "$HERE/ui-tests/SrdcE2E.xcodeproj" -scheme SrdcE2E \
  -destination "id=$UDID" -derivedDataPath "$OUT/ui-dd" -resultBundlePath "$OUT/e2e.xcresult" \
  CODE_SIGNING_ALLOWED=NO > "$OUT/xcodebuild-test.log" 2>&1 || status=$?
grep -E "Test Case|error:|failed|XCTAssert" "$OUT/xcodebuild-test.log" | tail -40 || true
cat "$OUT/speak.log" 2>/dev/null || echo "話しかける声は出していない（テストから合図が来なかった）"

# --- バックエンドが上流を呼んだか（WireMock の記録）
count() {
  curl -fs -X POST "$UPSTREAM/__admin/requests/count" -H 'Content-Type: application/json' -d "{\"method\":\"POST\",\"urlPath\":\"$1\"}" \
    | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])'
}
llm=$(count /v1/chat/completions); tts=$(count /v1/tts)
echo "upstream: LLM $llm, TTS $tts"
(( llm >= 1 )) || { echo "::error::バックエンドが上流の LLM を呼んでいない（アプリの /chat がバックエンドに届いたかは、下の backend.log の POST /chat で分かる）"; status=1; }
(( tts >= 1 )) || { echo "::error::バックエンドが上流の TTS を呼んでいない（アプリの /synthesize がバックエンドに届いたかは、下の backend.log の POST /synthesize で分かる）"; status=1; }
# システムプロンプトの {faces} {animations} {outfits} が、アプリの system_prompt_params で埋まっているか
curl -fs -X POST "$UPSTREAM/__admin/requests/find" -H 'Content-Type: application/json' -d '{"method":"POST","urlPath":"/v1/chat/completions"}' \
  | python3 -c '
import json, sys
reqs = json.load(sys.stdin)["requests"]
system = [m["content"] for r in reqs for m in json.loads(r["body"])["messages"] if m["role"] == "system"]
left = [p for p in ("{faces}", "{animations}", "{outfits}") if any(p in s for s in system)]
sys.exit(f"システムプロンプトが埋まっていない: {left}" if left or not system else 0)' || status=1
# アプリのエラーと例外（Sentry Unity SDK が WireMock に送ったもの）が 0 件か。あれば一覧を出す
# envelope は Sentry 公式の Python SDK のパーサーで読む（版は固定）
python3 -m venv "$OUT/sentry-venv"
"$OUT/sentry-venv/bin/pip" install --quiet --disable-pip-version-check 'sentry-sdk==2.78.0'
curl -fs -X POST "$UPSTREAM/__admin/requests/find" -H 'Content-Type: application/json' -d '{"method":"POST","urlPathPattern":"/api/[0-9]+/envelope/"}' \
  | "$OUT/sentry-venv/bin/python" "$HERE/app-errors.py" || status=1
unmatched=$(curl -fs "$UPSTREAM/__admin/requests/unmatched" | python3 -c 'import json,sys; print(len(json.load(sys.stdin)["requests"]))')
(( unmatched == 0 )) || { echo "::error::上流への想定外のリクエストが $unmatched 件"; curl -fs "$UPSTREAM/__admin/requests/unmatched" | head -c 2000; status=1; }

if (( status != 0 )); then
  echo "::error::e2e に失敗（上のとおり）"
  tail -80 "$OUT/xcodebuild-test.log" || true
  tail -80 "$OUT/backend.log" || true
  # 上流（WireMock）が受けた要求を時刻順に（backend.log には時刻が無いので、どこまで進んだかをこちらで見る）
  curl -fs "$UPSTREAM/__admin/requests" | python3 -c '
import json, sys
for r in sorted(json.load(sys.stdin)["requests"], key=lambda r: r["request"]["loggedDate"]):
    q = r["request"]
    print(q["loggedDateString"], q["method"], q["url"], r["responseDefinition"].get("status"), "matched" if r.get("wasMatched") else "unmatched")' || true
  # アプリのログ（Unity のログは統合ログに出る）。話した内容・返事は e2e の固定の文だけ。
  # XCUITest が同じプロセスに出す大量の com.apple.* のログ（画面の探索）で Unity のログが埋もれないよう、Apple のサブシステムを除く
  xcrun simctl spawn "$UDID" log show --start "$log_start" --style compact \
    --predicate 'process == "SrdCompanion" AND NOT (subsystem BEGINSWITH "com.apple")' 2>/dev/null | tail -300 || true
  exit 1
fi
echo "e2e passed（口の動きと声の聞こえ方は確かめていない）"
