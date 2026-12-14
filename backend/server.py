import asyncio
from contextlib import asynccontextmanager
import os
import secrets
from pathlib import Path

import httpx
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.llm.context_manager import SQLiteContextManager
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.tts.openai import OpenAISpeechSynthesizer
from aiavatar.sts.vad import SpeechDetectorDummy
from fastapi import FastAPI

from sentry_setup import init_sentry

ANIWAFFLE_URL = "https://jp.aniwaffle.com/v1"
VOICE_ID = "builtin_voice_062"  # Nagi
RELAY_URL = os.environ["RELAY_URL"]
DB_PATH = os.environ["DB_PATH"]
CHANNEL = "http"

checks = {"app_token": "ok", "aniwaffle": "checking", "sentry": init_sentry("api", propagate_to=[RELAY_URL])}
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
        # 渡さないと、aiavatar は 1 時間より古い履歴を LLM に渡さない（SQLiteContextManager の既定の context_timeout=3600）。
        # アプリを開き直しても前の話の続きができるよう、期限を外す。0 以下で期限の条件が付かなくなる。
        context_manager=SQLiteContextManager(db_path=DB_PATH, context_timeout=0),
    ),
    # 声は、どの表情でも同じ（VOICE_ID の声に、感情タグを付けない）。前は、表情に合わせて文を Aniwaffle の感情タグで
    # 包んでいたが、タグによって別の人の声に聞こえたので、オーナーの指示で外した。アプリは /synthesize に style_info
    # （[face:名前]）を送り続けるが、OpenAISpeechSynthesizer は style_info を使わない。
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
        "status": "ok" if all(v in ("ok", "disabled") for v in result.values()) else "checking" if "checking" in result.values() else "error",
        "revision": os.environ.get("REVISION", "unknown"),
        **result,
    }
