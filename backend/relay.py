import asyncio
from contextlib import asynccontextmanager
import json
import logging
import os
import tempfile
import time
import uuid

from claude_agent_sdk import ClaudeAgentOptions, ClaudeSDKClient, ResultMessage, StreamEvent
from fastapi import FastAPI, HTTPException
from fastapi.responses import StreamingResponse
from pydantic import BaseModel

from sentry_setup import init_sentry

logger = logging.getLogger("uvicorn.error")
health = {"claude": "checking", "sentry": init_sentry("relay", propagate_to=[])}

# Claude Code はプロジェクトの CLAUDE.md や設定を cwd から拾うので、何もない場所で動かす。
workdir = tempfile.mkdtemp(prefix="relay-")


class ChatRequest(BaseModel):
    model: str
    messages: list[dict]
    stream: bool = False


def text_of(content) -> str:
    if isinstance(content, str):
        return content
    return "".join(part.get("text", "") for part in content if part.get("type") == "text")


def to_prompt(messages: list[dict]) -> tuple[str, str]:
    """OpenAI の messages を、Claude Code に渡すシステムプロンプトと 1 つのユーザー発言に直す。

    ClaudeSDKClient.query は過去の assistant の発言を受け取る引数を持たないので、それまでのやり取りは
    発言の中に書き起こして渡す。
    """
    system = "\n\n".join(text_of(m["content"]) for m in messages if m["role"] == "system")
    turns = [m for m in messages if m["role"] in ("user", "assistant")]
    if not turns or turns[-1]["role"] != "user":
        raise HTTPException(400, "the last message must be from the user")
    history = "\n".join(f"<{m['role']}>{text_of(m['content'])}</{m['role']}>" for m in turns[:-1])
    latest = text_of(turns[-1]["content"])
    if history:
        latest = f"<history>\n{history}\n</history>\n\n{latest}"
    return system, latest


async def connect(system: str, model: str) -> ClaudeSDKClient:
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
        extra_args={"no-session-persistence": None},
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


pool = Pool()


def chunk(completion_id: str, model: str, delta: dict, finish: str | None = None) -> str:
    body = {
        "id": completion_id,
        "object": "chat.completion.chunk",
        "created": int(time.time()),
        "model": model,
        "choices": [{"index": 0, "delta": delta, "finish_reason": finish}],
    }
    return f"data: {json.dumps(body, ensure_ascii=False)}\n\n"


async def answer(system: str, prompt: str, model: str):
    client = await pool.take(system, model)
    try:
        await client.query(prompt)
        async for message in client.receive_response():
            if isinstance(message, StreamEvent):
                event = message.event
                if event.get("type") == "content_block_delta" and event["delta"].get("type") == "text_delta":
                    yield event["delta"]["text"]
            elif isinstance(message, ResultMessage) and message.is_error:
                raise RuntimeError(f"Claude Code failed: {message.subtype} {message.result}")
    finally:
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
    completion_id = f"chatcmpl-{uuid.uuid4().hex}"

    async def stream():
        yield chunk(completion_id, request.model, {"role": "assistant"})
        async for text in answer(system, prompt, request.model):
            yield chunk(completion_id, request.model, {"content": text})
        yield chunk(completion_id, request.model, {}, "stop")
        yield "data: [DONE]\n\n"

    return StreamingResponse(stream(), media_type="text/event-stream")


@app.get("/health")
def get_health() -> dict:
    return health
