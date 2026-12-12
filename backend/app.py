# 会話バックエンド。AIAvatarKit（https://github.com/uezo/aiavatarkit）の HTTP アダプターを組み立てる。
# 独自の処理は AIAvatarKit のクラスを継承した2つだけ（最初の読点での区切りと、割り込まれた返答の履歴の切り詰め）。
# アプリ（ChatdollKit）の AIAvatarKitService が POST /chat（SSE）、AIAvatarKitSpeechSynthesizer が POST /synthesize（WAV）を呼ぶ。
# どちらも Authorization: Bearer <APP_TOKEN>。
# 会話履歴は AIAvatarKit 標準の SQLite（/data）。システムプロンプトの {faces} {animations} {outfits} はアプリが system_prompt_params で埋める。
import json
import logging
import os
import re
import sqlite3
from contextvars import ContextVar
from pathlib import Path

import sentry_sdk
from sentry_sdk.integrations.logging import LoggingIntegration
from fastapi import Depends, FastAPI
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer
from pydantic import BaseModel
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.vad import SpeechDetectorDummy
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.llm.context_manager import SQLiteContextManager
from aiavatar.sts.tts import create_instant_synthesizer
from aiavatar.sts.tts.converter import AudioConverter

# SENTRY_DSN があれば Bugsink に送る（FastAPI 連携は sentry-sdk が自動で有効にする）。
# AIAvatarKit は履歴（SQLite）の読み書きや会話の失敗を例外にせず logger.exception / logger.error で記録して続ける。
# sentry-sdk 3 は既定ではログをイベントにしないので、ERROR 以上をイベントとして送る（SDK 標準の LoggingIntegration）
sentry_sdk.init(integrations=[LoggingIntegration(event_level=logging.ERROR)])

DATA_DIR = Path(os.getenv("DATA_DIR", "/data"))
DB = str(DATA_DIR / "aiavatar.db")
TTS_SAMPLE_RATE = 48000

class CompanionContextManager(SQLiteContextManager):
    """AIAvatarKit 標準の SQLite の履歴に、割り込まれた返答を話したところまでに切る操作を足す"""

    def truncate_last_reply(self, context_id: str, reply_text: str, spoken_text: str) -> bool:
        conn = sqlite3.connect(self.db_path)
        try:
            with conn:
                row = conn.execute(
                    "SELECT id, serialized_data FROM chat_histories WHERE context_id = ? ORDER BY id DESC LIMIT 1",
                    (context_id,),
                ).fetchone()
                if not row:
                    return False
                data = json.loads(row[1])
                # アプリが受け取った返答と同じものだけを切る（返答の途中で接続が切れると AIAvatarKit はその往復を保存しない）
                if data.get("role") != "assistant" or data.get("content") != reply_text.strip():
                    return False
                # 何も話す前に遮られたときも、空の返答は LLM の API が拒むので印を残す
                data["content"] = spoken_text.strip() or "…"
                conn.execute(
                    "UPDATE chat_histories SET serialized_data = ? WHERE id = ?",
                    (json.dumps(data, ensure_ascii=True), row[0]),
                )
                return True
        finally:
            conn.close()


# 時間が空いても履歴を切らない（既定は 3600 秒より古い履歴を読まない。0 で無期限）。件数は既定の 100 件
context_manager = CompanionContextManager(db_path=DB, context_timeout=0)

# 返答の最初の音声を早く出すため、最初の1文だけは読点（、）でも区切る（2つ目以降は文末だけ。読み上げの抑揚を崩さない）。
# AIAvatarKit の読点の区切り（option_split_chars / option_split_threshold）は返答のどこでも、囲みタグの中でも切るので、
# その判定のメソッドだけを差し替える。Waffle の囲みタグ <happy>…</happy> の中では切らない（Waffle は閉じていない囲みを拒む）。
# 差し替えるのは AIAvatarKit の非公開メソッド（aiavatar/sts/llm/base.py の _replace_last_option_split_outside_markup。公開の差し替え口は無い）。
# 前提: chat_stream が区切りを | で表し、囲みが途中でなく閾値を超えたときに呼び、同じタスクの中で最後まで回す。
# AIAvatarKit は uv.lock で 0.9.2 に固定している。上げるときはこの前提を見直す。
FIRST_CLAUSE_MIN_CHARS = int(os.getenv("FIRST_CLAUSE_MIN_CHARS", "6"))   # 読点より前の言葉（タグを除く）がこの文字数以上のときだけ切る
_SPAN_TAG = re.compile(r"<(/?)[a-z][a-z:]*>")
_CLAUSE_TOKEN = re.compile(r"<(/?)[a-z][a-z:]*>|\[[^\]]*\]|[、，]")


def _words(text: str) -> str:
    """タグ（<happy> [laughing] [face:…]）を除いた言葉"""
    return _SPAN_TAG.sub("", re.sub(r"\[[^\]]*\]", "", text)).strip()


_first_sentence = ContextVar("first_sentence", default=False)


class CompanionLLM(ChatGPTService):
    async def chat_stream(self, *args, **kwargs):
        # 返答ごとのタスクの中で、最初の1文を出すまでだけ読点で切る
        _first_sentence.set(True)
        async for response in super().chat_stream(*args, **kwargs):
            if response.voice_text:   # 制御タグ（[face:…]）の前で切れた空の区切りは数えない
                _first_sentence.set(False)
            yield response

    def _replace_last_option_split_outside_markup(self, text: str) -> str:
        if not _first_sentence.get():
            return text
        # 区切り（|）の後ろの、まだ文末が来ていない部分だけを見る。前の区切りに言葉があれば、最初の1文はもう切れている
        prefix, sep, head = text.rpartition("|")
        if any(_words(part) for part in prefix.split("|")):
            return text
        depth = 0
        for m in _CLAUSE_TOKEN.finditer(head):
            token = m.group(0)
            if token.startswith("<"):
                depth = max(0, depth - 1) if m.group(1) else depth + 1
            elif token in "、，" and depth == 0:
                if len(_words(head[:m.start()])) >= FIRST_CLAUSE_MIN_CHARS:
                    return prefix + sep + head[:m.end()] + "|" + head[m.end():]
        return text


llm = CompanionLLM(
    openai_api_key=os.environ["LLM_API_KEY"],
    base_url=os.getenv("LLM_BASE_URL", "http://llm-gateway:8000/v1"),
    model=os.getenv("LLM_MODEL", "claude-haiku-4-5-20251001"),
    system_prompt=(Path(__file__).parent / "system_prompt.md").read_text(encoding="utf-8"),
    # 返答は文末（。？！ と改行。AIAvatarKit の既定の split_chars）で区切り、アプリはその1文ずつを /synthesize に送る。
    # 読点で切るかは CompanionLLM が決めるので、文字数の閾値では止めない
    option_split_threshold=0,
    context_manager=context_manager,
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


class InterruptedRequest(BaseModel):
    context_id: str
    reply_text: str    # /chat で受け取った返答の text をつないだもの
    spoken_text: str   # そのうち読み上げ終えた文の text をつないだもの


@app.post("/interrupted")
async def interrupted(
    request: InterruptedRequest,
    credentials: HTTPAuthorizationCredentials = Depends(HTTPBearer(auto_error=False)),
):
    """利用者が返答を遮ったとき、アプリが呼ぶ。履歴の返答を話したところまでに切り、次の返答が話していない内容を前提にしないようにする。
    アプリはこの応答を待ってから次の /chat を送る（先に次の返答が保存されると、最後の返答が一致せず切れない）"""
    aiavatar_app.api_key_auth(credentials)
    return {"truncated": context_manager.truncate_last_reply(request.context_id, request.reply_text, request.spoken_text)}


@app.get("/healthz")
async def healthz():
    return "ok"
