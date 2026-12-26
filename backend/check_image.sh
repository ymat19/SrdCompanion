#!/usr/bin/env bash
# イメージが動くことを、デプロイの前に確認する。使い方: backend/check_image.sh <イメージのタグ>
# 本番と同じ compose.yaml で api と relay を起動し、アプリと同じ /chat に要求を送る。シークレットは使わず、外部とも通信しない。
# Claude の API と SearXNG は、決まった応答を返すスタブで代える。Claude Code は本物を使う。
# ヘルスチェック（Compose の --wait）は、uvicorn が応答することしか分からず、返答だけが失敗する誤りを見つけられない。
set -euo pipefail
cd "$(dirname "$0")"
export BACKEND_TAG=$1 SECRETS_DIR
SECRETS_DIR=$(mktemp -d)
compose() { docker compose -p "srdc-image-$$" -f compose.yaml -f "$SECRETS_DIR/offline.yaml" "$@"; }
trap 'compose down -v --timeout 1 >/dev/null 2>&1 || true; rm -rf "$SECRETS_DIR"' EXIT
echo 'APP_TOKEN=check' > "$SECRETS_DIR/api.env"
printf '%s\n' ANTHROPIC_BASE_URL=http://searxng:8080 CLAUDE_CODE_OAUTH_TOKEN=check > "$SECRETS_DIR/relay.env"
cat > "$SECRETS_DIR/stub.py" <<'PY'
import http.server, json, re

TITLE = "確認用の結果"
SEARCH = "mcp__web__web_search"


def reply(body):
    """(HTTP の状態, content block)。検索のツールがあれば 1 回呼び、結果が届いたら文を返す。"""
    if not re.fullmatch(r"claude-(opus|sonnet|haiku|fable)-[\w.-]+", body["model"]):
        return 404, f"model: {body['model']}"
    if re.search(r"\$(proactive|pomodoro|reminder|touch|todo_done)", json.dumps(body["messages"])):
        return 400, "合図が、文に置き換わらずに Claude に届いた"
    last = next(m["content"] for m in reversed(body["messages"]) if m["role"] == "user")
    results = [b for b in last if b["type"] == "tool_result"] if isinstance(last, list) else []
    if results and TITLE not in json.dumps(results, ensure_ascii=False):
        return 400, "検索の結果が返らない"
    if not results and SEARCH in [t["name"] for t in body.get("tools") or []]:
        return 200, {"type": "tool_use", "id": "toolu_check", "name": SEARCH, "input": {"query": "確認"}}
    return 200, {"type": "text", "text": "確認の返答。"}


def events(model, block):
    tool = block["type"] == "tool_use"
    delta = {"type": "input_json_delta", "partial_json": json.dumps(block["input"])} if tool else {"type": "text_delta", "text": block["text"]}
    yield {"type": "message_start", "message": {"id": "msg_check", "type": "message", "role": "assistant", "model": model, "content": [],
                                                "stop_reason": None, "stop_sequence": None, "usage": {"input_tokens": 1, "output_tokens": 1}}}
    yield {"type": "content_block_start", "index": 0, "content_block": {**block, "input": {}} if tool else {"type": "text", "text": ""}}
    yield {"type": "content_block_delta", "index": 0, "delta": delta}
    yield {"type": "content_block_stop", "index": 0}
    yield {"type": "message_delta", "delta": {"stop_reason": "tool_use" if tool else "end_turn", "stop_sequence": None}, "usage": {"output_tokens": 1}}
    yield {"type": "message_stop"}


class Stub(http.server.BaseHTTPRequestHandler):
    def send(self, status, kind, body):
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        found = {"unresponsive_engines": [], "results": [{"title": TITLE, "url": "https://localhost/", "content": "本文"}]}
        self.send(200, "application/json", json.dumps(found).encode())

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if not self.path.startswith("/v1/messages?") or not body.get("stream"):
            return self.send(404, "application/json", b"{}")
        status, block = reply(body)
        if status != 200:
            print(f"スタブが断った要求: {block}", flush=True)
            error = {"type": "error", "error": {"type": "invalid_request_error", "message": block}}
            return self.send(status, "application/json", json.dumps(error).encode())
        self.send(200, "text/event-stream", "".join(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n" for e in events(body["model"], block)).encode())

    def log_message(self, *args):
        pass


http.server.ThreadingHTTPServer(("", 8080), Stub).serve_forever()
PY
cat > "$SECRETS_DIR/offline.yaml" <<'YAML'
services:
  api:
    ports: !reset []
  relay:
    # 起動時の確認が、スタブより先に要求を送ると、Claude Code のリトライを待つ。
    depends_on:
      searxng:
        condition: service_healthy
  searxng:
    image: ghcr.io/ymat19/srdcompanion-backend:${BACKEND_TAG}
    entrypoint: [python, /stub.py]
    volumes:
      - ${SECRETS_DIR}/stub.py:/stub.py:ro
    healthcheck:
      test: [CMD, python, -c, "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/')"]
      interval: 30s
      start_period: 30s
      start_interval: 0.3s
networks:
  default:
    internal: true
YAML
compose --progress quiet up -d --no-build --pull never

status=0
compose exec -T relay python - <<'PY' || status=1
import asyncio, json, os, sys, time, traceback, uuid
from pathlib import Path

import httpx

context = {}  # 2 回目からは、アプリと同じく、前の返答の context_id を送る


async def started():
    # /health の claude は、api が relay に問い合わせた結果である。relay は、起動時に Claude の返答を確認する。
    until = time.monotonic() + 60
    async with httpx.AsyncClient(timeout=5) as client:
        while True:
            try:
                claude = (await client.get("http://api:8000/health")).json()["claude"]
            except httpx.TransportError as e:
                claude = f"unreachable: {e!r}"
            if claude == "ok":
                return
            if claude.startswith(("failed", "empty")) or time.monotonic() > until:
                raise RuntimeError(f"起動時の確認が終わらない（{claude}）")
            await asyncio.sleep(0.3)


async def chat(text, **metadata):
    # 同じ session_id の要求は、3 秒以内に続くと AIAvatarKit が 1 つにつなぐので、毎回変える。
    body = {"type": "start", "session_id": str(uuid.uuid4()), "user_id": "check", "text": text, "metadata": metadata, **context}
    said, last = "", None
    async with httpx.AsyncClient(timeout=30, headers={"Authorization": "Bearer check"}) as client:
        async with client.stream("POST", "http://api:8000/chat", json=body) as response:
            response.raise_for_status()
            async for line in response.aiter_lines():
                if line.startswith("data: "):
                    last = json.loads(line[6:])
                    if last["type"] == "chunk":
                        said += last.get("text") or ""
    if "確認の返答" not in said or last["type"] != "final":
        raise RuntimeError(f"返答が届かない（最後のイベントは {last and last['type']}）")
    context["context_id"] = last["context_id"]


async def models():
    # 日記は 1 日 1 回しか書かないので、モデル名の誤りに気づくのが遅れる。
    import relay
    async for _ in relay.answer("", "確認", os.environ["DIARY_MODEL"]):
        pass


async def tools(aside):
    import relay
    client = await relay.connect(Path("character.md").read_text(), os.environ["LLM_MODEL"], persist=not aside, aside=aside)
    try:
        until = time.monotonic() + 10
        while True:
            # connect の直後は、一覧がまだ空である。
            servers = {s["name"]: s["status"] for s in (await client.get_mcp_status())["mcpServers"]}
            if servers == dict.fromkeys(client.options.mcp_servers, "connected"):
                break
            if time.monotonic() > until:
                raise RuntimeError(f"ツールの MCP サーバーにつながらない（{servers}）")
            await asyncio.sleep(0.2)
        # API_TIMEOUT_MS は毎回の要求を打ち切るので、Claude の応答が遅いだけで返答できなくなる。スタブはすぐに応答するので、値を読む。
        env = {**os.environ, **client.options.env}
        if env.get("CLAUDE_STREAM_FIRST_BYTE_TIMEOUT_MS") != "10000" or "API_TIMEOUT_MS" in env:
            raise RuntimeError("応答が来ない要求を送り直す設定が違う")
        if Path("/proc/sys/net/ipv4/tcp_retries2").read_text().strip() != "4":
            raise RuntimeError("通らない接続を切る設定（tcp_retries2）が違う")
    finally:
        await client.disconnect()


SIGNALS = ["$proactive", "$proactive_long", "$proactive_startup", "$pomodoro_start", "$pomodoro_break", "$pomodoro_long_break",
           "$pomodoro_focus", "$pomodoro_stop", "$reminder id=check due=1", "$touch_head", "$touch_body", "$todo_done id=1"]
CHECKS = [
    ("api と relay の起動", started),
    ("会話", lambda: chat("おはよう。")),
    ("返答を遮ったあとの会話", lambda: chat("それでね。", heard_reply="確認の", unanswered_request="あのね。")),
    *((f"アプリの合図 {signal.split()[0]}", lambda signal=signal: chat(signal)) for signal in SIGNALS),
    ("日記のモデル", models),
    ("会話のツールと期限", lambda: tools(False)),
    ("自発的な発話のツールと期限", lambda: tools(True)),
]


async def main():
    for name, check in CHECKS:
        since = time.monotonic()
        try:
            await check()
        except Exception as e:
            # 残りは実行しない。返答が終わらない誤りでは、要求ごとに 30 秒待つ。
            sys.exit(f"失敗  {name}: {''.join(traceback.format_exception_only(e)).strip()}")
        print(f"ok  {name}（{time.monotonic() - since:.1f} 秒）", flush=True)


asyncio.run(main())
PY
# 返答を送り終えたあとの例外は、返答からは分からない。
if compose logs --no-color api relay | grep -q Traceback; then
  status=1
  echo "失敗  ログに例外がある"
fi
if [ $status = 0 ]; then
  echo "イメージの確認は、すべて通った"
else
  compose ps -a --format '{{.Service}}: {{.Status}}'
  compose logs --no-color --tail 40
  exit 1
fi
