"""Claude Code の要求を api.anthropic.com に送る。応答が始まらなければ、元の要求を残したまま 2 本目を送り、先に始まった応答を返す。

接続が通らなくなっていれば 5 秒で、通っていれば（Claude の応答が遅いだけとみて）10 秒で送る。Claude Code の期限（API_TIMEOUT_MS と
CLAUDE_STREAM_FIRST_BYTE_TIMEOUT_MS）は、元の要求を捨てて送り直すので、応答が毎回期限より遅いと返答できない。

同じ機能は Envoy（hedge_on_per_try_timeout）にあるが、使わない。別のコンテナかプロセスになり、それだけが止まるか固まると、Claude Code が
接続先を起動時にしか決めないので、会話の途中では直接の接続に切り替わらず、返答が止まり続けた。切り替える処理をここに書くと、Envoy を
使わないときと同じ量になる。PyPI には、応答を流しながら 2 本目を送る httpx 用のライブラリが見つからなかった。
"""
import asyncio
import difflib
import json
import logging
import re
import socket
import struct
import time

from fastapi import APIRouter, Request, Response
from fastapi.responses import StreamingResponse
import httpx

logger = logging.getLogger("uvicorn.error")
router = APIRouter()

URL = "https://api.anthropic.com"
PREFIX = "/claude"
# 会話の圧縮では、Claude Code は途切れた要約の続きを頼まずに失敗する。この接続先の要求は、途切れたら最初から送り直させる（events を通さない）。
WHOLE = PREFIX + "/whole"
# 接続先が api.anthropic.com でないと、Claude Code はツールの渡し方と、裏の要求のモデルを変える。送り先は api.anthropic.com なので、
# 直接つなぐときと同じ要求を送らせる。文書に無い変数なので、check_image.sh で効果を確認する。
ENV = {"ANTHROPIC_BASE_URL": f"http://127.0.0.1:8001{PREFIX}", "_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL": "1"}

HEDGE_SEC = 5
SLOW_HEDGE_SEC = 10  # 接続が通っていても、その先で失われていることがある。relay は 14 秒でツールを止めるので、検索が間に合う値にする
TCP_ESTABLISHED = 1  # Linux の値。socket モジュールには無い
SILENT_SEC = 3  # 接続か ACK をこれより長く待っていれば、接続が通らないとみなす
MAX_REQUESTS = 3  # 増やすと、Claude が遅い時間帯に使用量がその分増える
# 接続ごとのヘッダー（RFC 9110 の 7.6.1）と、httpx と uvicorn が付け直すもの。
OWN_HEADERS = {b"host", b"connection", b"keep-alive", b"transfer-encoding", b"content-length", b"date", b"server"}


def client(reuse: bool) -> httpx.AsyncClient:
    # 通信の無い間も 2 秒ごとに ACK を求め、is_broken で読む。ACK が 5 回続けて返らない接続は、7 秒で切れる。
    # 短くすると、短い途切れでも切れて、続きを頼み直す（events）ので、話が途中で変わりやすくなる。
    keepalive = [(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1), (socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, 2),
                 (socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, 1), (socket.IPPROTO_TCP, socket.TCP_KEEPCNT, 5),
                 (socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)]
    limits = httpx.Limits(max_keepalive_connections=20 if reuse else 0, keepalive_expiry=300)
    return httpx.AsyncClient(transport=httpx.AsyncHTTPTransport(limits=limits, socket_options=keepalive), timeout=None)


# 2 本目からは、必ず新しい接続を使う。残っている接続は、1 本目と同じ理由で通らないことがある。
kept, fresh = client(True), client(False)
connecting: dict[int, float] = {}  # 接続を始めて、まだつながっていない要求と、始めた時刻
connections: list[socket.socket] = []
breaks: list[float] = []  # 文の途中で切れた時刻
# AIAvatarKit は、文の終わりか、タグを除いて 50 文字を超えたときの最後の「、」で区切って音声にする（split_chars と option_split_threshold の
# 既定値）。同じ所まで渡せば、話し始めは遅れない。
SENTENCE_END = re.compile(r"[。！？!?\n]+")
LONG = 50
TAG = re.compile(r"\[(?:face|anim):[^\]]*\]")
OPEN_TAG = re.compile(r"\[[^\]]*\Z")
NUMBER = re.compile(r"[0-9０-９一二三四五六七八九十百千]")
unsaid = ("", "")  # 最後に途切れた返答で、渡した文と、渡さなかった書きかけの文
CONTINUE = b"cut off mid-stream"  # Claude Code が、途切れた返答の続きを頼む文の一部
CONTINUES = 3  # Claude Code は、続きを 3 回まで、間隔を空けずに頼み、次に切れると失敗にする


def watch(request: object):
    """要求が開く接続を、connecting と connections に書く httpx の trace。"""
    async def trace(event: str, info: dict) -> None:
        if event == "connection.connect_tcp.started":
            connecting[id(request)] = time.monotonic()
        elif event.startswith("connection.connect_tcp."):
            connecting.pop(id(request), None)
            if event.endswith(".complete"):
                connections[:] = [s for s in connections if s.fileno() >= 0] + [info["return_value"].get_extra_info("socket")]
    return trace


def is_broken() -> bool:
    """通らない接続があるか。どの要求がどの接続を使っているかは httpx から分からないので、開いている接続を全部見る。"""
    def silent(connection: socket.socket) -> bool:
        info = struct.unpack("=8B13I", connection.getsockopt(socket.IPPROTO_TCP, socket.TCP_INFO, 60))  # linux/tcp.h の tcp_info
        state, last_ack_recv_ms = info[0], info[20]
        return state == TCP_ESTABLISHED and last_ack_recv_ms > 1000 * SILENT_SEC
    return any(time.monotonic() - since > SILENT_SEC for since in connecting.values()) or any(silent(s) for s in connections if s.fileno() >= 0)


def bare(text: str) -> str:
    return TAG.sub("", text).strip()


def ready(text: str) -> int:
    """text のうち、Claude Code に渡す長さ。文の終わりまでにする。"""
    if end := SENTENCE_END.search(text):
        return end.end()
    if len(bare(text)) <= LONG:
        return 0
    opened = text.rfind("[")
    return opened if opened > 0 and "]" not in text[opened:] else len(text)


def already_said(body: bytes) -> str:
    """途切れた返答の続きを頼む要求なら、途切れる前に話した文。"""
    if CONTINUE not in body:
        return ""
    said = []
    messages = json.loads(body)["messages"]
    # 続きを待つ間に利用者が割り込むと、続きを頼む文と新しい発言が 1 つのメッセージになるので、最後の文だけを見る。
    asked = next(m["content"] for m in reversed(messages) if m["role"] == "user")
    if CONTINUE.decode() not in (asked if isinstance(asked, str) else asked[-1].get("text", "")):
        return ""
    for message in reversed(messages):
        content = message["content"] or ""
        text = content if isinstance(content, str) else "".join(block.get("text", "") for block in content)
        if message["role"] == "assistant":
            said.append(text)
        elif message["role"] == "user" and CONTINUE.decode() not in text:
            break  # この返答を頼んだ発言。続きを頼む要求でなければ、ここまでに assistant の文は無い。
    return bare("".join(reversed(said)))


def repeats(text: str, said: str) -> bool:
    """text が、said の中のどれかの文の始めからと同じか。"""
    return any(said[start:].lstrip().startswith(text) for start in (0, *(end.end() for end in SENTENCE_END.finditer(said))))


def alike(a: str, b: str) -> float:
    return difflib.SequenceMatcher(None, a, b, autojunk=False).ratio()


def rephrases(text: str, said: str) -> bool:
    """text が、said の中のどれかの文を、少しだけ変えて言い直した文か。

    「豆を焙煎して」を「種を焙煎して」に替えただけの文を、もう一度話すことがある（2027-01-01 に、本物の Claude で約 60 件中 1 件）。似ている
    だけで除くと、「朝の 7 時に登録したよ」のあとの「朝の 8 時に登録したよ」のような、話すべき文も消える。そこで、途切れる前に Claude が
    書きかけていた次の文（unsaid）を見る。text がその文の続きなら話すべき文で、書き出しが違えば言い直しである。書きかけが短くて
    分からないときは除かない。次の文から始めるようシステムプロンプトで指示しても、言い直しは減らず、「二文目からいくね」と話し、
    ふだんの返答の表情も変わった（40 件ずつの比較）。
    """
    before, next_sentence = unsaid
    if len(text) < 10 or len(next_sentence) < 3 or not before or not said.endswith(before) or alike(next_sentence, text[:len(next_sentence)]) >= 0.6:
        return False
    whole = SENTENCE_END.search(text)
    *ended, unfinished = SENTENCE_END.split(said)
    # 長い文の途中で切れたときは、最後まで届いた文を除くと、話していない残りも消える。
    for sentence in ended if whole else [*ended, unfinished]:
        sentence = sentence.strip()
        other = text[:whole.start()] if whole else text
        if not whole:
            sentence = sentence[:len(text)]  # 長い文は、途中までで比べる（events）。
        if (sentence[:4] == other[:4] and NUMBER.findall(sentence) == NUMBER.findall(other)
                and alike(sentence, other) >= 0.95):
            return True
    return False


async def events(response: httpx.Response, said: str = ""):
    """SSE のイベントを、そのまま流す。文の途中で応答が切れたら、そこで文の content block を閉じてから終える。

    Claude Code は、応答が切れたとき、終わった content block が 1 つも無ければ、要求を最初から送り直すので、同じ話を 2 回話す。1 つでもあれば、
    それを会話に残し、「途切れた所から続けて」と Claude に頼む（2.1.346 で確認した）。

    単語や表情のタグの途中で閉じると、Claude は「わあ、久[face:Joy]ってことだね」のように、続きをうまくつなげない（2027-01-01 に、本物の
    Claude で 4 件中 2 件）。文の終わりまでそろってから渡す。続きを、話し終えた文から始めることもあるので（同じく 7 件中 1 件）、続きの
    始めにある、said（途切れる前に話した文）と同じ文と、少しだけ変えて言い直した文は渡さない。
    """
    held = b""
    speaking = None  # まだ閉じていない、文の content block の index。Claude Code に文を渡すまでは None。
    waiting, last = "", {}  # まだ渡していない文と、それを含む最後のイベント
    repeated = ""  # 渡さなかった、話し終えた文
    spoken = ""  # 渡した文
    begun = ""  # 話し終えた文と同じだが、まだ文の終わりまで届いていない分

    def delta(text: str) -> bytes:
        event = {**last, "delta": {**last["delta"], "text": text}}
        return f"event: content_block_delta\ndata: {json.dumps(event, ensure_ascii=False)}\n\n".encode()

    broken = ""
    try:
        async for part in response.aiter_raw():
            # イベントの途中で切れると、そのあとに閉じるイベントを足せないので、1 つずつ、そろってから流す。
            *complete, held = (held + part).split(b"\n\n")
            for event in complete:
                data = json.loads(event.partition(b"data:")[2] or b"{}")
                if data.get("type") == "content_block_delta" and data["delta"].get("type") == "text_delta":
                    waiting, last = waiting + data["delta"]["text"], data
                    while end := ready(waiting):
                        text, waiting = waiting[:end], waiting[end:]
                        if said and not begun and not text.strip():
                            continue
                        # 長い文は途中で渡すので、前半だけで決めると、後半だけを話す。文の終わりまで同じか、違う所が出るまで待つ。
                        text, begun = begun + text, ""
                        if bare(text) and said and (repeats(bare(text), said) or rephrases(bare(text), said)):
                            repeated, begun = text, "" if SENTENCE_END.search(text) else text
                            if not begun:
                                logger.info("claude: the continuation repeated a sentence; skips it")
                            continue
                        said = repeated = ""
                        yield delta(text)
                        spoken += text
                        speaking = data["index"]
                    continue
                if data.get("type") == "content_block_stop" and repeated:
                    # 同じ文だけで終わった。空の文は、次の要求で Claude の API に断られるので、渡しておく。
                    waiting, repeated, begun = begun + waiting or repeated, "", ""
                if waiting and data.get("type") not in ("ping", "error"):
                    yield delta(waiting)
                    waiting = ""
                if data.get("type") == "content_block_stop":
                    speaking = None
                elif data.get("type") == "error" and speaking is not None:
                    broken = data["error"].get("type", "error")  # Claude の側の失敗も、切れたときと同じ扱いにする。
                    break
                elif data.get("type") == "error":
                    waiting = ""
                yield event + b"\n\n"
            if broken:
                break
    except httpx.TransportError as e:
        if speaking is None:
            raise
        broken = type(e).__name__
    if speaking is not None:
        global unsaid
        unsaid = (bare(spoken), OPEN_TAG.sub("", bare(waiting)))
        now = time.monotonic()
        breaks[:] = [at for at in breaks if now - at < 30] + [now]
        if len(breaks) > CONTINUES:
            # 閉じずに接続ごと切れば、Claude Code は間隔を空けて、この続きの要求だけを送り直す。普通に終えると、送り直しは 1 回だけで、次は
            # ストリーミングなしの要求に切り替え、relay がその返答を受け取れない。
            raise httpx.RemoteProtocolError("the response keeps breaking")
        logger.warning("claude: the response broke in the middle of the text (%s); Claude Code continues it", broken or "ended early")
        yield f"event: content_block_stop\ndata: {json.dumps({'type': 'content_block_stop', 'index': speaking})}\n\n".encode()
    elif waiting or repeated:
        # まだ何も渡していないので、上と同じく接続ごと切り、始めから送り直させる。
        raise httpx.RemoteProtocolError("the response ended early")
    elif held:
        yield held


class Stream(StreamingResponse):
    """途中で切れたら、終わりを知らせずに接続を切る。例外のままにすると、想定内の途切れでも、uvicorn がスタックトレースを出す。"""

    async def __call__(self, scope, receive, send) -> None:
        try:
            await super().__call__(scope, receive, send)
        except httpx.TransportError as e:
            logger.warning("claude: the response broke (%s); Claude Code sends the request again", e or type(e).__name__)


@router.api_route(PREFIX + "/{path:path}", methods=["GET", "HEAD", "POST"])
async def forward(request: Request):
    body = await request.body()
    whole = request.url.path.startswith(WHOLE + "/")
    url = httpx.URL(URL + request.url.path.removeprefix(WHOLE if whole else PREFIX), query=request.url.query.encode())
    # 圧縮されると、events が読めない。
    headers = [(k, v) for k, v in request.headers.raw if k not in OWN_HEADERS and k != b"accept-encoding"] + [(b"accept-encoding", b"identity")]

    async def send(connection: httpx.AsyncClient) -> httpx.Response:
        key = object()
        try:
            return await connection.send(connection.build_request(
                request.method, url, headers=headers, content=body, extensions={"trace": watch(key)}), stream=True)
        finally:
            connecting.pop(id(key), None)

    gone = asyncio.create_task(request.receive())  # 本文を読み終えたあとは、相手が切ったときに終わる
    sent: list[asyncio.Task[httpx.Response]] = []
    response = None
    sent_at = 0.0
    try:
        while not response and not gone.done():
            waited = time.monotonic() - sent_at
            if len(sent) < MAX_REQUESTS and (not sent or sent[-1].done() or waited >= (HEDGE_SEC if is_broken() else SLOW_HEDGE_SEC)):
                sent_at = time.monotonic()
                sent.append(asyncio.create_task(send(fresh if sent or is_broken() else kept)))
                if len(sent) > 1:
                    logger.warning("claude: sends the request again (%d)", len(sent))
            waiting = [task for task in sent if not task.done()]
            if not waiting:
                logger.warning("claude: every request failed (%r)", sent[-1].exception())
                return Response(status_code=502)  # Claude Code が、間隔を空けて送り直す。
            done, _ = await asyncio.wait([gone, *waiting], timeout=0.5 if len(sent) < MAX_REQUESTS else None,
                                         return_when=asyncio.FIRST_COMPLETED)
            response = next((task.result() for task in done if task is not gone and not task.exception()), None)
    finally:
        gone.cancel()
        for task in sent:
            if not task.done():
                task.cancel()
            elif not task.cancelled() and not task.exception() and task.result() is not response:
                await task.result().aclose()
    if not response:
        return Response(status_code=499)

    async def stream():
        try:
            async for part in events(response, already_said(body)) if not whole and response.headers.get("content-type", "").startswith("text/event-stream") else response.aiter_raw():
                yield part
        finally:
            await asyncio.shield(response.aclose())

    reply = Stream(stream(), response.status_code)
    reply.raw_headers = [(k.lower(), v) for k, v in response.headers.raw if k.lower() not in OWN_HEADERS]
    return reply
