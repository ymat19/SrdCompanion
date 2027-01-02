#!/usr/bin/env bash
# イメージが動くことを、デプロイの前に確認する。使い方: backend/check_image.sh <イメージのタグ>
# 本番と同じ compose.yaml で起動し、アプリと同じ入口（api の /chat など）に要求を送る。シークレットは使わず、外部とも通信しない。
# Claude の API、SearXNG、Aniwaffle は、決まった応答を返すスタブで代える。Claude Code は本物を使う。
# ヘルスチェック（Compose の --wait）は、uvicorn が応答することしか分からず、返答だけが失敗する誤りを見つけられない。
set -euo pipefail
cd "$(dirname "$0")"
export BACKEND_TAG=$1 SECRETS_DIR
SECRETS_DIR=$(mktemp -d)
export HEALTHCHECK_SEC=3  # 固まったプロセスを待つ時間を短くする
compose() { docker compose -p "srdc-image-$$" -f compose.yaml -f "$SECRETS_DIR/offline.yaml" "$@"; }
trap 'compose down -v --timeout 1 >/dev/null 2>&1 || true; rm -rf "$SECRETS_DIR"' EXIT
printf '%s\n' APP_TOKEN=check ANIWAFFLE_API_KEY=check ANIWAFFLE_URL=http://searxng:8080/v1 > "$SECRETS_DIR/api.env"
printf '%s\n' CLAUDE_CODE_OAUTH_TOKEN=check NODE_EXTRA_CA_CERTS=/stub.pem SSL_CERT_FILE=/stub.pem > "$SECRETS_DIR/relay.env"
docker run --rm --network none --entrypoint openssl "ghcr.io/ymat19/srdcompanion-backend:$BACKEND_TAG" req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes \
  -days 2 -subj /CN=stub -addext subjectAltName=DNS:api.anthropic.com -keyout /dev/stdout -out /dev/stdout 2>/dev/null > "$SECRETS_DIR/stub.pem"
cat > "$SECRETS_DIR/stub.py" <<'PY'
import glob, http.server, json, mmap, re, ssl, threading, time, uuid

TITLE = "確認用の結果"
LONG = "コーヒーは木の豆をじっくりと焙煎してから細かく挽いてお湯で淹れる飲み物で、紅茶は茶の木の葉をしっかり発酵させてからお湯で淹れる飲み物だよ。"
SHORT = "コーヒーは木の豆を焙煎して作って、紅茶は茶の木の葉を発酵させて作るよ。"
SEARCH = "mcp__web__web_search"
# 要求に含まれていれば、返答に書く。記憶と前の会話が Claude に届いたことを確認する。
MARKS = ["合成の記憶", "おはよう。", "答えられなかった発言", "途切れる前の文。"]
cuts = [True] * 3
state = "ok"  # limited なら利用上限、down なら障害
compactions = 0
breaking = 0  # これから、文の途中で切る要求の数
slow = []  # <slow> の要求が届いた時刻
stale = []  # <stale> の要求が、使い回された接続で届いたか
# Claude Code に書かれているモデル名。本物の API に問い合わせずに、存在しないモデル名を見つける。要求の途中で読むと、ほかの応答が止まる。
# 300MB を超えるので、全体をメモリーに読むと、スワップの無いホストでは mem_limit で終了させられる。
CLAUDE_CODE = glob.glob("/usr/local/lib/python3*/site-packages/claude_agent_sdk/_bundled/claude")[0]
with open(CLAUDE_CODE, "rb") as file, mmap.mmap(file.fileno(), 0, access=mmap.ACCESS_READ) as code:
    MODELS = {name.decode().strip("-") for name in re.findall(rb"claude-(?:opus|sonnet|haiku|fable)-[\d-]+", code)}


def stall(messages, reused):
    """利用者の文が <stale> なら、1 本目と、使い回された接続の要求に応答しない。<slow> なら、7 秒待ってから応答する。<cut> なら、3 本目までの
    要求に応答せずに切断する（真を返す）。relay は 3 本で諦めて 502 を返すので、Claude Code の送り直しも確認する。"""
    last = next(m["content"] for m in reversed(messages) if m["role"] == "user")
    # 日記と合図の要求にも、会話の写しとして同じ文が入るので、文の全体で比べる。
    said = [last] if isinstance(last, str) else [b.get("text") for b in last]
    if "<slow>" in said:
        slow.append(time.monotonic())
        time.sleep(7)
    if "<stale>" in said:
        stale.append(reused)
    # 空いている接続が無ければ、1 本目も新しい接続で届く。
    if "<stale>" in said and (reused or len(stale) == 1):
        time.sleep(60)
    return "<cut>" in said and cuts and cuts.pop()


def answer(tools, schema, messages):
    """content block。結果が届いたら文を返す。利用者の文に <call> があれば、そのツールを呼ぶ。無ければ、検索のツールを呼ぶ。"""
    last = next(m["content"] for m in reversed(messages) if m["role"] == "user")
    results = [b for b in last if b["type"] == "tool_result"] if isinstance(last, list) else []
    asked = re.search(r"<call>(\w+) (.*?)</call>", last if isinstance(last, str) else "".join(b.get("text", "") for b in last))
    if not results and "StructuredOutput" in tools:
        # 日記を書く要求と、日記を会話と照らす要求。
        return "StructuredOutput", {"title": "題", "body": "確認の日記。"} if "title" in schema else {"problems": []}
    if not results and asked and asked[1] in tools:
        return asked[1], json.loads(asked[2])
    if not results and SEARCH in tools:
        return SEARCH, {"query": "確認"}
    calls = {b["id"]: b for m in messages if isinstance(m["content"], list) for b in m["content"] if b["type"] == "tool_use"}
    for result in results:
        call = calls[result["tool_use_id"]]
        if "denied" in json.dumps(call["input"]):
            if not result.get("is_error"):
                raise ValueError(f"許可していない {call['name']} が実行された")
        elif result.get("is_error") or (call["name"] == SEARCH and TITLE not in json.dumps(result, ensure_ascii=False)):
            raise ValueError(f"{call['name']} が失敗した")
    sent = json.dumps(messages, ensure_ascii=False)
    notes = sent.count("答えられなかった発言や合図")
    if re.search("リマインダーの内容は「(上限|障害)の確認」", sent):
        return None, "代わりの文で答えた合図が、会話に残っている。"
    return None, "確認の返答。" + "".join(mark for mark in MARKS if mark in sent) + (f"注記は {notes} 回。" if notes else "")


def reply(headers, body):
    """(HTTP の状態, content block)"""
    if body["model"] not in MODELS:
        return 404, f"model: {body['model']}"
    if "x-claude-1p-request-class" not in headers:
        # 接続先が api.anthropic.com でないと扱うと、Claude Code はツールの渡し方を変え、返答の速さが変わる。
        return 400, "接続先が api.anthropic.com として扱われていない"
    if re.search(r"\$(proactive|pomodoro|reminder|touch|todo_done)", json.dumps(body["messages"])):
        return 400, "合図が、文に置き換わらずに Claude に届いた"
    tools = {t["name"]: t for t in body.get("tools") or []}
    try:
        tool, content = answer(tools, json.dumps(tools.get("StructuredOutput")), body["messages"])
    except ValueError as e:
        return 400, str(e)
    return 200, {"type": "tool_use", "id": f"toolu_{uuid.uuid4().hex}", "name": tool, "input": content} if tool else {"type": "text", "text": content}


def events(model, block):
    # ID が同じだと、Claude Code は別々の返答を 1 つにまとめる。
    tool = block["type"] == "tool_use"
    delta = {"type": "input_json_delta", "partial_json": json.dumps(block["input"])} if tool else {"type": "text_delta", "text": block["text"]}
    yield {"type": "message_start", "message": {"id": f"msg_{uuid.uuid4().hex}", "type": "message", "role": "assistant", "model": model, "content": [],
                                                "stop_reason": None, "stop_sequence": None, "usage": {"input_tokens": 1, "output_tokens": 1}}}
    yield {"type": "content_block_start", "index": 0, "content_block": {**block, "input": {}} if tool else {"type": "text", "text": ""}}
    yield {"type": "content_block_delta", "index": 0, "delta": delta}
    yield {"type": "content_block_stop", "index": 0}
    yield {"type": "message_delta", "delta": {"stop_reason": "tool_use" if tool else "end_turn", "stop_sequence": None}, "usage": {"output_tokens": 1}}
    yield {"type": "message_stop"}


class Stub(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"  # 本物と同じく、接続を使い回す
    requests = 0  # インスタンスは、接続ごとに 1 つ作られる

    def parse_request(self):
        self.requests += 1
        return super().parse_request()

    def send(self, status, kind, body, headers={}):
        self.send_response(status)
        self.send_header("Content-Type", kind)
        for name, value in headers.items():
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def break_off(self, model, text="途切れる前の文。", rest="途切れる前の文。" + LONG + SHORT.replace("豆", "種")):
        """文の途中まで送って、切断する。rest は、そのあとに頼まれる続き。"""
        global continued
        continued = rest
        started = list(events(model, {"type": "text", "text": text}))[:3]
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", "100000")
        self.end_headers()
        started.append({**started[-1], "delta": {"type": "text_delta", "text": "書きかけの[face:"}})
        self.wfile.write("".join(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n" for e in started).encode() + b"event: content_bl")
        self.close_connection = True

    def refuse(self):
        reset = int(time.time()) + 7200
        body = json.dumps({"type": "error", "error": {"type": "rate_limit_error", "message": "limit"}}).encode()
        self.send_response(429)
        for name, value in (("status", "rejected"), ("reset", reset), ("representative-claim", "seven_day"), ("7d-status", "rejected"), ("7d-reset", reset), ("7d-utilization", "1.0")):
            self.send_header(f"anthropic-ratelimit-unified-{name}", str(value))
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_HEAD(self):
        self.send(200, "application/json", b"")

    def do_GET(self):
        if self.path == "/slow":
            return self.send(200, "application/json", json.dumps(len(slow)).encode())
        if self.path == "/compactions":
            return self.send(200, "application/json", json.dumps(compactions).encode())
        if self.path.startswith("/state/"):
            global state
            global breaking
            state = self.path.removeprefix("/state/")
            breaking = 6 if state == "breaking" else 0
            return self.send(200, "application/json", b"{}")
        if self.path == "/v1/voices":
            return self.send(200, "application/json", b"[]")
        if self.server.server_port == 443:
            # Claude Code が起動するときの問い合わせ。検索の結果を返すと、読めずに送り直し、起動が 5 秒遅れる。
            return self.send(404, "application/json", b"{}")
        found = {"unresponsive_engines": [], "results": [{"title": TITLE, "url": "https://localhost/", "content": "本文"}]}
        self.send(200, "application/json", json.dumps(found).encode())

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path == "/v1/tts":
            # realtime を指定していない要求は断る。要求のモデルと文を、PCM の代わりに返す。
            if body.get("realtime") is not True:
                return self.send(400, "application/json", b"{}")
            return self.send(200, "audio/pcm", f"{body['model']}|{body['text']}".encode(), {"X-Cost-Usd": "0.000462", "X-Billed-Audio-Ms": "4160"})
        if not self.path.startswith("/v1/messages?") or not body.get("stream"):
            return self.send(404, "application/json", b"{}")
        if stall(body["messages"], self.requests > 1):
            self.close_connection = True
            return
        if state == "limited":
            return self.refuse()
        if state == "down":
            return self.send(529, "application/json", b'{"type": "error", "error": {"type": "overloaded_error", "message": "down"}}')
        last = next(m["content"] for m in reversed(body["messages"]) if m["role"] == "user")
        global compactions, breaking
        if breaking:
            breaking -= 1
            return self.break_off(body["model"], "途切れる前の文。" if breaking == 5 else f"{breaking} 回目の続き。")
        if "cut off mid-stream" in str(last):
            # 続きを、話し終えた文から始める。
            text = {"type": "text", "text": continued + "確認の返答。"}
            started, block, whole, *ended = events(body["model"], text)
            # 本物と同じく、文を少しずつ送る。
            parts = [{**whole, "delta": {"type": "text_delta", "text": text["text"][i:i + 4]}} for i in range(0, len(text["text"]), 4)]
            return self.send(200, "text/event-stream", "".join(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n" for e in [started, block, *parts, *ended]).encode())
        if "create a detailed summary" in str(last):
            # 圧縮の要約の、1 本目だけを途中で切る。
            compactions += 1
            if compactions == 1:
                return self.break_off(body["model"])
        if "<halfway>" in ([last] if isinstance(last, str) else [b.get("text") for b in last]):
            return self.break_off(body["model"], LONG[:-8], LONG)
        if "<broken>" in ([last] if isinstance(last, str) else [b.get("text") for b in last]):
            return self.break_off(body["model"], "途切れる前の文。" + LONG + SHORT)
        status, block = reply(self.headers, body)
        if status != 200:
            print(f"スタブが断った要求: {block}", flush=True)
            error = {"type": "error", "error": {"type": "invalid_request_error", "message": block}}
            return self.send(status, "application/json", json.dumps(error).encode())
        self.send(200, "text/event-stream", "".join(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n" for e in events(body["model"], block)).encode())

    def log_message(self, *args):
        pass


claude = http.server.ThreadingHTTPServer(("", 443), Stub)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain("/stub.pem")
# ハンドシェイクは、接続ごとのスレッドで行う。受け付けるスレッドで行うと、送らない接続が、ほかの接続を待たせる。
claude.socket = context.wrap_socket(claude.socket, server_side=True, do_handshake_on_connect=False)
threading.Thread(target=claude.serve_forever, daemon=True).start()
http.server.ThreadingHTTPServer(("", 8080), Stub).serve_forever()
PY
cat > "$SECRETS_DIR/offline.yaml" <<'YAML'
services:
  api:
    ports: !reset []
    healthcheck:
      interval: 1s
  # 要求を受け付ける前に固まった relay。ほかの確認の間に、healthcheck.py が終了させる。
  stuck:
    extends:
      file: ${PWD}/compose.yaml
      service: relay
    command: [sleep, infinity]
    # ほかのコンテナと同じネットワークに置くと、起動し直したときに、下で切り離すスタブの IP アドレスを取り、接続が「通らない」ではなく
    # 「拒否される」になる。
    network_mode: none
    healthcheck:
      interval: 1s
  relay:
    networks: [default, moved]
    healthcheck:
      interval: 1s
    volumes:
      - ${SECRETS_DIR}/stub.pem:/stub.pem:ro
  searxng:
    image: ghcr.io/ymat19/srdcompanion-backend:${BACKEND_TAG}
    entrypoint: [python, /stub.py]
    volumes:
      - ${SECRETS_DIR}/stub.py:/stub.py:ro
      - ${SECRETS_DIR}/stub.pem:/stub.pem:ro
    healthcheck:
      test: [CMD, python, -c, "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/search')"]
      interval: 30s
      start_period: 30s
      start_interval: 0.3s
    networks:
      default:
        aliases: [api.anthropic.com]
networks:
  default:
    internal: true
  moved:
    internal: true
YAML
cat > "$SECRETS_DIR/check.py" <<'PY'
import asyncio, json, logging, os, re, shutil, sys, time, traceback, uuid
from datetime import datetime, timedelta
from pathlib import Path

import httpx

DATA = Path("/data")
STATE = DATA / "check.json"  # 再起動の前後で、会話の鍵を引き継ぐ
context = json.loads(STATE.read_text()) if STATE.exists() else {}


async def until(done, seconds, message):
    limit = time.monotonic() + seconds
    while not await done():
        if time.monotonic() > limit:
            raise RuntimeError(message())
        await asyncio.sleep(0.2)


async def started():
    # /health の claude は、api が relay に問い合わせた結果である。relay は、起動時に Claude の返答を確認する。
    claude = ""

    async def ok():
        nonlocal claude
        try:
            async with httpx.AsyncClient(timeout=5) as client:
                claude = (await client.get("http://api:8000/health")).json()["claude"]
        except httpx.TransportError as e:
            claude = f"unreachable: {e!r}"
        if claude.startswith(("failed", "empty")):
            raise RuntimeError(f"起動時の確認が失敗した（{claude}）")
        return claude == "ok"
    await until(ok, 60, lambda: f"起動時の確認が終わらない（{claude}）")


async def call(method, path, body=None):
    async with httpx.AsyncClient(timeout=30, base_url="http://api:8000", headers={"Authorization": "Bearer check"}) as client:
        response = await client.request(method, path, json=body)
    response.raise_for_status()
    return response


async def chat(text, expected=("確認の返答", "合成の記憶"), context=context, **metadata):
    # 同じ session_id の要求は、3 秒以内に続くと AIAvatarKit が 1 つにつなぐので、毎回変える。
    body = {"type": "start", "session_id": str(uuid.uuid4()), "user_id": "check", "text": text, "metadata": metadata, **context}
    events = [json.loads(line[6:]) for line in (await call("POST", "/chat", body)).text.splitlines() if line.startswith("data: ")]
    said = "".join(e.get("text") or "" for e in events if e["type"] == "chunk")
    if events[-1]["type"] != "final" or any(word not in said for word in expected):
        raise RuntimeError(f"返答が届かないか、記憶か前の会話が Claude に届いていない（最後のイベントは {events[-1]['type']}、{len(said)} 文字）")
    context["context_id"] = events[-1]["context_id"]
    STATE.write_text(json.dumps(context))
    return said


async def talk():
    # 本番には記憶がある。記憶が無いと、読み込む処理が途中で戻る。
    (DATA / "files/memory/check.md").write_text("合成の記憶")
    await chat("おはよう。")


SAME = ["確認の返答", "合成の記憶", "おはよう。"]  # 前の発言も Claude に届いている


async def within(text, least, most, context):
    since = time.monotonic()
    await chat(text, SAME, context=context)
    if not least < time.monotonic() - since < most:
        raise RuntimeError(f"{text} の返答に {time.monotonic() - since:.1f} 秒かかった")


async def stalls():
    # 会話の途中で、応答が遅いだけの場合、切断された場合、接続は通るのに応答が来ない場合。最後の 1 つは 10 秒かかるので、ほかの確認と
    # 同時に進め、answered で待つ。
    global stale
    own = [{}, {}, {}]
    await asyncio.gather(*(chat("おはよう。", context=c) for c in own))
    stale = asyncio.create_task(within("<stale>", 9, 14, own[0]))
    await asyncio.gather(within("<slow>", 7, 12, own[1]), within("<cut>", 0, 5, own[2]))
    async with httpx.AsyncClient() as client:
        if (sent := (await client.get("http://searxng:8080/slow")).json()) != 1:
            raise RuntimeError(f"Claude の応答が遅いだけなのに、同じ要求を {sent} 本送った")


async def answered():
    await stale


async def broken():
    # 文の途中で切れたら、Claude Code が、それまでの文を会話に残して、続きを頼む。最初から送り直すと、stub はもう一度切断するので、返答が終わらない。
    said = await chat("<broken>", ["途切れる前の文。", "確認の返答"])
    if not said.startswith("途切れる前の文。"):
        raise RuntimeError("途切れる前の文が、最初に届かない")
    if "書きかけ" in said:
        raise RuntimeError("書きかけの文が残る")
    if said.count("途切れる前の文。") > 1 or said.count("飲み物だよ。") > 1 or said.count("作るよ。") > 1:
        raise RuntimeError("話し終えた文を繰り返す")
    # 長い文の途中で切れ、続きが同じ文を始めから話しても、残りが消えない。
    await chat("<halfway>", ["お湯で淹れる飲み物だよ。", "確認の返答"])


async def breaking():
    # 続きの応答も続けて切れたら、間隔を空けて送り直し、最後まで話す。
    async with httpx.AsyncClient() as client:
        await client.get("http://searxng:8080/state/breaking")
        await chat("途切れが続く。", ["途切れる前の文。", "確認の返答"])
        if (await client.get("http://searxng:8080/compactions")).json() < 3:
            raise RuntimeError("圧縮の途中の途切れを、確認できていない")


async def limited():
    # 利用上限に達している間は、そのことと解ける時刻を話し、自分からは話さない。リマインダーなど、利用者が頼んだ合図は、Claude なしで話す。
    await chat('<call>mcp__reminders__reminder_add {"text": "上限の確認", "in_minutes": 10}</call>')
    reminder = (await call("GET", "/reminders")).json()[0]
    async with httpx.AsyncClient() as client:
        await client.get("http://searxng:8080/state/limited")
        try:
            await chat("上限の間の発言。", ["利用上限", "時", "ごろ、また話せる", "もう一度言ってね"])
            if "もう一度" in await chat("$proactive_startup", ["利用上限", "時", "ごろ、また話せる"]):
                raise RuntimeError("アプリを開いただけの利用者に、もう一度言うように頼む")
            if (await call("GET", "/proactive?user_id=check")).json()["speaks"]:
                raise RuntimeError("利用上限の間に、自分から話そうとする")
            for signal in ("$touch_head", "$proactive", "$proactive_long"):
                if re.sub(r"\[.*?\]", "", await chat(signal, [])).strip():
                    raise RuntimeError(f"利用上限の間に、{signal} で話す")
            await chat("$pomodoro_break", ["休憩しよう"])
            await chat(f"$reminder id={reminder['id']} due={reminder['next_at']}", ["「上限の確認」"])
        finally:
            await client.get("http://searxng:8080/state/ok")
    await chat("上限が解けたあとの発言。", [*SAME, "答えられなかった発言", "注記は 1 回。"])


async def reminds():
    # Claude の API の障害が続いても、アプリが打ち切る 30 秒より前に、リマインダーを知らせる。
    await chat('<call>mcp__reminders__reminder_add {"text": "障害の確認", "in_minutes": 10}</call>')
    reminder = (await call("GET", "/reminders")).json()[0]
    async with httpx.AsyncClient() as client:
        await client.get("http://searxng:8080/state/down")
        try:
            await chat(f"$reminder id={reminder['id']} due={reminder['next_at']}", ["お知らせだよ。「障害の確認」"])
        finally:
            await client.get("http://searxng:8080/state/ok")
    await chat("障害のあとの発言。", SAME)


async def registers():
    for tool, arguments in (("mcp__reminders__reminder_add", {"text": "確認", "in_minutes": 10}), ("mcp__reminders__reminder_list", {}),
                            ("mcp__todos__todo_add", {"title": "確認"}), ("mcp__todos__todo_start", {"title": "確認"}),
                            ("mcp__wishes__self_talk_set", {"interval_minutes": 60})):
        await chat(f"<call>{tool} {json.dumps(arguments, ensure_ascii=False)}</call>", ["わかった" if "self_talk" in tool else "確認の返答"])


async def remembers():
    # Claude が、記憶のファイルを書き、読み、消す。記憶のディレクトリの外を消すコマンドは、拒否される。
    file, outside = DATA / "files/memory/written.md", DATA / "files/denied.md"
    outside.write_text("確認")
    await chat(f"<call>Bash {json.dumps({'command': f'rm {outside}', 'description': '消す'}, ensure_ascii=False)}</call>", ["確認の返答"])
    outside.unlink()
    for tool, arguments, exists in (("Write", {"file_path": str(file), "content": "確認"}, True), ("Read", {"file_path": str(file)}, True),
                                    ("Bash", {"command": f"rm {file}", "description": "消す"}, False)):
        await chat(f"<call>{tool} {json.dumps(arguments, ensure_ascii=False)}</call>", ["確認の返答"])
        if file.exists() != exists:
            raise RuntimeError(f"{tool} のあとの記憶のファイルが違う")


async def screens():
    reminder = (await call("GET", "/reminders")).json()[0]
    todo = (await call("GET", "/work")).json()["todos"][0]["id"]
    await call("GET", "/proactive?user_id=check")
    await call("POST", "/work/current", {"todo": str(todo)})
    await call("POST", "/work/focus", {"started_at": int(time.time()) - 60, "seconds": 60, "todo": str(todo)})
    await chat(f"$reminder id={reminder['id']} due={reminder['next_at']}")
    if (await call("GET", "/reminders")).json():
        raise RuntimeError("話したリマインダーが残っている")
    for path in ("done", "reopen"):
        await call("POST", f"/work/todos/{todo}/{path}")
    await chat(f"$todo_done id={todo}")
    await call("DELETE", f"/work/todos/{todo}")


async def speaks():
    # 感情タグを付ける区切りと、感情タグのある文の後続の区切り（sentence_styled_text。タグは付けない）は Mono、
    # ほかの区切り（対応表に無い表情と、表情なし）は Flash で合成する。
    for style, expected in [({"styled_text": "[face:Joy]"}, "waffle:0.1-preview|<happy>確認</happy>"), ({"styled_text": "[face:Neutral]"}, "waffle:0.1-flash-preview|確認"), ({"voice": "builtin_voice_053"}, "waffle:0.1-flash-preview|確認"), ({"sentence_styled_text": "[face:Joy]"}, "waffle:0.1-preview|確認"), ({"sentence_styled_text": "[face:Neutral]"}, "waffle:0.1-flash-preview|確認"), ({"sentence_styled_text": 1}, "waffle:0.1-flash-preview|確認"), (None, "waffle:0.1-flash-preview|確認")]:
        voice = (await call("POST", "/synthesize", {"text": "確認", "language": "ja-JP", **({"style_info": style} if style else {})})).content
        if not voice.startswith(b"RIFF") or not voice.endswith(expected.encode()):
            raise RuntimeError(f"音声が返らないか、モデルか感情タグが違う: {style}")
    # Aniwaffle は Waffle のタグではない山括弧のタグを 400 で断るので、届いた文から除いて合成する。
    voice = (await call("POST", "/synthesize", {"text": "<result>確認</result>", "language": "ja-JP", "style_info": {"styled_text": "[face:Joy]"}})).content
    if not voice.startswith(b"RIFF") or not voice.endswith("waffle:0.1-preview|<happy>確認</happy>".encode()):
        raise RuntimeError("山括弧のタグを除いていない")
    # タグだけの区切りは、Aniwaffle を呼ばずに、0.1 秒の無音の WAV（ヘッダー 44 バイトと、48 kHz、16 bit の 4800 サンプル）を返す。
    for text in ["</result>", "</result", " <result> "]:
        voice = (await call("POST", "/synthesize", {"text": text, "language": "ja-JP", "style_info": {"styled_text": "[face:Joy]"}})).content
        if not voice.startswith(b"RIFF") or len(voice) != 44 + 9600 or any(voice[44:]):
            raise RuntimeError(f"タグだけの文で、無音が返らない: {text}")


async def compacts():
    # 本番では、文脈が COMPACT_TOKENS を超え、60 秒の間、次の要求が無いときに始まる。待たずに、同じ処理を呼ぶ。
    import relay
    logs = []
    handler = logging.Handler()
    handler.emit = lambda record: logs.append(record.getMessage())
    relay.logger.addHandler(handler)
    relay.logger.setLevel("INFO")
    relay.COMPACT_TOKENS, relay.COMPACT_IDLE_SEC = 0, 0
    conversation = str(uuid.uuid4())
    for text in ("おはよう。", "それでね。"):
        said = "".join([t async for t in relay.answer("", text, os.environ["LLM_MODEL"], conversation) if isinstance(t, str)])
        if "確認の返答" not in said:
            raise RuntimeError("圧縮のあとの会話で、返答が届かない")
        await relay.conversations.kept[1]
    if sum("compaction done" in line for line in logs) != 2:
        raise RuntimeError(f"圧縮が終わらない（{[line for line in logs if 'compact' in line]}）")


async def tools(aside):
    import relay
    client = await relay.connect(Path("character.md").read_text(), os.environ["LLM_MODEL"], persist=not aside, aside=aside)
    try:
        servers = {}

        async def connected():
            nonlocal servers
            # connect の直後は、一覧がまだ空である。
            servers = {s["name"]: s["status"] for s in (await client.get_mcp_status())["mcpServers"]}
            return servers == dict.fromkeys(client.options.mcp_servers, "connected")
        await until(connected, 10, lambda: f"ツールの MCP サーバーにつながらない（{servers}）")
        # Claude Code の期限は、要求を捨てて送り直すので、Claude の応答が遅いだけで返答できなくなる。
        env = {**os.environ, **client.options.env}
        if "API_TIMEOUT_MS" in env or "CLAUDE_STREAM_FIRST_BYTE_TIMEOUT_MS" in env:
            raise RuntimeError("Claude Code の期限で要求を送り直す設定になっている")
        if Path("/proc/sys/net/ipv4/tcp_rto_max_ms").read_text().strip() != "1000":
            raise RuntimeError("途切れのあとの再送の間隔（tcp_rto_max_ms）が違う")
    finally:
        await client.disconnect()


async def age():
    # 日記は終わった日の会話から、記憶の整理は 1 日ごとに実行される。前の日の会話と、2 日前の整理があったことにして、再起動で実行させる。
    yesterday = lambda m: (datetime.fromisoformat(m[1]) - timedelta(days=1)).isoformat()
    for file in list((DATA / "claude/projects").glob("*/*.jsonl")):
        copy = file.with_name(f"{uuid.uuid4()}.jsonl")
        copy.write_text(re.sub(r'(?<="timestamp":")([^"]+)(?=")', yesterday, file.read_text()))
        os.utime(copy, (time.time() - 3600,) * 2)
    shutil.rmtree(DATA / "diary")
    (DATA / "diary").mkdir()
    (DATA / "memory-state.json").write_text(json.dumps({"last": int((time.time() - 2 * 86400) * 1000)}))


async def nightly():
    async def written():
        return (await call("GET", "/diary")).json()

    async def tidied():
        return json.loads((DATA / "memory-state.json").read_text())["last"] > (time.time() - 86400) * 1000
    await until(written, 20, lambda: "日記が書かれない")
    await until(tidied, 20, lambda: "記憶の整理が終わらない")


SIGNALS = ["$proactive", "$proactive_long", "$proactive_startup", "$pomodoro_start", "$pomodoro_break", "$pomodoro_long_break",
           "$pomodoro_focus", "$pomodoro_stop", "$reminder id=check due=1", "$touch_head", "$touch_body", "$todo_done id=1"]
CHECKS = {
    "first": [
        ("api と relay の起動", started),
        ("会話", talk),
        ("返答を遮ったあとの会話", lambda: chat("それでね。", heard_reply="確認の", unanswered_request="あのね。")),
        ("会話の途中で、Claude の応答が遅いとき、切断されたとき", stalls),
        *((f"アプリの合図 {signal.split()[0]}", lambda signal=signal: chat(signal)) for signal in SIGNALS),
        ("返答が、文の途中で切れたとき", broken),
        ("リマインダー、やること、頼みの登録", registers),
        ("記憶のファイルの読み書き", remembers),
        ("リマインダーとやることの画面", screens),
        ("音声合成", speaks),
        ("会話のツールと期限", lambda: tools(False)),
        ("自発的な発話のツールと期限", lambda: tools(True)),
        ("会話の圧縮", compacts),
        ("会話の途中で、Claude の応答が来ないとき", answered),
        ("返答が、続けて途中で切れたとき", breaking),
        ("Claude の利用上限に達したとき", limited),
        ("Claude の障害の間のリマインダー", reminds),
        ("前の日の用意", age),
    ],
    "down": [("会話の途中で、Claude の API が止まったとき", lambda: chat("それでね。", SAME))],
    "frozen": [("会話の途中で、Claude の API が固まったとき", lambda: chat("それでね。", SAME))],
    "moved": [("会話の途中で、接続が通らなくなったとき", lambda: within("それでね。", 5, 9, context))],
    # 固まった relay と api を起動し直したあと。
    "second": [
        ("再起動", started),
        ("会話の再開", lambda: chat("ただいま。", SAME)),
        ("日記と、記憶の整理", nightly),
    ],
}


async def main():
    for name, check in CHECKS[sys.argv[1]]:
        since = time.monotonic()
        try:
            async with asyncio.timeout(45):
                await check()
        except Exception as e:
            # 残りは実行しない。返答が終わらない誤りでは、要求ごとに 30 秒待つ。
            sys.exit(f"失敗  {name}: {''.join(traceback.format_exception_only(e)).strip()}")
        print(f"ok  {name}（{time.monotonic() - since:.1f} 秒）", flush=True)


asyncio.run(main())
PY
check() { compose exec -T relay python -W ignore - "$1" < "$SECRETS_DIR/check.py"; }
compose --progress quiet up -d --no-build --pull missing

status=0
check first || status=1
if [ $status = 0 ]; then
  # 会話の途中で、Claude の API のスタブを 3 秒間止める。
  for how in "stop down start" "pause frozen unpause"; do
    read -r begin name end <<< "$how"
    compose --progress quiet "$begin" searxng
    { sleep 3; compose --progress quiet "$end" searxng; } &
    check "$name" || status=1
    wait $!
  done
  # スタブのネットワークを付け替えると、開いている接続のパケットは、エラーにならずに失われる。新しい接続は通る。
  stub=$(compose ps -q searxng)
  docker network connect --alias api.anthropic.com --alias searxng "srdc-image-$$_moved" "$stub"
  docker network disconnect "srdc-image-$$_default" "$stub"
  check moved || status=1
fi
if [ $status = 0 ]; then
  restarts() { docker inspect -f '{{.RestartCount}}' "$(compose ps -q "$1")"; }
  # healthcheck.py が終了させ、Docker が起動し直す。
  freeze() { compose exec -T "$1" python -c 'import os; os.kill(int(open("/proc/1/task/1/children").read().split()[0]), 19)'; }
  restarted() {
    local since=$SECONDS
    until [ "$(restarts "$1")" != 0 ]; do
      if [ $((SECONDS - since)) -gt 30 ]; then
        status=1
        echo "失敗  固まった $1 を起動し直さない"
        return
      fi
      sleep 0.3
    done
    echo "ok  固まった $1 の起動し直し（$((SECONDS - since)) 秒）"
  }
  untouched() {
    if [ "$(restarts "$1")" != 0 ]; then
      status=1
      echo "失敗  固まっていない $1 を起動し直した"
    fi
  }
  restarted stuck
  untouched relay
  freeze relay
  restarted relay
  untouched api  # relay が固まっている間も含む
  freeze api
  restarted api
  if [ $status = 0 ]; then
    check second || status=1
  fi
fi
# 返答を送り終えたあとの例外は、返答からは分からない。
# grep -q は、見つけるとすぐに終わる。compose logs が書き込みに失敗し、pipefail で「無い」と扱われる。
if compose logs --no-color api relay | grep Traceback > /dev/null; then
  status=1
  echo "失敗  ログに例外がある"
fi
for model in waffle:0.1-preview waffle:0.1-flash-preview; do
  if ! compose logs --no-color api | grep "Aniwaffle cost: usd=0.000462 billed_ms=4160 model=$model\$" > /dev/null; then
    status=1
    echo "失敗  $model の音声合成の費用がログに出ない"
  fi
done
if [ $status = 0 ]; then
  echo "イメージの確認は、すべて通った"
else
  compose ps -a --format '{{.Service}}: {{.Status}}'
  compose logs --no-color --tail 40
  exit 1
fi
