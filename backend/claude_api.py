"""Claude Code の要求を api.anthropic.com に送る。5 秒で応答が始まらなければ、元の要求を残したまま 2 本目を送り、先に始まった応答を返す。

要求か応答が回線で失われたのか、Claude の応答が遅いだけなのかは、待っている側から区別できない。Claude Code の期限（API_TIMEOUT_MS と
CLAUDE_STREAM_FIRST_BYTE_TIMEOUT_MS）は、元の要求を捨てて送り直すので、応答が毎回期限より遅いと返答できない。

同じ機能は Envoy（hedge_on_per_try_timeout）にあるが、使わない。別のコンテナかプロセスになり、それだけが止まるか固まると、Claude Code が
接続先を起動時にしか決めないので、会話の途中では直接の接続に切り替わらず、返答が止まり続けた。切り替える処理をここに書くと、Envoy を
使わないときと同じ量になる。PyPI には、応答を流しながら 2 本目を送る httpx 用のライブラリが見つからなかった。
"""
import asyncio
import logging
import socket

from fastapi import APIRouter, Request, Response
from fastapi.responses import StreamingResponse
import httpx

logger = logging.getLogger("uvicorn.error")
router = APIRouter()

URL = "https://api.anthropic.com"
PREFIX = "/claude"
# 接続先が api.anthropic.com でないと、Claude Code はツールの渡し方と、裏の要求のモデルを変える。送り先は api.anthropic.com なので、
# 直接つなぐときと同じ要求を送らせる。文書に無い変数なので、check_image.sh で効果を確認する。
ENV = {"ANTHROPIC_BASE_URL": f"http://127.0.0.1:8001{PREFIX}", "_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL": "1"}

HEDGE_SEC = 5
MAX_REQUESTS = 3  # 増やすと、Claude が遅い時間帯に使用量がその分増える
# 接続ごとのヘッダー（RFC 9110 の 7.6.1）と、httpx と uvicorn が付け直すもの。
OWN_HEADERS = {b"host", b"connection", b"keep-alive", b"transfer-encoding", b"content-length", b"date", b"server"}


def client(reuse: bool) -> httpx.AsyncClient:
    # 使っていない間に通らなくなった接続を、7 秒で捨てる。
    keepalive = [(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1), (socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, 5),
                 (socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, 1), (socket.IPPROTO_TCP, socket.TCP_KEEPCNT, 2),
                 (socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)]
    limits = httpx.Limits(max_keepalive_connections=20 if reuse else 0, keepalive_expiry=300)
    return httpx.AsyncClient(transport=httpx.AsyncHTTPTransport(limits=limits, socket_options=keepalive), timeout=None)


# 2 本目からは、必ず新しい接続を使う。残っている接続は、1 本目と同じ理由で通らないことがある。
kept, fresh = client(True), client(False)


@router.api_route(PREFIX + "/{path:path}", methods=["GET", "HEAD", "POST"])
async def forward(request: Request):
    body = await request.body()
    url = httpx.URL(URL + request.url.path.removeprefix(PREFIX), query=request.url.query.encode())
    headers = [(k, v) for k, v in request.headers.raw if k not in OWN_HEADERS]

    async def send(connection: httpx.AsyncClient) -> httpx.Response:
        return await connection.send(connection.build_request(request.method, url, headers=headers, content=body), stream=True)

    gone = asyncio.create_task(request.receive())  # 本文を読み終えたあとは、相手が切ったときに終わる
    sent: list[asyncio.Task[httpx.Response]] = []
    response = None
    try:
        while not response and not gone.done():
            if len(sent) < MAX_REQUESTS:
                sent.append(asyncio.create_task(send(fresh if sent else kept)))
                if len(sent) > 1:
                    logger.warning("claude: sends the request again (%d)", len(sent))
            waiting = [task for task in sent if not task.done()]
            if not waiting:
                logger.warning("claude: every request failed (%r)", sent[-1].exception())
                return Response(status_code=502)  # Claude Code が、間隔を空けて送り直す。
            done, _ = await asyncio.wait([gone, *waiting], timeout=HEDGE_SEC if len(sent) < MAX_REQUESTS else None,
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
            async for part in response.aiter_raw():
                yield part
        finally:
            await asyncio.shield(response.aclose())

    reply = StreamingResponse(stream(), response.status_code)
    reply.raw_headers = [(k.lower(), v) for k, v in response.headers.raw if k.lower() not in OWN_HEADERS]
    return reply
