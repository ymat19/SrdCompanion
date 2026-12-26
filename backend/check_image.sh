#!/usr/bin/env bash
# イメージが動くことを、デプロイの前に確認する。使い方: backend/check_image.sh <イメージのタグ>
# 本番と同じ compose.yaml で api と relay を起動する。シークレットは使わず、外部とも通信しないので、Claude の返答は確認しない。
# ヘルスチェック（Compose の --wait）は、uvicorn が応答することしか分からず、自発的な発話だけが失敗する誤りを見つけられない。
set -euo pipefail
cd "$(dirname "$0")"
export BACKEND_TAG=$1 SECRETS_DIR
SECRETS_DIR=$(mktemp -d)
compose() { docker compose -p "srdc-image-$$" -f compose.yaml -f "$SECRETS_DIR/offline.yaml" "$@"; }
trap 'compose down -v --timeout 1 >/dev/null 2>&1 || true; rm -rf "$SECRETS_DIR"' EXIT
touch "$SECRETS_DIR/api.env" "$SECRETS_DIR/relay.env"
cat > "$SECRETS_DIR/offline.yaml" <<'YAML'
services:
  api:
    ports: !reset []
networks:
  default:
    internal: true
YAML
compose --progress quiet up -d --no-build --pull never api relay

if compose exec -T relay python - <<'PY'
import asyncio, http.server, json, os, sys, threading, time, traceback
from pathlib import Path

import httpx
from mcp import Client

TITLE = "確認用の結果"


class SearXNG(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        body = json.dumps({"unresponsive_engines": [], "results": [{"title": TITLE, "url": "https://localhost/", "content": "本文"}]}).encode()
        self.send_response(200)
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


stub = http.server.ThreadingHTTPServer(("127.0.0.1", 0), SearXNG)
threading.Thread(target=stub.serve_forever, daemon=True).start()
os.environ["SEARXNG_URL"] = f"http://127.0.0.1:{stub.server_port}"


async def started():
    # /health の claude は、api が relay に問い合わせた結果である。ログインしていないので failed になるが、unreachable でなければ両方が動いている。
    until = time.monotonic() + 60
    async with httpx.AsyncClient(timeout=5) as client:
        while True:
            try:
                claude = (await client.get("http://api:8000/health")).json()["claude"]
            except httpx.TransportError as e:
                claude = f"unreachable: {e!r}"
            if not claude.startswith("unreachable"):
                return
            if time.monotonic() > until:
                raise RuntimeError(f"api か relay が 60 秒以内に起動しない（{claude}）")
            await asyncio.sleep(0.5)


async def connects(aside):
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
        # API_TIMEOUT_MS は毎回の要求を打ち切るので、Claude の応答が遅いだけで返答できなくなる。
        env = client.options.env
        if env.get("CLAUDE_STREAM_FIRST_BYTE_TIMEOUT_MS") != "10000" or "API_TIMEOUT_MS" in env:
            raise RuntimeError(f"応答が来ない要求を送り直す設定が違う（{env}）")
        if int(Path("/proc/sys/net/ipv4/tcp_retries2").read_text()) > 4:
            raise RuntimeError("通らない接続を切る設定（tcp_retries2）が無い")
    finally:
        await client.disconnect()


async def searches():
    import search
    async with Client(search.server()["instance"]) as client:
        text = (await client.call_tool("web_search", {"query": "確認"})).content[0].text
    if TITLE not in text:
        raise RuntimeError(f"検索の結果が返らない（{text[:100]}）")


async def main():
    failed = False
    for name, check in (("api と relay の起動", started), ("会話の接続", lambda: connects(False)), ("自発的な発話の接続", lambda: connects(True)), ("検索のツール", searches)):
        since = time.monotonic()
        try:
            await check()
            print(f"ok  {name}（{time.monotonic() - since:.1f} 秒）", flush=True)
        except Exception as e:
            failed = True
            print(f"失敗  {name}: {''.join(traceback.format_exception_only(e)).strip()}", flush=True)
    sys.exit(failed)


asyncio.run(main())
PY
then
  echo "イメージの確認は、すべて通った"
else
  compose ps -a --format '{{.Service}}: {{.Status}}'
  compose logs --no-color --tail 25 api relay
  exit 1
fi
