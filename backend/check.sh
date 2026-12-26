#!/usr/bin/env bash
# バックエンドを変更したら、プッシュの前に実行する。check_image.sh のあとに、本番と同じ compose.yaml と Dockerfile で relay を起動し、
# 会話と自発的な発話の要求を送る。返答が 30 秒以内に終わらないか、検索が失敗するか、例外がログに出れば、失敗で終わる。返答の本文は表示しない。
# Claude と Yahoo に本物の要求を送るので、CI では実行しない。
set -euo pipefail
cd "$(dirname "$0")"
root=$(cd .. && pwd)
project=srdc-check-$$
export BACKEND_TAG=check-$$ SECRETS_DIR
SECRETS_DIR=$(mktemp -d "/run/user/$(id -u)/$project.XXXX")
log=$(mktemp)
compose() { nice -n 19 docker compose -p "$project" -f compose.yaml -f "$SECRETS_DIR/inner.yaml" "$@"; }
finish() {
  compose down -v --timeout 5 >/dev/null 2>&1 || true
  docker network rm "$project-moved" >/dev/null 2>&1 || true
  docker rmi "ghcr.io/ymat19/srdcompanion-backend:$BACKEND_TAG" >/dev/null 2>&1 || true
  rm -rf "$SECRETS_DIR" "$log"
}
trap finish EXIT

# SENTRY_DSN_BACKEND は渡さない。ここで出るログが、本番のログに混ざるためである。
(umask 077; touch "$SECRETS_DIR/api.env"
 grep '^CLAUDE_CODE_OAUTH_TOKEN=' "$root/secrets.op.env" \
   | (cd "$root" && OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) mise exec -- op inject) > "$SECRETS_DIR/relay.env")

# relay と claude-gateway の間は、別のネットワークにする。claude-gateway から外への接続だけを、途中で通らなくするためである。
cat > "$SECRETS_DIR/inner.yaml" <<'YAML'
services:
  relay:
    environment:
      CLAUDE_GATEWAY: http://gateway-inner:8080
    networks: [default, inner]
  claude-gateway:
    networks:
      default:
      inner:
        aliases: [gateway-inner]
networks:
  inner:
    internal: true
YAML

compose build --quiet api
./check_image.sh "$BACKEND_TAG"
compose --progress quiet up -d --no-build relay searxng

ask() {
  compose exec -T relay python - "$@" <<'PY'
import json, os, sys, time
from pathlib import Path

import httpx

SYSTEM = Path("character.md").read_text()
# server.py が送る合図と同じ書き出しにする。違う文にすると、relay が利用者の発言として扱う。
SIGNAL = "（これは利用者の発言ではない。確認用の合図である。いまの気分を、一言だけ話す。）"
APP_TIMEOUT_SEC = 30  # アプリが /chat を打ち切る秒数
REGISTERED = {"リマインダーの登録": ("/reminders", None), "やることの登録": ("/work", "todos")}
STEPS = {
    "start": [("新しい会話", "おはよう。", False), ("会話の続き", "コーヒーって好き？", False), ("自発的な発話", SIGNAL, True),
              ("自発的な発話のあとの会話", "そうなんだ。", False), ("検索", "明日の東京の天気は？", False), ("自発的な発話 2 回目", SIGNAL, True),
              ("リマインダーの登録", "10分後に、お茶の時間だよって教えて。", False), ("やることの登録", "やることに、洗濯を足して。", False)],
    "moved": [("接続が途中で通らなくなった会話", "いま何してるの？", False)],
    "restart": [("再起動のあとの会話", "ただいま。", False), ("再起動のあとの自発的な発話", SIGNAL, True)],
}


def ask(client, text, aside):
    messages = [{"role": "system", "content": SYSTEM}, {"role": "user", "content": text}]
    chars = 0
    while True:
        call = None
        body = {"model": os.environ["LLM_MODEL"], "stream": True, "messages": messages, "metadata": {"context_id": sys.argv[2], **({"aside": "1"} if aside else {})}}
        with client.stream("POST", "/v1/chat/completions", json=body) as response:
            response.raise_for_status()
            for line in response.iter_lines():
                if line.startswith("data: {"):
                    delta = json.loads(line[6:])["choices"][0]["delta"]
                    chars += len(delta.get("content") or "")
                    call = (delta.get("tool_calls") or [call])[0]
        if not call:
            return chars
        # api の AIAvatarKit と同じく、調べ始めた知らせのあとに、続きを求める。
        messages = [*messages[:2], {"role": "assistant", "content": None, "tool_calls": [call]},
                    {"role": "tool", "tool_call_id": call["id"], "content": "{}"}]


failed = False
with httpx.Client(base_url="http://127.0.0.1:8001", timeout=APP_TIMEOUT_SEC) as client:
    until = time.monotonic() + 60
    while True:
        try:
            claude = client.get("/health").json().get("claude")
        except httpx.TransportError:
            claude = "not started"
        if claude == "ok" or time.monotonic() > until:
            break
        time.sleep(1)
    print(f"{'ok' if claude == 'ok' else '失敗'}  起動時の確認（{claude}）")
    failed = claude != "ok"
    for name, text, aside in STEPS[sys.argv[1]]:
        started = time.monotonic()
        try:
            chars, error = ask(client, text, aside), ""
        except httpx.HTTPError as e:
            chars, error = 0, type(e).__name__
        took = time.monotonic() - started
        ok = chars and took < APP_TIMEOUT_SEC
        if name == "接続が途中で通らなくなった会話" and took < 3:
            ok, error = False, "接続が通らなくなっていないので、確認できていない"
        if name in REGISTERED:
            path, key = REGISTERED[name]
            registered = client.get(path).json()
            if not (registered[key] if key else registered):
                ok, error = False, "登録されていない"
        failed |= not ok
        print(f"{'ok' if ok else '失敗'}  {name}（{chars} 文字、{took:.1f} 秒{'、' + error if error else ''}）", flush=True)
sys.exit(failed)
PY
}

status=0
# check_image.sh のスタブは、モデル名の書式しか確認できない。会話と起動時の確認のモデルは、下の要求で確認する。
if compose exec -T relay python -W ignore -c 'import asyncio, os, relay
async def main():
    async for _ in relay.answer("", "OK とだけ答えて。", os.environ["DIARY_MODEL"]): pass
asyncio.run(main())' >/dev/null 2>&1; then echo "ok  日記のモデル"; else status=1; echo "失敗  日記のモデル"; fi
conversation=$(cat /proc/sys/kernel/random/uuid)
ask start "$conversation" || status=1
# claude-gateway の外側のネットワークを付け替えると、開いている接続のパケットは、エラーにならずに失われる。新しい接続は通る。
docker network create "$project-moved" >/dev/null
gateway=$(compose ps -q claude-gateway)
docker network connect "$project-moved" "$gateway"
docker network disconnect "${project}_default" "$gateway"
ask moved "$conversation" || status=1
compose restart relay >/dev/null 2>&1
ask restart "$conversation" || status=1
compose logs --no-color relay > "$log" 2>&1
if grep -qE 'Traceback|ERROR' "$log"; then
  status=1
  echo "失敗  relay のログに例外がある"
  grep -E '^[^|]*\| *([A-Za-z_.]*(Error|Exception)\b|.*ERROR)' "$log" | cut -c1-200 | sort | uniq -c | head -20
fi
if grep -q 'connects directly' "$log"; then
  status=1
  echo "失敗  claude-gateway を通っていない"
fi
# 検索が失敗しても、Claude は「調べられなかった」と返答する。
if ! grep -qE 'research: (yahoo|bing) answered' "$log"; then
  status=1
  echo "失敗  検索の結果が返っていない"
  grep -oE 'research: .*failed.*' "$log" | sort | uniq -c
fi
# 会話の鍵が relay に渡らないと、どの要求も同じ 1 回きりの接続で答え、自発的な発話の接続を通らないまま返答する。
if ! grep -q 'uses the kept Claude Code' "$log"; then
  status=1
  echo "失敗  会話の続きが、残した Claude Code を使っていない"
fi
[ $status = 0 ] && echo "すべて通った"
exit $status
