import asyncio
from contextlib import asynccontextmanager
import json
import logging
import os
import tempfile
import time
import uuid

from claude_agent_sdk import ClaudeAgentOptions, ClaudeSDKClient, ResultMessage, StreamEvent, get_session_info
from fastapi import FastAPI, HTTPException
from fastapi.responses import StreamingResponse
from pydantic import BaseModel

from sentry_setup import init_sentry

logger = logging.getLogger("uvicorn.error")
health = {"claude": "checking", "sentry": init_sentry("relay", propagate_to=[])}

# Claude Code はプロジェクトの CLAUDE.md や設定を cwd から拾うので、何もない場所で動かす。
# 会話の transcript は CLAUDE_CONFIG_DIR の下に、cwd から決まる名前で保存されるので、resume できるよう、
# 再起動しても同じ場所（RELAY_WORKDIR）にする。
workdir = os.environ.get("RELAY_WORKDIR") or tempfile.mkdtemp(prefix="relay-")
os.makedirs(workdir, exist_ok=True)


class ChatRequest(BaseModel):
    model: str
    messages: list[dict]
    stream: bool = False
    # api（server.py）が、aiavatar の会話の context_id を {"context_id": ...} で入れる。
    metadata: dict | None = None


def text_of(content) -> str:
    if isinstance(content, str):
        return content
    return "".join(part.get("text", "") for part in content if part.get("type") == "text")


def to_prompt(messages: list[dict]) -> tuple[str, str]:
    """OpenAI の messages から、Claude Code に渡すシステムプロンプトと、最後のユーザー発言を取り出す。

    それまでのやり取りは渡さない。Claude Code のセッション（context_id と同じ ID）が持っている。
    """
    system = "\n\n".join(text_of(m["content"]) for m in messages if m["role"] == "system")
    turns = [m for m in messages if m["role"] in ("user", "assistant")]
    if not turns or turns[-1]["role"] != "user":
        raise HTTPException(400, "the last message must be from the user")
    return system, text_of(turns[-1]["content"])


def session_of(request: "ChatRequest") -> str | None:
    """要求の context_id を、Claude Code のセッション ID として返す。無いか UUID でなければ None。"""
    context_id = (request.metadata or {}).get("context_id")
    try:
        return str(uuid.UUID(context_id)) if context_id else None
    except ValueError:
        logger.warning("context_id is not a UUID; the conversation is not kept")
        return None


async def connect(system: str, model: str, session: str | None = None) -> ClaudeSDKClient:
    # session が無ければ保存しない。あれば、保存してあるセッションを resume し、無ければその ID で始める。
    if session is None:
        persistence = {"extra_args": {"no-session-persistence": None}}
    elif get_session_info(session, directory=workdir):
        persistence = {"resume": session}
    else:
        persistence = {"session_id": session}
    client = ClaudeSDKClient(ClaudeAgentOptions(
        system_prompt=system,
        model=model,
        tools=[],
        setting_sources=[],
        strict_mcp_config=True,
        thinking={"type": "disabled"},
        max_turns=1,
        include_partial_messages=True,
        verbatim_prompts=True,
        cwd=workdir,
        **persistence,
    ))
    await client.connect()
    return client


class Pool:
    """起動済みの Claude Code を 1 つ控えに置き、リクエストが来たら渡して次を起こしておく。

    Claude Code の 1 プロセスは会話を 1 本しか持てず、起動にも時間がかかる。
    リクエストごとに起こすと最初の 1 文が遅れ、1 本を再利用すると会話が混ざるので、
    使い捨てにして、起動を応答の外へ追い出す。
    """

    def __init__(self) -> None:
        self.key: tuple[str, str] | None = None
        self.spare: asyncio.Task[ClaudeSDKClient] | None = None

    def prepare(self, system: str, model: str) -> None:
        self.key = (system, model)
        self.spare = asyncio.create_task(connect(system, model))

    async def take(self, system: str, model: str) -> ClaudeSDKClient:
        if self.key == (system, model) and self.spare:
            spare = self.spare
        else:
            discard(self.spare)
            spare = asyncio.create_task(connect(system, model))
        self.prepare(system, model)
        return await spare


def discard(task: asyncio.Task[ClaudeSDKClient] | None) -> None:
    async def close() -> None:
        try:
            await (await task).disconnect()
        except Exception:
            logger.exception("failed to close a spare Claude Code")
    if task:
        asyncio.create_task(close())


class Conversations:
    """答え終えた Claude Code を、接続したまま 1 つ残し、同じ会話の次の要求で使う。

    resume は接続するときにしか指定できないので、Pool の控え（会話を決めずに起こしておく）は使えない。
    同じプロセスに続けて query すれば、Claude Code は同じセッションの続きとして答える。残すのは直近の 1 つだけにする
    （アプリの利用者は 1 人で、会話を並行して進めない）。ほかの会話の要求や、再起動のあとは、resume で接続する。
    """

    def __init__(self) -> None:
        self.kept: tuple[tuple[str, str, str], ClaudeSDKClient] | None = None

    async def take(self, session: str, system: str, model: str) -> ClaudeSDKClient:
        if self.kept and self.kept[0] == (session, system, model):
            client = self.kept[1]
            self.kept = None
            return client
        return await connect(system, model, session)

    def keep(self, session: str, system: str, model: str, client: ClaudeSDKClient) -> None:
        previous, self.kept = self.kept, ((session, system, model), client)
        if previous:
            close(previous[1])


def close(client: ClaudeSDKClient) -> None:
    async def run() -> None:
        try:
            await client.disconnect()
        except Exception:
            logger.exception("failed to close a kept Claude Code")
    asyncio.create_task(run())


pool = Pool()
conversations = Conversations()


def chunk(completion_id: str, model: str, delta: dict, finish: str | None = None) -> str:
    body = {
        "id": completion_id,
        "object": "chat.completion.chunk",
        "created": int(time.time()),
        "model": model,
        "choices": [{"index": 0, "delta": delta, "finish_reason": finish}],
    }
    return f"data: {json.dumps(body, ensure_ascii=False)}\n\n"


async def answer(system: str, prompt: str, model: str, session: str | None = None):
    client = await (conversations.take(session, system, model) if session else pool.take(system, model))
    completed = False
    try:
        await client.query(prompt)
        async for message in client.receive_response():
            if isinstance(message, StreamEvent):
                event = message.event
                if event.get("type") == "content_block_delta" and event["delta"].get("type") == "text_delta":
                    yield event["delta"]["text"]
            elif isinstance(message, ResultMessage) and message.is_error:
                raise RuntimeError(f"Claude Code failed: {message.subtype} {message.result}")
        completed = True
    finally:
        # 途中で切れた（アプリが取り消した、失敗した）プロセスは、続きの応答が残りうるので使い回さない。
        # 次の要求は、保存された transcript から resume する。
        if session and completed:
            conversations.keep(session, system, model, client)
        else:
            await asyncio.shield(client.disconnect())


async def check_claude() -> None:
    try:
        reply = "".join([t async for t in answer("", "OK とだけ答えて。", os.environ["RELAY_CHECK_MODEL"])])
        health["claude"] = "ok" if reply else "empty reply"
    except Exception as e:
        health["claude"] = f"failed: {e}"
        logger.exception("Claude check failed")


@asynccontextmanager
async def lifespan(app: FastAPI):
    check = asyncio.create_task(check_claude())
    yield
    check.cancel()


app = FastAPI(lifespan=lifespan)


@app.post("/v1/chat/completions")
async def chat_completions(request: ChatRequest):
    if not request.stream:
        raise HTTPException(400, "only stream=true is supported")
    system, prompt = to_prompt(request.messages)
    session = session_of(request)
    completion_id = f"chatcmpl-{uuid.uuid4().hex}"

    async def stream():
        yield chunk(completion_id, request.model, {"role": "assistant"})
        async for text in answer(system, prompt, request.model, session):
            yield chunk(completion_id, request.model, {"content": text})
        yield chunk(completion_id, request.model, {}, "stop")
        yield "data: [DONE]\n\n"

    return StreamingResponse(stream(), media_type="text/event-stream")


@app.get("/health")
def get_health() -> dict:
    return health
