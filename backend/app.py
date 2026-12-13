# 会話バックエンド。AIAvatarKit（https://github.com/uezo/aiavatarkit）の HTTP アダプターを組み立てる。
# 独自の処理は2つだけ。最初の読点での区切り（ChatGPTService の継承）と、割り込まれた返答の注記（AIAvatarKit の InterruptionContext と同じ注記を、
# HTTP で届いた再生の報告から on_before_llm フックで付ける）。
# ほかに、Aniwaffle の呼び出しの時間をログに出す（httpx の event_hooks）ことと、/chat を受けた時点で Aniwaffle への接続を先に張ること。
# アプリ（ChatdollKit）の AIAvatarKitService が POST /chat（SSE）、AIAvatarKitSpeechSynthesizer が POST /synthesize（WAV）を呼ぶ。
# どちらも Authorization: Bearer <APP_TOKEN>。
# 会話履歴は AIAvatarKit 標準の SQLite（/data）。システムプロンプトの {faces} {animations} {outfits} はアプリが system_prompt_params で埋める。
import asyncio
import logging
import os
import re
import time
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
from aiavatar.sts.models import STSRequest
from aiavatar.sts.tts import create_instant_synthesizer
from aiavatar.sts.tts.converter import AudioConverter

# SENTRY_DSN があれば Bugsink に送る（FastAPI 連携は sentry-sdk が自動で有効にする）。
# AIAvatarKit は履歴（SQLite）の読み書きや会話の失敗を例外にせず logger.exception / logger.error で記録して続ける。
# sentry-sdk 3 は既定ではログをイベントにしないので、ERROR 以上をイベントとして送る（SDK 標準の LoggingIntegration）
sentry_sdk.init(integrations=[LoggingIntegration(event_level=logging.ERROR)])

DATA_DIR = Path(os.getenv("DATA_DIR", "/data"))
DB = str(DATA_DIR / "aiavatar.db")
TTS_SAMPLE_RATE = 48000

# 時間が空いても履歴を切らない（既定は 3600 秒より古い履歴を読まない。0 で無期限）。件数は既定の 100 件
context_manager = SQLiteContextManager(db_path=DB, context_timeout=0)

# 返答の最初の音声を早く出すため、最初の1文だけは読点（、）でも区切る（2つ目以降は文末だけ。読み上げの抑揚を崩さない）。
# AIAvatarKit の読点の区切り（option_split_chars / option_split_threshold）は返答のどこでも、囲みタグの中でも切るので、
# その判定のメソッドだけを差し替える。Waffle の囲みタグ <happy>…</happy> の中では切らない（Waffle は閉じていない囲みを拒む）。
# 差し替えるのは AIAvatarKit の非公開メソッド（0.9.2 の aiavatar/sts/llm/base.py:370 _replace_last_option_split_outside_markup。公開の差し替え口は無い）。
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
TTS_URL = os.getenv("ANIWAFFLE_BASE_URL", "https://aniwaffle.com") + "/v1/tts"
tts = create_instant_synthesizer(
    method="POST",
    url=TTS_URL,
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


# Aniwaffle の呼び出しごとに、応答のヘッダーが届くまでの時間（接続込み）と、接続を新しく張ったかを info で出す。
# 初音声の遅れの監視用（AIAvatarKit の TTS は時間を記録しない。debug でも合成する文しか出さない）。
# httpx 標準の event_hooks と trace 拡張だけを使う（https://www.python-httpx.org/advanced/event-hooks/、
# https://www.python-httpx.org/advanced/extensions/#trace）。AIAvatarKit の TTS は http_client を持ち、それに付ける
tts_log = logging.getLogger("srdc.tts")
tts_log.setLevel(logging.INFO)
if not tts_log.handlers:
    tts_log.addHandler(logging.StreamHandler())
    tts_log.propagate = False


class _TtsTrace:
    def __init__(self):
        self.started = time.monotonic()
        self.new_connection = False

    async def __call__(self, event: str, info: dict):
        if event == "connection.connect_tcp.started":
            self.new_connection = True


async def _on_tts_request(request):
    request.extensions["trace"] = _TtsTrace()


async def _on_tts_response(response):
    trace = response.request.extensions["trace"]
    kind = "tts" if response.request.method == "POST" else "warm-up"
    tts_log.info(
        f"aniwaffle {kind}: {response.status_code} headers in {time.monotonic() - trace.started:.2f}s "
        f"({'new connection' if trace.new_connection else 'reused connection'})"
    )


tts.http_client.event_hooks = {"request": [_on_tts_request], "response": [_on_tts_response]}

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

# 旧版が Aniwaffle の WebSocket を先に開いていたのと同じく、/chat を受けた時点（on_before_llm）で TTS の接続を先に張る。
# 会話の間隔は httpx の keepalive（5 秒）より長く、Aniwaffle 側がいつ接続を切るかにも左右されないよう、毎回張りに行く。
# 認証を付けない HEAD なので、合成も課金もされない。LLM の最初の文（1 秒以上かかる）を待つ間に済み、/synthesize がその接続を使う
_tts_warmups = set()


async def _warm_up_tts():
    try:
        await tts.http_client.head(TTS_URL)
    except Exception as e:
        # httpx のタイムアウトなどは str(e) が空になるので、型と repr で出す（失敗しても /chat の処理は止めない。別タスクで走る）
        tts_log.warning(f"aniwaffle warm-up failed: {type(e).__name__}: {e!r}")


@sts.on_before_llm
async def warm_up_tts(request: STSRequest):
    task = asyncio.create_task(_warm_up_tts())
    _tts_warmups.add(task)
    task.add_done_callback(_tts_warmups.discard)


aiavatar_app = AIAvatarHttpServer(sts=sts, api_key=os.environ["APP_TOKEN"])

app = FastAPI()
app.include_router(aiavatar_app.get_api_router())


# 割り込み: 利用者が返答を遮ったら、次の発話に「どこまで聞こえていたか」の注記を付けて LLM に渡す。履歴は書き換えない。
# AIAvatarKit の公式の仕組み InterruptionContext と同じ方式で、注記の文面もそこから写した
# （uezo/aiavatarkit 45b2ade の aiavatar/sts/interruption.py、Apache-2.0。0.9.2 の後に入り、PyPI の最新 0.9.2 にはまだ無い）。
# InterruptionContext はサーバー側の VAD（on_speech_started）と WebSocket の再生の報告で動き、HTTP アダプターには無い。
# このアプリは音声認識を端末で行い HTTP で話すので、アプリが再生の結果を /interrupted で報告し、次の発話の LLM の前（on_before_llm）に付ける。
# InterruptionContext が入った版に上げたら、文面はそこから import する。
# InterruptionContext の3つ目の注記（届いたが再生前に捨てられた音声、DEFAULT_DISCARDED_TEMPLATE）は移さない。
# アプリが報告するのは再生し終えた文だけで、それ以外は「聞いていない」と上の注記が LLM に伝えるので、同じことを2回書くことになる。
DEFAULT_SPOKEN_TEMPLATE = (
    "$When the user started speaking, assistant audio had played up to the point "
    "shown below. Use this to interpret what the user is referring to or correcting, "
    "and to judge whether they are adding to their own earlier message. Do not assume "
    "the user had already heard the rest of that response or any later reply in the "
    "conversation history.\n\n"
    "Assistant audio played so far (estimated):\n{spoken_text}\n\n"
    "Current user message:\n{request_text}"
)
DEFAULT_BEFORE_AUDIO_TEMPLATE = (
    "$The user spoke again before audio for the previous request began. "
    "Interpret the current message as a possible addition or correction "
    "to that request, whose answer had not played when they started speaking.\n\n"
    "Previous user request:\n{previous_request}\n\n"
    "Current user message:\n{request_text}"
)
# InterruptionContext と同じく、context ごとに2つを持つ（メモリ上。backend が再起動すると消える）
_reports: dict[str, str] = {}           # 前の発話への返答が遮られたときの「聞こえたところまで」（何も聞こえる前なら空）
_unanswered: dict[str, list[str]] = {}  # 音声が鳴る前に遮られ続けた依頼（生の発話）


class InterruptedRequest(BaseModel):
    context_id: str
    request_text: str  # 遮られた返答への、利用者の発話（/chat に送った text）
    spoken_text: str   # 遮られた返答のうち、読み上げ終えた文の text をつないだもの（何も話す前なら空）


@app.post("/interrupted")
async def interrupted(
    request: InterruptedRequest,
    credentials: HTTPAuthorizationCredentials = Depends(HTTPBearer(auto_error=False)),
):
    """利用者が返答を遮ったとき、アプリが呼ぶ。アプリはこの応答を待ってから次の /chat を送る"""
    aiavatar_app.api_key_auth(credentials)
    spoken_text = request.spoken_text.strip()
    if spoken_text:
        _unanswered.pop(request.context_id, None)   # 返答の一部が聞こえた: それまでの依頼には答えが届いた
    else:
        _unanswered[request.context_id] = _unanswered.get(request.context_id, []) + [request.request_text]
    _reports[request.context_id] = spoken_text
    return {}


@sts.on_before_llm
async def add_interruption_note(request: STSRequest):
    spoken_text = _reports.pop(request.context_id, None)
    if spoken_text is None:
        _unanswered.pop(request.context_id, None)   # 前の返答は遮られずに終わった
    elif spoken_text:
        request.text = DEFAULT_SPOKEN_TEMPLATE.format(spoken_text=spoken_text, request_text=request.text)
    else:
        # 何も聞こえる前に遮られた: 答えの届いていない依頼すべてへの追加や訂正として読ませる（InterruptionContext の _unanswered_requests と同じ）
        request.text = DEFAULT_BEFORE_AUDIO_TEMPLATE.format(
            previous_request="\n".join(_unanswered.get(request.context_id, [])), request_text=request.text,
        )


@app.get("/healthz")
async def healthz():
    return "ok"
