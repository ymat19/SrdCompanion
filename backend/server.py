import asyncio
import itertools
import time
from contextlib import asynccontextmanager
import json
import logging
import os
import secrets
from pathlib import Path

import httpx
import numpy as np
import onnxruntime
import sherpa_onnx
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.adapter.stt.server import StreamSpeechRecognitionServer
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.llm.context_manager import SQLiteContextManager
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.stt import SpeechRecognizer
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.tts.openai import OpenAISpeechSynthesizer
from aiavatar.sts.tts.router import SpeechSynthesizerRouter
from aiavatar.sts.vad import SpeechDetectorDummy
from aiavatar.sts.vad.filters import AGCFilter
from aiavatar.sts.vad.filters.base import AudioFilter
from aiavatar.sts.vad.stream import SileroStreamSpeechDetector
from aiavatar.sts.vad.turn_end_gates import FillerOnlyTurnEndGate
from aiavatar.sts.vad.turn_end_gates.namo_turn import NamoTurnEndGate
from fastapi import FastAPI

from sentry_setup import init_sentry

ANIWAFFLE_URL = "https://jp.aniwaffle.com/v1"
VOICE_ID = "builtin_voice_062"  # Nagi。アプリが声を指定しないときの声。
# アプリの設定で選べる声（Aniwaffle の内蔵の声。オーナーの求めで、女性の声だけ）。アプリは、選んだ声の ID を
# /synthesize の style_info の "voice" に入れて送る。ここに無い ID は、VOICE_ID の声になる。
VOICE_IDS = [
    VOICE_ID,
    "builtin_voice_053",  # Poppy
    "builtin_voice_069",  # Shiho
    "builtin_voice_063",  # Indie
    "builtin_voice_065",  # Yukino
    "builtin_voice_066",  # Reika
    "builtin_voice_068",  # Kohana
    "builtin_voice_048",  # Ritsuka
    "builtin_voice_070",  # Chinatsu
    "builtin_voice_051",  # Maki
    "builtin_voice_067",  # Miharu
]
RELAY_URL = os.environ["RELAY_URL"]
DB_PATH = os.environ["DB_PATH"]
CHANNEL = "http"
# ChatdollKit の表情 [face:名前] から Aniwaffle の感情タグへ。Aniwaffle に「楽しい」に当たるタグが無いので Fun は載せない。
# 表に無い名前（Neutral や、これから足す表情）にはタグを付けない。parse_style は部分一致で探すので、
# 名前が前方一致する表情（Joy と JoyXxx など）を取り違えないよう、括弧まで含めて書く。
# VRM の標準のプリセットの分はここに置き、アバターに固有の表情の分は、キャラクター定義のそばの face_emotions.json に置く。
FACE_TO_EMOTION_TAG = {
    "[face:Joy]": "happy",
    "[face:Sorrow]": "sad",
    "[face:Angry]": "angry",
    **json.loads((Path(__file__).parent / "face_emotions.json").read_text()),
}

# Dockerfile が、ビルド時にここへモデルを置く。
SILERO_DIR = "/models/silero-vad"
NAMO_DIR = "/models/namo"
REAZONSPEECH_DIR = "/models/reazonspeech"

logger = logging.getLogger("server")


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

class ReazonSpeechRecognizer(SpeechRecognizer):
    # AIAvatarKit の認識のクラス（Azure、Google、OpenAI、AmiVoice）は、どれもクラウドの API を呼ぶ。
    # 利用者の声を LAN の外に出さないために、sherpa-onnx の ReazonSpeech を、同じ基底クラスに載せる。
    def __init__(self) -> None:
        super().__init__(language="ja")
        self.recognizer = sherpa_onnx.OfflineRecognizer.from_transducer(
            encoder=f"{REAZONSPEECH_DIR}/encoder-epoch-99-avg-1.int8.onnx",
            decoder=f"{REAZONSPEECH_DIR}/decoder-epoch-99-avg-1.onnx",
            joiner=f"{REAZONSPEECH_DIR}/joiner-epoch-99-avg-1.int8.onnx",
            tokens=f"{REAZONSPEECH_DIR}/tokens.txt",
            # sherpa-onnx の既定は 1。ホストは 2 コアで、2 にすると認識が約 2 割短くなった（docs/backend.md の「/ws/stt」）。
            num_threads=2,
        )

    def decode(self, data: bytes) -> str:
        stream = self.recognizer.create_stream()
        stream.accept_waveform(16000, np.frombuffer(data, dtype=np.int16).astype(np.float32) / 32768.0)
        self.recognizer.decode_stream(stream)
        return stream.result.text.strip()

    async def transcribe(self, data: bytes) -> str:
        # 認識は 1 回 0.1〜0.3 秒かかる。イベントループで動かすと、その間 /ws/stt の音声の受信が止まる。
        return await asyncio.to_thread(self.decode, data)


class ReceivedAudioMeter(AudioFilter):
    # 接続ごとに、受け取った音声の秒と、チャンクの数を数える。音声は変えない。
    # AIAvatarKit の検出器と AGCFilter の診断（get_diagnostics）は、受け取った音声の量を返さない。
    def __init__(self, sample_rate: int = 16000) -> None:
        self.sample_rate = sample_rate
        self.totals: dict[str, tuple[float, int]] = {}

    def process(self, samples: bytes, session_id: str) -> bytes:
        seconds, chunks = self.totals.get(session_id, (0.0, 0))
        self.totals[session_id] = (seconds + len(samples) / 2 / self.sample_rate, chunks + 1)
        return samples

    def reset_session(self, session_id: str) -> None:
        self.totals.pop(session_id, None)


def namo_session() -> onnxruntime.InferenceSession:
    # NamoTurnEndGate が自分で作るセッションは、intra_op_num_threads を指定しない。onnxruntime は、物理コアの数だけ
    # スレッドを作るので、2 コアを割り当てた LXC のホストでは 15 個になり、pthread_setaffinity_np の error を 14 行出力した。
    # 2 コアで 15 個にすると、判定が約 10 倍遅くなった（docs/backend.md の「/ws/stt」）。
    # スレッドの数だけを 2 にし、ほかの値は NamoTurnEndGate._build_session と同じにする。
    options = onnxruntime.SessionOptions()
    options.execution_mode = onnxruntime.ExecutionMode.ORT_SEQUENTIAL
    options.inter_op_num_threads = 1
    options.intra_op_num_threads = 2
    options.graph_optimization_level = onnxruntime.GraphOptimizationLevel.ORT_ENABLE_ALL
    # 既定の model_quant.onnx は、どの文にも同じ確率（0.44）を返し、常に「待つ」になる。
    return onnxruntime.InferenceSession(f"{NAMO_DIR}/model.onnx", sess_options=options)


checks = {"app_token": "ok", "aniwaffle": "checking", "sentry": init_sentry("api", propagate_to=[RELAY_URL])}
app_token = os.environ.get("APP_TOKEN")
if not app_token:
    # AIAvatarHttpServer は api_key が空だと認証を外すので、誰も知らない値で全て断る。
    checks["app_token"] = "APP_TOKEN is not set"
    app_token = secrets.token_urlsafe(32)

# AIAvatarKit の /synthesize の要求にも、合成のクラスにも、声の ID の欄が無い（声は合成のインスタンスごとに決まる）。
# 声ごとにインスタンスを作り、AIAvatarKit の SpeechSynthesizerRouter に、要求ごとに選ばせる。
tts = SpeechSynthesizerRouter(
    {
        voice: AniwaffleSpeechSynthesizer(
            openai_api_key=os.environ.get("ANIWAFFLE_API_KEY", ""),
            base_url=ANIWAFFLE_URL,
            speaker=voice,
            model="waffle:0.1-preview",
            audio_format="wav",
            style_mapper=FACE_TO_EMOTION_TAG,
        )
        for voice in VOICE_IDS
    },
    default=VOICE_ID,
)


@tts.route
def route_voice(text: str, style_info: dict = None, language: str = None) -> str | None:
    # Router は、登録していない名前を返すと例外にするので、一覧にある ID だけを返す。None なら default（VOICE_ID）になる。
    voice = (style_info or {}).get("voice")
    return voice if isinstance(voice, str) and voice in tts.synthesizers else None


llm = ChatGPTService(
    openai_api_key="unused",
    base_url=f"{RELAY_URL}/v1",
    model=os.environ["LLM_MODEL"],
    system_prompt=(Path(__file__).parent / "character.md").read_text(),
    # 渡さないと、aiavatar は 1 時間より古い履歴を LLM に渡さない（SQLiteContextManager の既定の context_timeout=3600）。
    # アプリを開き直しても前の話の続きができるよう、期限を外す。0 以下で期限の条件が付かなくなる。
    context_manager=SQLiteContextManager(db_path=DB_PATH, context_timeout=0),
)


@llm.edit_chat_completion_params
def pass_context_id(params: dict, context_id: str, user_id: str) -> None:
    # relay は、会話を Claude Code のセッション（context_id と同じ ID）に保存し、次の要求で resume する。
    # aiavatar は OpenAI 互換の要求に context_id を入れないので、OpenAI の metadata に入れて渡す。
    params["metadata"] = {"context_id": context_id}


sts = STSPipeline(
    vad=SpeechDetectorDummy(),
    stt=SpeechRecognizerDummy(),
    llm=llm,
    tts=tts,
    db_connection_str=DB_PATH,
    voice_recorder_enabled=False,
    # 録音しなくても、作るときに置き場のディレクトリを掘るので、書ける場所を指す。
    voice_recorder_dir="/data/recorded_voices",
    # ChatdollKit は文ごとに /synthesize を呼ぶので、/chat の側で同じ文を合成すると二重になる。
    skip_tts_channels=[CHANNEL],
)
aiavatar = AIAvatarHttpServer(sts=sts, api_key=app_token, channel=CHANNEL)


# 値は AIAvatarKit の既定か、組み込みアプリ（aiavatar/cli）の既定である。そこから外したものにだけ、理由を書く。
agc = AGCFilter()
meter = ReceivedAudioMeter()
vad = SileroStreamSpeechDetector(
    speech_recognizer=ReazonSpeechRecognizer(),
    # 渡さないと torch.hub が GitHub から取得し、リポジトリを信頼するかの入力を待って止まる。
    hub_cache_path=SILERO_DIR,
    segment_silence_threshold=0.05,
    use_vad_iterator=True,
    # 既定の 10 秒では、長い発話を話している途中で確定する。AIAvatarKit の文書の例の値にする。
    # 20 秒より長くすると、認識中のメモリがホストの 2GB に収まらなくなる（docs/backend.md の「/ws/stt」）。
    max_duration=20.0,
    # 組み込みアプリが入れる NearFieldAudioGate は、遠い声を弱める。ELF-MN1 のマイクは遠い声しか拾わないので入れない。
    # 録音の先頭に含める、声を検出する前の音声のチャンクの数。既定の 5（0.16 秒）では、ReazonSpeech が文の一部を落とした。
    # 32（1.02 秒）で、文字誤り率が半分以下になった（docs/backend.md の「録音の先頭に含める音声」）。
    preroll_buffer_count=32,
    # meter は、AGCFilter がゲインをかける前の、受け取ったままの音声を数える。
    audio_filters=[meter, agc],
    turn_end_gates=[
        FillerOnlyTurnEndGate(timeout=3.0),
        NamoTurnEndGate(
            language="ja",
            session=namo_session(),
            tokenizer_path=NAMO_DIR,
            timeout=1.0,
        ),
    ],
)


# 実機の音声を VAD が検出したかを、ログだけで判定するための数値。会話の文、session_id、要求元の IP は出さない。
# conn は、接続ごとにサーバーが付ける通し番号で、同じ接続の行を対応づける。
connection_numbers = itertools.count(1)
connections: dict[str, dict] = {}


def connection_of(session_id: str) -> dict:
    if session_id not in connections:
        connections[session_id] = {
            "conn": next(connection_numbers), "since": time.monotonic(), "voiced": 0, "recordings": 0, "turns": 0, "speech": 0.0,
        }
    return connections[session_id]


@vad.should_trigger_recording_started
def from_first_chunk(text: str | None, session) -> bool:
    # 既定は、声が 1.5 秒続くか、2 文字を認識してから on_recording_started を呼ぶ。
    # VAD が検出した時刻をログに出すので、録音を始めた最初のチャンクで呼ばせる。
    return True


@vad.on_recording_started
async def log_recording_started(session_id: str) -> None:
    connection = connection_of(session_id)
    connection["recordings"] += 1
    level = agc.get_diagnostics(session_id) or {}
    logger.info("recording: started conn=%d agc_rms=%sdB agc_gain=%sdB", connection["conn"],
                None if level.get("rms_db") is None else round(level["rms_db"], 1),
                None if level.get("gain_db") is None else round(level["gain_db"], 1))


@vad.on_voiced
async def count_voiced(session_id: str) -> None:
    connection_of(session_id)["voiced"] += 1


@vad.on_speech_detected
async def log_turn(data: bytes, text: str, metadata: dict, duration: float, session_id: str) -> None:
    # 会話の文は出さず、区切りの数値だけを残す。AGC の値は、確定した時点（無音の区間）の最後のチャンクのもの。
    # max_duration で確定した発話には、無音に達した時点が無く、秒の値が None になる。
    timing = (metadata or {}).get("vad_performance") or {}
    level = agc.get_diagnostics(session_id) or {}
    connection = connection_of(session_id)
    connection["turns"] += 1
    connection["speech"] += duration

    def rounded(value: float | None, digits: int) -> float | None:
        return None if value is None else round(value, digits)

    logger.info(
        "turn: conn=%d speech=%.2fs chars=%d silence=%ss stt=%ss gate=%ss held=%s agc_rms=%sdB agc_gain=%sdB",
        connection["conn"],
        duration,
        len(text or ""),
        rounded(timing.get("silence_threshold_time"), 3),
        rounded(timing.get("stt_after_threshold_time"), 3),
        rounded(timing.get("turn_end_gate_time"), 3),
        timing.get("turn_end_gate_held"),
        rounded(level.get("rms_db"), 1),
        rounded(level.get("gain_db"), 1),
    )


stt = StreamSpeechRecognitionServer(
    vad=vad,
    api_key=app_token,
    voice_recorder_enabled=False,
    # 録音しなくても、作るときに置き場のディレクトリを掘るので、書ける場所を指す。
    voice_recorder_dir="/data/recorded_voices",
)


@stt.on_connect
async def log_connected(request, session_data) -> None:
    logger.info("stt: connected conn=%d", connection_of(session_data.id)["conn"])


@stt.on_disconnect
async def log_disconnected(session_data) -> None:
    # voiced は、VAD が声と判定したチャンクの数に、チャンクの平均の秒を掛けた値。
    # received に対して voiced と recordings が 0 のままなら、音声は届いているが、VAD が検出していない。
    connection = connections.pop(session_data.id, None)
    if connection is None:
        return
    received, chunks = meter.totals.get(session_data.id, (0.0, 0))
    logger.info(
        "stt: disconnected conn=%d connected=%.1fs received=%.1fs voiced=%.1fs recordings=%d turns=%d turn_speech=%.1fs",
        connection["conn"],
        time.monotonic() - connection["since"],
        received,
        connection["voiced"] * received / chunks if chunks else 0.0,
        connection["recordings"],
        connection["turns"],
        connection["speech"],
    )


async def check_aniwaffle() -> None:
    try:
        async with httpx.AsyncClient(timeout=10) as client:
            r = await client.get(
                f"{ANIWAFFLE_URL}/voices",
                headers={"Authorization": f"Bearer {os.environ.get('ANIWAFFLE_API_KEY', '')}"},
            )
        if r.status_code != 200:
            checks["aniwaffle"] = f"GET /voices returned {r.status_code}"
        elif missing := [voice for voice in VOICE_IDS if voice not in r.text]:
            checks["aniwaffle"] = f"not in the voice list: {', '.join(missing)}"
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
    await stt.shutdown()


app = FastAPI(lifespan=lifespan)
app.include_router(aiavatar.get_api_router())
app.include_router(stt.get_websocket_router())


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
