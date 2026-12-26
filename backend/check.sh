#!/usr/bin/env bash
# バックエンドを変更したら、プッシュの前に実行する。本番と同じ compose.yaml と Dockerfile で relay を起動し、会話と自発的な発話の
# 要求を送る。1 つでも返答が無いか、例外がログに出れば、失敗で終わる。返答の本文は表示しない。
# Claude と Yahoo に本物の要求を送るので、CI では実行しない。
set -euo pipefail
cd "$(dirname "$0")"
root=$(cd .. && pwd)
project=srdc-check-$$
export BACKEND_TAG=check-$$ SECRETS_DIR
SECRETS_DIR=$(mktemp -d "/run/user/$(id -u)/$project.XXXX")
log=$(mktemp)
compose() { nice -n 19 docker compose -p "$project" "$@"; }
finish() {
  compose down -v --timeout 5 >/dev/null 2>&1 || true
  docker rmi "ghcr.io/ymat19/srdcompanion-backend:$BACKEND_TAG" >/dev/null 2>&1 || true
  rm -rf "$SECRETS_DIR" "$log"
}
trap finish EXIT

# SENTRY_DSN_BACKEND は渡さない。ここで出るログが、本番のログに混ざるためである。
(umask 077; touch "$SECRETS_DIR/api.env"
 grep '^CLAUDE_CODE_OAUTH_TOKEN=' "$root/secrets.op.env" \
   | (cd "$root" && OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) mise exec -- op inject) > "$SECRETS_DIR/relay.env")

compose build --quiet api
compose up -d --no-build relay searxng >/dev/null 2>&1

ask() {
  compose exec -T relay python - "$@" <<'PY'
import json, sys, time
from pathlib import Path

import httpx

SYSTEM = Path("character.md").read_text()
# server.py が送る合図と同じ書き出しにする。違う文にすると、relay が利用者の発言として扱う。
SIGNAL = "（これは利用者の発言ではない。確認用の合図である。いまの気分を、一言だけ話す。）"
STEPS = {
    "start": [("新しい会話", "おはよう。", False), ("会話の続き", "コーヒーって好き？", False), ("自発的な発話", SIGNAL, True),
              ("自発的な発話のあとの会話", "そうなんだ。", False), ("検索", "明日の東京の天気は？", False), ("自発的な発話 2 回目", SIGNAL, True)],
    "restart": [("再起動のあとの会話", "ただいま。", False), ("再起動のあとの自発的な発話", SIGNAL, True)],
}


def ask(client, text, aside):
    messages = [{"role": "system", "content": SYSTEM}, {"role": "user", "content": text}]
    chars = 0
    while True:
        call = None
        body = {"model": "sonnet", "stream": True, "messages": messages, "metadata": {"context_id": sys.argv[2], **({"aside": "1"} if aside else {})}}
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
with httpx.Client(base_url="http://127.0.0.1:8001", timeout=60) as client:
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
        failed |= not chars
        print(f"{'ok' if chars else '失敗'}  {name}（{chars} 文字、{time.monotonic() - started:.1f} 秒{'、' + error if error else ''}）", flush=True)
sys.exit(failed)
PY
}

status=0
conversation=$(cat /proc/sys/kernel/random/uuid)
ask start "$conversation" || status=1
compose restart relay >/dev/null 2>&1
ask restart "$conversation" || status=1
compose logs --no-color relay > "$log" 2>&1
if grep -qE 'Traceback|ERROR' "$log"; then
  status=1
  echo "失敗  relay のログに例外がある"
  grep -E '^[^|]*\| *([A-Za-z_.]*(Error|Exception)\b|.*ERROR)' "$log" | cut -c1-200 | sort | uniq -c | head -20
fi
# 会話の鍵が relay に渡らないと、どの要求も同じ 1 回きりの接続で答え、自発的な発話の接続を通らないまま返答する。
if ! grep -q 'uses the kept Claude Code' "$log"; then
  status=1
  echo "失敗  会話の続きが、残した Claude Code を使っていない"
fi
[ $status = 0 ] && echo "すべて通った"
exit $status
