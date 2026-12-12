# 会話バックエンド。AIAvatarKit（https://github.com/uezo/aiavatarkit）の HTTP アダプターを組み立てるだけで、独自の処理は持たない。
# アプリ（ChatdollKit）の AIAvatarKitService が POST /chat（SSE）、AIAvatarKitSpeechSynthesizer が POST /synthesize（WAV）を呼ぶ。
# どちらも Authorization: Bearer <APP_TOKEN>。
# 会話履歴は AIAvatarKit 標準の SQLite（/data）。システムプロンプトの {faces} {animations} {outfits} はアプリが system_prompt_params で埋める。
import logging
import os
from pathlib import Path

import sentry_sdk
from sentry_sdk.integrations.logging import LoggingIntegration
from fastapi import FastAPI
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.vad import SpeechDetectorDummy
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.tts import create_instant_synthesizer
from aiavatar.sts.tts.converter import AudioConverter

# SENTRY_DSN があれば Bugsink に送る（FastAPI 連携は sentry-sdk が自動で有効にする）。
# AIAvatarKit は履歴（SQLite）の読み書きや会話の失敗を例外にせず logger.exception / logger.error で記録して続ける。
# sentry-sdk 3 は既定ではログをイベントにしないので、ERROR 以上をイベントとして送る（SDK 標準の LoggingIntegration）
sentry_sdk.init(integrations=[LoggingIntegration(event_level=logging.ERROR)])

DATA_DIR = Path(os.getenv("DATA_DIR", "/data"))
DB = str(DATA_DIR / "aiavatar.db")
TTS_SAMPLE_RATE = 48000

llm = ChatGPTService(
    openai_api_key=os.environ["LLM_API_KEY"],
    base_url=os.getenv("LLM_BASE_URL", "http://llm-gateway:8000/v1"),
    model=os.getenv("LLM_MODEL", "claude-haiku-4-5-20251001"),
    system_prompt=(Path(__file__).parent / "system_prompt.md").read_text(encoding="utf-8"),
    # 返答は文末（。？！ と改行。AIAvatarKit の既定の split_chars）だけで区切り、アプリはその1文ずつを /synthesize に送る。
    # 既定では文が 50 文字を超えると読点（、）でも区切るが、Waffle の囲みタグ <happy>…</happy> が2回の合成に分かれるので、
    # 読点では区切らない（区切りの文字数の閾値を返答の上限より大きくする）
    option_split_threshold=10_000,
    db_connection_str=DB,
)

# Aniwaffle の同期 TTS（POST /v1/tts、https://aniwaffle.com/docs/api-tts）。1文を受けて 48 kHz の PCM を返すので WAV にする
tts = create_instant_synthesizer(
    method="POST",
    url=os.getenv("ANIWAFFLE_BASE_URL", "https://aniwaffle.com") + "/v1/tts",
    headers={"Authorization": f"Bearer {os.environ['ANIWAFFLE_API_KEY']}"},
    json={
        "text": "{text}",
        "voice_id": os.getenv("WAFFLE_VOICE_ID", "builtin_voice_062"),
        "model": os.getenv("WAFFLE_MODEL", "waffle:0.1-flash-preview"),
        "output_format": f"pcm_{TTS_SAMPLE_RATE}",
        "realtime": True,
    },
    response_parser=AudioConverter(input_sample_rate=TTS_SAMPLE_RATE).pcm_to_wave,
    timeout=30,
)

sts = STSPipeline(
    vad=SpeechDetectorDummy(),
    stt=SpeechRecognizerDummy(),   # 音声認識は端末（SpeechAnalyzer）で行い、テキストだけが届く
    llm=llm,
    tts=tts,
    # /chat では合成しない。アプリが文ごとに /synthesize を呼ぶ（二重に合成すると Aniwaffle を2回課金する）
    skip_tts_channels=["http"],
    db_connection_str=DB,
    voice_recorder_enabled=False,
    voice_recorder_dir=str(DATA_DIR / "recorded_voices"),   # 無効でも作られるので書ける場所に
)

aiavatar_app = AIAvatarHttpServer(sts=sts, api_key=os.environ["APP_TOKEN"])

app = FastAPI()
app.include_router(aiavatar_app.get_api_router())


@app.get("/healthz")
async def healthz():
    return "ok"
