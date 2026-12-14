import asyncio
from contextlib import asynccontextmanager
import json
import logging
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
# ChatdollKit の表情 [face:名前] から Aniwaffle の感情タグへ。Aniwaffle に「楽しい」に当たるタグが無いので Fun は載せない。
# 表に無い名前（Neutral や、これから足す表情）にはタグを付けない。parse_style は部分一致で探すので、
# 名前が前方一致する表情（Joy と JoyXxx など）を取り違えないよう、括弧まで含めて書く。
# VRM の標準のプリセットの分はここに置く。アバターに固有の表情の分は、アプリがその表情を作るのに読む設定
# （app/Assets/SrdCompanion/Avatars/IMERIS.json の faces）の emotion の欄から読む。名前を 2 か所に書くと、片方だけを
# 直したときに声色だけが付かなくなるので、表情を定義している所に持たせ、イメージには Dockerfile がそのファイルを入れる。
AVATAR_FACES = json.loads((Path(__file__).parent / "IMERIS.json").read_text())["faces"]
FACE_TO_EMOTION_TAG = {
    "[face:Joy]": "happy",
    "[face:Sorrow]": "sad",
    "[face:Angry]": "angry",
    **{f"[face:{face['name']}]": face["emotion"] for face in AVATAR_FACES if face.get("emotion")},
}
# character.md が Claude に教える表情の名前。Claude に渡す文面なので設定からは作らず、起動時に名前だけを比べる。
STANDARD_FACES = {"Joy", "Fun", "Angry", "Sorrow", "Neutral"}

logger = logging.getLogger("server")


def check_face_names(character: str) -> None:
    """character.md の「ほかの顔」の一覧と、アバターの設定の faces の名前がそろっていなければ、ログに出す。"""
    section = character.partition("ほかの顔:\n")[2].partition("\n\n")[0]
    listed = {line[4:].partition("（")[0] for line in section.splitlines() if line.startswith("  - ")}
    # 設定の faces には、標準のプリセットの中身を差し替えるもの（Angry）も入る。それは「ほかの顔」には書かない。
    defined = {face["name"] for face in AVATAR_FACES} - STANDARD_FACES
    if listed != defined:
        logger.error(
            "character.md の「ほかの顔」と IMERIS.json の faces の名前がそろっていない: character.md だけにある %s、IMERIS.json だけにある %s",
            sorted(listed - defined), sorted(defined - listed),
        )


class AniwaffleSpeechSynthesizer(OpenAISpeechSynthesizer):
    # Aniwaffle は speed と instructions を無視し、声色は input の中の感情タグで決まる。aiavatar の
    # OpenAISpeechSynthesizer は style_info を受けても使わないので、VoicevoxSpeechSynthesizer が parse_style で
    # 話者を替えるのと同じ形で、parse_style が返すタグで文を包む（Aniwaffle は閉じていないタグを 400 で断る）。
    async def generate(self, text: str, style_info: dict = None, language: str = None) -> bytes:
        tag = self.parse_style(style_info)
        if tag:
            text = f"<{tag}>{text}</{tag}>"
        # 会話の文は出さず、input の形だけを残す。文ごとに出るので、Sentry の LoggingIntegration の下限（INFO）より
        # 下の DEBUG にして、エラーが無ければ Sentry に何も残さない、を保つ（logging.json で server だけ DEBUG まで出す）。
        logger.debug("Aniwaffle input: %s", f"<{tag}>…</{tag}>" if tag else "untagged")
        return await super().generate(text, style_info, language)

checks = {"app_token": "ok", "aniwaffle": "checking", "sentry": init_sentry("api", propagate_to=[RELAY_URL])}
app_token = os.environ.get("APP_TOKEN")
if not app_token:
    # AIAvatarHttpServer は api_key が空だと認証を外すので、誰も知らない値で全て断る。
    checks["app_token"] = "APP_TOKEN is not set"
    app_token = secrets.token_urlsafe(32)

character = (Path(__file__).parent / "character.md").read_text()
check_face_names(character)

sts = STSPipeline(
    vad=SpeechDetectorDummy(),
    stt=SpeechRecognizerDummy(),
    llm=ChatGPTService(
        openai_api_key="unused",
        base_url=f"{RELAY_URL}/v1",
        model=os.environ["LLM_MODEL"],
        system_prompt=character,
        # 渡さないと、aiavatar は 1 時間より古い履歴を LLM に渡さない（SQLiteContextManager の既定の context_timeout=3600）。
        # アプリを開き直しても前の話の続きができるよう、期限を外す。0 以下で期限の条件が付かなくなる。
        context_manager=SQLiteContextManager(db_path=DB_PATH, context_timeout=0),
    ),
    tts=AniwaffleSpeechSynthesizer(
        openai_api_key=os.environ.get("ANIWAFFLE_API_KEY", ""),
        base_url=ANIWAFFLE_URL,
        speaker=VOICE_ID,
        model="waffle:0.1-preview",
        audio_format="wav",
        style_mapper=FACE_TO_EMOTION_TAG,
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
