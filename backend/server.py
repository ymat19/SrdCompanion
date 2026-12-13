import asyncio
from contextlib import asynccontextmanager
from datetime import datetime, timezone
import json
import os
import secrets
from pathlib import Path
from typing import Annotated

import httpx
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.tts.openai import OpenAISpeechSynthesizer
from aiavatar.sts.vad import SpeechDetectorDummy
from fastapi import Depends, FastAPI, Request
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer
from pydantic import BaseModel, Field

ANIWAFFLE_URL = "https://jp.aniwaffle.com/v1"
VOICE_ID = "builtin_voice_062"  # Nagi
RELAY_URL = os.environ["RELAY_URL"]
DB_PATH = os.environ["DB_PATH"]
CHANNEL = "http"

checks = {"app_token": "ok", "aniwaffle": "checking"}
app_token = os.environ.get("APP_TOKEN")
if not app_token:
    # AIAvatarHttpServer は api_key が空だと認証を外すので、誰も知らない値で全て断る。
    checks["app_token"] = "APP_TOKEN is not set"
    app_token = secrets.token_urlsafe(32)

sts = STSPipeline(
    vad=SpeechDetectorDummy(),
    stt=SpeechRecognizerDummy(),
    llm=ChatGPTService(
        openai_api_key="unused",
        base_url=f"{RELAY_URL}/v1",
        model=os.environ["LLM_MODEL"],
        system_prompt=(Path(__file__).parent / "character.md").read_text(),
        db_connection_str=DB_PATH,
    ),
    tts=OpenAISpeechSynthesizer(
        openai_api_key=os.environ.get("ANIWAFFLE_API_KEY", ""),
        base_url=ANIWAFFLE_URL,
        speaker=VOICE_ID,
        model="waffle:0.1-preview",
        audio_format="wav",
    ),
    db_connection_str=DB_PATH,
    voice_recorder_enabled=False,
    # 録音しなくても、作るときに置き場のディレクトリを掘るので、書ける場所を指す。
    voice_recorder_dir="/data/recorded_voices",
    # ChatdollKit は文ごとに /synthesize を呼ぶので、/chat の側で同じ文を合成すると二重になる。
    skip_tts_channels=[CHANNEL],
)
aiavatar = AIAvatarHttpServer(sts=sts, api_key=app_token, channel=CHANNEL)


async def check_aniwaffle() -> None:
    try:
        async with httpx.AsyncClient(timeout=10) as client:
            r = await client.get(
                f"{ANIWAFFLE_URL}/voices",
                headers={"Authorization": f"Bearer {os.environ.get('ANIWAFFLE_API_KEY', '')}"},
            )
        if r.status_code != 200:
            checks["aniwaffle"] = f"GET /voices returned {r.status_code}"
        elif VOICE_ID not in r.text:
            checks["aniwaffle"] = f"{VOICE_ID} is not in the voice list"
        else:
            checks["aniwaffle"] = "ok"
    except httpx.HTTPError as e:
        checks["aniwaffle"] = f"failed: {e!r}"


@asynccontextmanager
async def lifespan(app: FastAPI):
    check = asyncio.create_task(check_aniwaffle())
    yield
    check.cancel()
    await sts.shutdown()


app = FastAPI(lifespan=lifespan)
app.include_router(aiavatar.get_api_router())


@app.get("/health")
async def health() -> dict:
    try:
        async with httpx.AsyncClient(timeout=3) as client:
            relay = (await client.get(f"{RELAY_URL}/health")).json()["claude"]
    except httpx.HTTPError as e:
        relay = f"unreachable: {e!r}"
    result = {**checks, "claude": relay}
    return {
        "status": "ok" if all(v == "ok" for v in result.values()) else "checking" if "checking" in result.values() else "error",
        "revision": os.environ.get("REVISION", "unknown"),
        **result,
    }


def require_app_token(credentials: HTTPAuthorizationCredentials | None = Depends(HTTPBearer(auto_error=False))) -> None:
    aiavatar.api_key_auth(credentials)


class DeviceLog(BaseModel):
    t: str = Field(max_length=64)
    event: str = Field(max_length=64)
    detail: str = Field(default="", max_length=4096)


@app.post("/log", status_code=204, dependencies=[Depends(require_app_token)])
async def device_log(request: Request, body: DeviceLog | Annotated[list[DeviceLog], Field(max_length=200)]) -> None:
    received = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
    for entry in body if isinstance(body, list) else [body]:
        line = {"received": received, "ip": request.client.host, **entry.model_dump()}
        print("device-log", json.dumps(line, ensure_ascii=False), flush=True)
