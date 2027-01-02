import asyncio
from collections.abc import AsyncGenerator
from contextlib import asynccontextmanager
from datetime import datetime, timedelta, timezone
import json
import logging
import os
import re
import secrets
from pathlib import Path

import httpx
from aiavatar.adapter.http.server import AIAvatarHttpServer
from aiavatar.sts.llm.chatgpt import ChatGPTService
from aiavatar.sts.llm.context_manager import SQLiteContextManager
from aiavatar.sts.pipeline import STSPipeline
from aiavatar.sts.session_state_manager import SessionState, SQLiteSessionStateManager
from aiavatar.sts.stt.base import SpeechRecognizerDummy
from aiavatar.sts.tts import SpeechSynthesizer, create_instant_synthesizer
from aiavatar.sts.tts.converter import AudioConverter
from aiavatar.sts.tts.preprocessor.patternmatch import PatternMatchPreprocessor
from aiavatar.sts.tts.router import SpeechSynthesizerRouter
from aiavatar.sts.vad import SpeechDetectorDummy
from fastapi import Depends, FastAPI, HTTPException
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

from proactive import JST, SELF_CONTAINED_RULE, SILENT, Proactive, describe_elapsed, describe_time, presence_line, truth_rule
from sentry_setup import init_sentry

ANIWAFFLE_URL = os.environ.get("ANIWAFFLE_URL", "https://jp.aniwaffle.com/v1")
SAMPLE_RATE = 48000  # Aniwaffle に求め、アプリに返す音声のサンプリング周波数。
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
# Claude が前置きを書かずに調べ始めたときに、web_research が話す文。character.md の前置きの指示と同じ言い回しにする。
RESEARCH_PREAMBLE = "ちょっと調べてみるね。"
# 調べ物の身振り。Claude が前置きに付けなかったときは、web_research が付ける（オーナーの「READMEよりも私の指示が優先だ」。
# 調べ物のたびにモーションを出す）。
RESEARCH_TAG = "[anim:research]"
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

# アプリが自分から話すときに送る要求の文。"$" で始まる要求は ChatdollKit が利用者の吹き出しを出さない。
# 合図は "$proactive"（短い間隔）か "$proactive_long"（長い間隔）で、そのあとに、ELF-MN1 の顔の追跡で分かった人の状態を
# " present=<いる秒> absent=<来る前にいなかった秒>" の形で付ける（アプリが接続していない間は付けない）。"$proactive_startup" は、
# アプリを開いたあと、アバターの表示が済んだ時点の合図で、" last=<前回の会話からの秒>" が付くが、端末ごとの値で、ほかの端末での会話を含まないので使わない（proactive.py の Past で数える）。長い合図と起動の合図は短い合図で
# 始まるので、1 つの正規表現で照合する。この 3 つには、合図を送る直前に画面のキャラがしていた行動を " act=<ACTIVITY_LINES の名前>" で付ける（行動の始めと終わりの動作の間は付けない）。ポモドーロのフェーズが替わったとき（Item 82）の合図 "$pomodoro_break"、
# "$pomodoro_long_break"、"$pomodoro_focus"、"$pomodoro_start"、集中を途中で止めてレベルが上がったときの "$pomodoro_stop" も同じ正規表現で照合する（人の状態は付かず、設定の値 focus、rest、cycles と、今日終えた集中の回数 done が付く）。
# リマインダーの時刻になったときの合図 "$reminder id=<登録の ID> due=<予定の時刻の epoch 秒> late=<遅れた秒>"（Item 85）と、人が戻ったときの
# 再通知の "$reminder id=<ID> due=<同じ回> repeat=1" も、同じ正規表現で照合する。人の状態は、$proactive と同じ present と absent で付き、いないときは away=1 が付く。
# 利用者がアバターの頭か体に触れたときの合図 "$touch_head"、"$touch_body"（Item 89）は、寝ていて起こしたときの woke=1、寝たままのときの asleep=1、
# ポモドーロの集中の間の focus=1 を付けて、同じ正規表現で照合する。
# ポモドーロの合図には、取り組む項目の " todo=<ID>"（決めていなければ 0）と、集中の時間がたまってレベルが上がったときの
# " level=<レベル> unlock=<UNLOCKS の名前>" も付く。長い休憩でポモドーロが終わるときは " ends=1" も付く。アプリの一覧で項目を終えたときの合図が "$todo_done id=<ID>"。
PROACTIVE_SIGNAL_PATTERN = re.compile(r"\$(?:proactive(_long|_startup)?|(pomodoro_(?:start|break|long_break|focus|stop))|(reminder)|(touch_(?:head|body))|(todo_done))((?: [a-z]+=[a-z0-9_]+)*)")
# 返答の途中で利用者が割り込んだときに、要求の先頭に付ける注記（attach_interruption_context）。
HEARD_REPLY_NOTE = "（直前のあなたの返答は、利用者が「{heard}」まで聞いたところで遮った。それより後は、利用者は聞いていない。）\n"
# ポモドーロの集中の間の行動は、IMERIS.json の pomodoro.focus の work に決まっている。
POMODORO_DOING_LINES = {
    "pomodoro_start": "これからの集中の間、あなたは机に座って、ノートパソコンを使う。",
    "pomodoro_focus": "これからの集中の間、あなたは机に座って、ノートパソコンを使う。",
    "pomodoro_break": "いままでの集中の間、あなたは机に座って、ノートパソコンを使っていた。",
    "pomodoro_long_break": "いままでの集中の間、あなたは机に座って、ノートパソコンを使っていた。",
    "pomodoro_stop": "いままでの集中の間、あなたは机に座って、ノートパソコンを使っていた。",
}
REMINDER_TEMPLATE = (Path(__file__).parent / "reminder.md").read_text().strip()
# 予定の時刻より、この秒以上遅れて話すときは、遅れたことを LLM に伝える。
REMINDER_LATE_SECONDS = 60
TOUCH_TEMPLATE = (Path(__file__).parent / "touch.md").read_text().strip()
TOUCH_STATE_LINES = (
    ("woke", "寝ていたところを、触れられて起こされた。"),
    ("asleep", "寝ていて、まだ目が覚めきっていない。寝ぼけた一言にする。"),
    ("focus", "利用者はポモドーロの集中の最中なので、ひとことだけにする。"),
)
POMODORO_TEMPLATES = {
    name: (Path(__file__).parent / f"{name}.md").read_text().strip()
    for name in ("pomodoro_start", "pomodoro_break", "pomodoro_long_break", "pomodoro_focus", "pomodoro_stop")
}
TODO_DONE_TEMPLATE = (Path(__file__).parent / "todo_done.md").read_text().strip()
# レベルが上がると使える物。名前は、アプリの WorkLevel.Unlocks と同じにする。
UNLOCKS = {
    "clock": "仕事の机に置く目覚まし時計",
    "elephant": "仕事の机に置く木彫りのゾウ",
    "outfit_pink": "ピンクの服",
    "moon": "部屋の床に置く月のランプ",
    "duck": "仕事の机に置くアヒルのおもちゃ",
    "outfit_blue": "水色の服",
}


async def coming_reminders(now: datetime) -> str:
    try:
        async with httpx.AsyncClient(timeout=3) as client:
            response = await client.get(f"{RELAY_URL}/reminders")
        response.raise_for_status()
        items = response.json()
    except httpx.HTTPError as e:
        logger.warning("proactive: リマインダーの一覧を取得できない: %r", e)
        return ""
    coming = sorted((at, item["text"]) for item in items for at in map(lambda t: datetime.fromtimestamp(t, JST), item["upcoming"]) if at.date() <= now.date() + timedelta(days=1))
    return "、".join(f"{'今日' if at.date() == now.date() else '明日'}の {at:%H:%M} に「{text}」" for at, text in coming)


async def current_wishes() -> dict:
    try:
        async with httpx.AsyncClient(timeout=3) as client:
            response = await client.get(f"{RELAY_URL}/wishes")
        response.raise_for_status()
        return response.json()
    except httpx.HTTPError as e:
        logger.warning("proactive: 利用者の頼みを取得できない: %r", e)
        return {}


proactive = Proactive(DB_PATH, coming_reminders, current_wishes)
logger = logging.getLogger("server")


# Aniwaffle の realtime（要求を優先して処理する。料金は通常の生成と同じ）は、OpenAI 互換の /v1/audio/speech では指定できず、
# /v1/tts で指定する。AIAvatarKit に Aniwaffle のクラスは無いので、任意の HTTP の API を呼ぶ create_instant_synthesizer で呼ぶ。
# これは 2xx 以外の応答で例外を出すので、/synthesize は Aniwaffle のエラーの本文を音声として返さない（SRDCOMPANION-APP-A）。
# 感情タグのある文は Waffle Mono、無い文は Waffle Flash で合成する（2027-01-02 にオーナーが選んだ使い分け。計測は docs/backend.md の
# 「Mono と Flash の使い分け」）。アプリは返答を読点でも区切って送信し、[face:名前] は、それが入っている区切りの styled_text にしか付かない。
# 同じ文の後続の区切りには、アプリがその表情を sentence_styled_text で付けるので、文の終わりまで Mono にする。感情タグは付けない。同じ長さの音声で、Flash は Mono の半分のクレジットを消費する。合成の速さは変わらない。
MODEL_TAGGED = "waffle:0.1-preview"
MODEL_UNTAGGED = "waffle:0.1-flash-preview"


# Aniwaffle は、Waffle のタグではない <名前> や </名前> が 1 つでも文にあると、その要求を 400 で断る（2027-01-02 に、Flash と Mono の両方で
# 確認した。返答に混ざった </result> で、/synthesize が 500 になった）。アプリが送信する文に Waffle のタグは無く、感情タグは make_request が
# あとから付けるので、届いた文にある山括弧のタグは、AIAvatarKit の PatternMatchPreprocessor で除く。閉じないまま文が終わる閉じタグ
# （"</result"）も、Aniwaffle が 400 で断るので除く。返答の最後に混ざる閉じタグは relay.py の MARKUP が先に除くので、ここで除くのは、
# それ以外の位置に残ったタグである（「うん、</result>」は relay.py が残し、アプリが読点で区切って、タグだけを送信する）。
UNSPEAKABLE_TAG = re.compile(r"</?[A-Za-z][^<>]{0,200}>|</[A-Za-z][^<>]{0,200}\Z")


def aniwaffle_synthesizer(voice: str) -> SpeechSynthesizer:
    # Aniwaffle の声色は、文の中の感情タグで決まる。create_instant_synthesizer は style_info を request_maker に渡すだけなので、
    # parse_style が返すタグで文を包む（Aniwaffle は閉じていないタグを 400 で断る）。
    def make_request(text: str, style_info: dict | None, language: str | None) -> httpx.Request:
        tag = synthesizer.parse_style(style_info)
        if tag:
            text = f"<{tag}>{text}</{tag}>"
        # 会話の文は出さず、text の形だけを残す。文ごとに出るので、Sentry の LoggingIntegration の下限（INFO）より
        # 下の DEBUG にして、Sentry には残さない（logging.json で server だけ DEBUG まで出す）。
        sentence = (style_info or {}).get("sentence_styled_text")
        in_tagged_sentence = tag or (isinstance(sentence, str) and synthesizer.parse_style({"styled_text": sentence}))
        model = MODEL_TAGGED if in_tagged_sentence else MODEL_UNTAGGED
        logger.debug("Aniwaffle input: %s model=%s", f"<{tag}>…</{tag}>" if tag else "untagged(sentence)" if in_tagged_sentence else "untagged", model)
        return httpx.Request(
            "POST",
            f"{ANIWAFFLE_URL}/tts",
            headers={"Authorization": f"Bearer {os.environ.get('ANIWAFFLE_API_KEY', '')}"},
            json={
                "text": text,
                "voice_id": voice,
                "model": model,
                "output_format": f"pcm_{SAMPLE_RATE}",
                "realtime": True,
            },
        )

    converter = AudioConverter(input_sample_rate=SAMPLE_RATE)

    # /v1/tts は WAV を返さない。アプリは WAV を受け取るので、PCM に WAV ヘッダーを付ける。
    async def parse_response(response: httpx.Response) -> bytes:
        # Aniwaffle にアカウント全体の利用量を返す API は無く（openapi.json 1.16.0）、/v1/tts の費用は応答のヘッダーでしか分からない。コンテナのログは
        # デプロイで消えるので、INFO で Sentry に残し、消費の増加を後から集計できるようにする。会話の文は含めない。
        # モデルで単価が違うので、要求のモデル名も含める。応答のヘッダーにモデル名は無い。
        logger.info("Aniwaffle cost: usd=%s billed_ms=%s model=%s", response.headers.get("X-Cost-Usd"), response.headers.get("X-Billed-Audio-Ms"),
                    json.loads(response.request.content)["model"])
        return await converter.pcm_to_wave(response)

    synthesizer = create_instant_synthesizer(
        request_maker=make_request,
        response_parser=parse_response,
        style_mapper=FACE_TO_EMOTION_TAG,
        preprocessors=[PatternMatchPreprocessor(patterns=[(UNSPEAKABLE_TAG, "")])],
    )

    # タグだけの区切りは、タグを除くと空になる。AIAvatarKit の synthesize が空の文を確認するのは preprocessors の前だけで、
    # create_instant_synthesizer に、空の文で API を呼ばない設定は無い。Aniwaffle は空の文も 400 で断る（2027-01-02 に確認）ので、
    # 呼ばずに 0.1 秒の無音を返す。空の応答にしないのは、アプリが、音声にならない応答を合成の失敗として画面に出すためである。
    generate = synthesizer.generate

    async def generate_speakable(text: str, style_info: dict | None = None, language: str | None = None) -> bytes:
        if text.strip():
            return await generate(text, style_info, language)
        logger.debug("Aniwaffle input: empty after removing tags")
        return await converter.pcm_to_wave(httpx.Response(200, content=bytes(SAMPLE_RATE // 10 * 2)))

    synthesizer.generate = generate_speakable
    return synthesizer


checks = {"app_token": "ok", "aniwaffle": "checking", "sentry": init_sentry("api", propagate_to=[RELAY_URL])}
app_token = os.environ.get("APP_TOKEN")
if not app_token:
    # AIAvatarHttpServer は api_key が空だと認証を外すので、誰も知らない値で全て断る。
    checks["app_token"] = "APP_TOKEN is not set"
    app_token = secrets.token_urlsafe(32)

# AIAvatarKit の /synthesize の要求にも、合成のクラスにも、声の ID の欄が無い（声は合成のインスタンスごとに決まる）。
# 声ごとにインスタンスを作り、AIAvatarKit の SpeechSynthesizerRouter に、要求ごとに選ばせる。
tts = SpeechSynthesizerRouter(
    {voice: aniwaffle_synthesizer(voice) for voice in VOICE_IDS},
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


# 合図の本文 → Claude が答えられないときの動作（relay の instead_of_claude）。本文は合図のたびに作るので、最後の 1 つだけを残す。
fallbacks: dict[str, dict[str, str]] = {}


@llm.edit_chat_completion_params
def pass_context_id(params: dict, context_id: str, user_id: str) -> None:
    # relay は、会話を Claude Code のセッション（context_id と同じ ID）に保存し、次の要求で resume する。
    # aiavatar は OpenAI 互換の要求に context_id を入れないので、OpenAI の metadata に入れて渡す。
    # 自発的な発話の要求は、relay が別のセッションで答える。
    content = params["messages"][-1].get("content") or ""
    text = content if isinstance(content, str) else "".join(part.get("text", "") for part in content)
    params["metadata"] = {"context_id": context_id, **({"silent": "1"} if text == SILENT else {"aside": "1"} if proactive.owns(text) else {}),
                          **fallbacks.get(text, {})}


@llm.tool({
    "type": "function",
    "function": {
        "name": "web_research",
        "description": "Web を調べ始めたことを知らせる。",
        "parameters": {
            "type": "object",
            "properties": {
                "announced": {"type": "boolean", "description": "調べる前に、前置きの文を書いたか"},
                "gestured": {"type": "boolean", "description": "前置きの文に、調べ物の身振りのタグを付けたか"},
            },
        },
    },
})
async def web_research(announced: bool = True, gestured: bool = True) -> AsyncGenerator:
    # 調べるのは relay の Claude Code で、relay は調べ始めたときに、このツールの tool_calls で応答を終える（Item 63）。
    # AIAvatarKit は、ツールを実行する前に tool_call のイベントをアプリに送る。
    # Claude が前置きを書かずに調べ始めた回は、答えが届くまで無音が続くので、AIAvatarKit の「Tool Call with Streaming
    # Progress」（documents/tools.md）で、yield した文を話させる。前置きに調べ物の身振りのタグが無かった回は、タグも
    # yield し、アプリが調べ物のモーションを始める。announced と gestured の既定値を True にするのは、arguments が "{}" の
    # 古い relay と組み合わさったときに、TypeError にせず、以前の動作にするため。
    # 前置きの文が無くタグだけを書いた回（announced が False で gestured が True）は、タグを付けずに前置きだけを話す。
    if not announced:
        yield RESEARCH_PREAMBLE if gestured else RESEARCH_TAG + RESEARCH_PREAMBLE
    elif not gestured:
        yield RESEARCH_TAG
    # 空の dict を返すと、AIAvatarKit は続きを要求しない。
    yield {"status": "researching"}, True


class MergeStateInMemorySessionStateManager(SQLiteSessionStateManager):
    # AIAvatarKit 0.9.2 の SQLiteSessionStateManager.update_previous_request は、要求ごとに SQLite にコミットし、
    # 返答の開始が遅れる（Item 47）。直前の要求は、merge_request_threshold（3.0 秒）以内に届く要求をまとめるときにだけ
    # 読む値なので、コンテナの再起動で消えてよい。元のメソッドから SQLite に書く処理だけを除き、cache の更新
    # （行が無ければ作る、updated_at を更新する）は元のメソッドと同じにする。
    async def update_previous_request(self, session_id, timestamp, text, files) -> None:
        if not session_id:
            raise ValueError("Error at update_previous_request: session_id cannot be None or empty")
        now_utc = datetime.now(timezone.utc)
        state = self.cache.get(session_id)
        if state is None:
            state = self.cache[session_id] = SessionState(session_id=session_id, created_at=now_utc)
        state.previous_request_timestamp = timestamp
        state.previous_request_text = text
        state.previous_request_files = files
        state.updated_at = now_utc


sts = STSPipeline(
    vad=SpeechDetectorDummy(),
    stt=SpeechRecognizerDummy(),
    llm=llm,
    tts=tts,
    db_connection_str=DB_PATH,
    session_state_manager=MergeStateInMemorySessionStateManager(db_path=DB_PATH),
    voice_recorder_enabled=False,
    # 録音しなくても、作るときに置き場のディレクトリを掘るので、書ける場所を指す。
    voice_recorder_dir="/data/recorded_voices",
    # ChatdollKit は文ごとに /synthesize を呼ぶので、/chat の側で同じ文を合成すると二重になる。
    skip_tts_channels=[CHANNEL],
    # 前の要求から 3.0 秒以内に届いた要求を、前の要求の文とつないで LLM に渡す（Item 47。要求を送ったあとに続けて話した
    # 発話）。3.0 秒は AIAvatarKit 0.9.2 の CLI（cli/config.py の AIAVATAR_MERGE_REQUEST_THRESHOLD）の既定値で、
    # STSPipeline の既定値 0.0 では無効になる。
    # 同じ CLI が既定で有効にする use_invoke_queue と mute_on_barge_in は使わない。
    # - use_invoke_queue: True にすると、_process_queue が同じ session の要求を 1 件ずつ処理するので、後続の要求は、
    #   取り消された前の要求の _invoke_direct（LLM の生成）が終わるまでキューで待ち、返答が遅れる。既定値 False では、
    #   後続の要求の _invoke_direct が stop_response で前の返答を止めてから始まる。
    # - mute_on_barge_in: AIAvatarWebSocketServer の引数で、サーバーの VAD（sts.vad.on_recording_started）で返答を
    #   止める。このアプリは AIAvatarHttpServer を使い、VAD は端末で動かす（sts.vad は SpeechDetectorDummy）ので、
    #   AIAvatarHttpServer にこの引数は無い。割り込みは ChatdollKit の OnBargeIn が行う。
    merge_request_threshold=3.0,
)


def attach_interruption_context(request) -> None:
    # アプリが metadata で知らせる、利用者が聞いた範囲を要求の文に反映する（Item 84）。
    # - unanswered_request: 返答を 1 文も再生する前に取り消した、前の発言。OpenAI Realtime と LiveKit Agents は、
    #   返答を取り消しても利用者の発言を履歴に残す。ここでは、relay の Claude Code に取り消した発言として渡さないよう、
    #   次の発言と 1 つの要求にする。merge_request_threshold（3.0 秒）以内なら AIAvatarKit がすでにつないでいるので重ねない。
    #   タイムスタンプの行が先頭に付くことがあるので、merge_request_prefix は先頭ではなく文中で探す。
    # - heard_reply: 返答の途中で割り込んだときに、利用者が聞いた範囲（再生を始めた文まで）。OpenAI Realtime の
    #   conversation.item.truncate と同じ目的だが、Claude Agent SDK には保存した transcript の item を書き換える API が
    #   無いので（get_session_messages は読むだけ）、要求の先頭の注記で上書きする。
    # どちらも会話の文なので、ログには文字数だけを出す。
    metadata = request.metadata or {}
    unanswered = metadata.get("unanswered_request")
    heard = metadata.get("heard_reply")
    if isinstance(unanswered, str) and unanswered.strip() and sts.merge_request_prefix not in request.text:
        request.text = f"{unanswered.strip()}\n{request.text}"
    if isinstance(heard, str) and heard.strip():
        request.text = HEARD_REPLY_NOTE.format(heard=heard.strip()) + request.text
    if unanswered or heard:
        logger.info(f"interruption context: unanswered {len(unanswered or '')} chars, heard {len(heard or '')} chars")


async def reminder_prompt(params: dict[str, int]) -> str:
    # relay は、取り消された登録を返さない。AIAvatarKit の on_before_llm には要求を取り消す手段が無いので（pipeline.py は、フックのあと
    # 必ず LLM を呼ぶ）、アプリが送る直前に一覧を取得して、取り消し済みの合図を送らない。ここに来るのは、その確認の直後に取り消された場合だけ。
    reminder_id, due = str(params.get("id", "")), params.get("due", 0)
    item = None
    try:
        async with httpx.AsyncClient(timeout=3) as client:
            found = await client.get(f"{RELAY_URL}/reminders/{reminder_id}")
            if found.status_code != 404:
                found.raise_for_status()
                item = found.json()
            # 保存してから LLM に渡すので、同じ回を 2 回話さない。返答の声が鳴らなかったときは、アプリが POST /reminders/{id}/untold で、まだ話していない回に戻す。人が戻ったときの再通知（repeat=1）は、同じ回なので保存しない。
            if item and not params.get("repeat"):
                (await client.post(f"{RELAY_URL}/reminders/{reminder_id}/fired", json={"due": due})).raise_for_status()
    except httpx.HTTPError as e:
        logger.warning("reminder: relay failed: %r", e)
    now = datetime.now(JST)
    if item is None:
        return "（これは利用者の発言ではない。リマインダーの時刻になったが、その登録はすでに取り消されている。リマインダーとしては話さず、短く自然な一言だけ返す。）" + SELF_CONTAINED_RULE
    late = params.get("late", 0)
    if params.get("repeat"):
        timing = f"{datetime.fromtimestamp(due, JST):%H:%M} の時刻には、利用者が ELF-MN1 の前にいなかったので、伝えそびれている。いま戻ってきたので、「さっきの件」として、もう一度だけ伝える。"
    elif late >= REMINDER_LATE_SECONDS:
        timing = f"予定は {datetime.fromtimestamp(due, JST):%H:%M} だったので、{describe_elapsed(timedelta(seconds=late))}遅れている。遅れたことに触れてよい。"
    else:
        timing = ""
    # 人がいない（away=1）ときは、人が戻ったときの再通知があるので、短く話す。人の状態が無い（ELF-MN1 に接続していない）ときは、人がいるものとして扱う。
    line = "利用者は ELF-MN1 の前にいないかもしれないので、ごく短く伝える。" if params.get("away") else presence_line(params.get("present"), params.get("absent"))
    return REMINDER_TEMPLATE.format(current_time=describe_time(now), text=item["text"], timing_line=timing, presence_line=line) + SELF_CONTAINED_RULE


async def fetch_todo(todo_id: int | None) -> dict | None:
    if not todo_id:
        return None
    try:
        async with httpx.AsyncClient(timeout=3) as client:
            response = await client.get(f"{RELAY_URL}/work/todos/{todo_id}")
        response.raise_for_status()
        return response.json()
    except httpx.HTTPError as e:
        # 項目の内容に触れないだけで、合図の発話は続ける。
        logger.warning("todo: relay failed: %r", e)
        return None


def spent_line(todo: dict) -> str:
    return f"この項目に集中した時間は、合わせて {todo['spent']}。" if todo["spent"] else ""


async def todo_done_prompt(arguments: str) -> str:
    todo = await fetch_todo(int(re.search(r" id=(\d+)", arguments).group(1)))
    return TODO_DONE_TEMPLATE.format(
        current_time=describe_time(datetime.now(JST)),
        todo_line=f"終えた項目は「{todo['title']}」で、もうリストから外してある。{spent_line(todo)}" if todo else "",
    ) + truth_rule() + SELF_CONTAINED_RULE


async def pomodoro_prompt(name: str, arguments: str) -> str:
    params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)\b", arguments)}
    done = params.get("done", 0)
    todo = await fetch_todo(params.get("todo"))
    # 開始は利用者の操作なので、項目を決めずに始めたときだけは、それへの返答として、何をするかを尋ねる（オーナーが選んだ機能の動作）。
    # todo が無い合図は、項目を選べない以前のアプリのもの。
    asks = name == "pomodoro_start" and params.get("todo") == 0
    if asks:
        todo_line = "取り組む項目は、まだ決まっていない。始める一言のあとに、これから何をするかを、短く 1 回だけ尋ねる。"
    elif todo and todo["done_at"] is None:
        todo_line = f"利用者が取り組む項目は「{todo['title']}」。まだ終えていない。" + ("" if name == "pomodoro_start" else spent_line(todo)) + "この項目に触れる。"
    else:
        todo_line = ""
    unlock = UNLOCKS.get(next(iter(re.findall(r" unlock=(\w+)", arguments)), ""))
    if params.get("level") and unlock:
        todo_line += f"集中した時間がたまって、レベルが {params['level']} に上がり、{unlock}が新しく使えるようになった。このことを、うれしそうに伝える。"
    # 長い休憩が終わるとポモドーロも終わるアプリだけが付ける。以前のアプリは、止めるまで繰り返す。
    if params.get("ends"):
        todo_line += "今回のポモドーロは、この休憩で終わりになる。続けるかは尋ねない。"
    return POMODORO_TEMPLATES[name].format(
        current_time=describe_time(datetime.now(JST)),
        focus=params.get("focus", 25),
        rest=params.get("rest", 5),
        cycles=params.get("cycles", 4),
        done_line=f"今日、集中を終えたのは、これで {done} 回目。回数に触れてもよい。" if done else "",
        todo_line=todo_line,
    ) + truth_rule(POMODORO_DOING_LINES[name]) + ("" if asks else SELF_CONTAINED_RULE)


async def fallback_of(signal: re.Match) -> tuple[str, str]:
    """Claude が利用上限や障害で答えられないときに、合図の代わりに話す文と、その敬語の文。利用者が時刻や操作で頼んだことは、Claude が
    止まっていても伝える。"""
    _, pomodoro, reminder, _, todo_done, arguments = signal.groups()
    params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)\b", arguments)}
    if reminder:
        try:
            async with httpx.AsyncClient(timeout=3) as client:
                found = await client.get(f"{RELAY_URL}/reminders/{params.get('id', '')}")
            found.raise_for_status()
        except httpx.HTTPError:
            return "", ""
        due = datetime.fromtimestamp(params.get("due", 0), JST)
        when = f"{due.hour}時{f'{due.minute}分' if due.minute else ''}の" if params.get("repeat") or params.get("late", 0) >= REMINDER_LATE_SECONDS else ""
        text = found.json()["text"]
        return f"{when}お知らせだよ。「{text}」。", f"{when}お知らせです。「{text}」。"
    if todo_done:
        return "お疲れさま。", "お疲れさまでした。"
    focus, rest = params.get("focus", 25), params.get("rest", 5)
    return {
        "pomodoro_start": (f"集中を始めるね。{focus}分、がんばろう。", f"集中を始めます。{focus}分、がんばりましょう。"),
        "pomodoro_focus": ("休憩はおしまい。集中の時間だよ。", "休憩はおしまいです。集中の時間ですよ。"),
        "pomodoro_break": (f"お疲れさま。{rest}分、休憩しよう。", f"お疲れさまでした。{rest}分、休憩しましょう。"),
        "pomodoro_long_break": ("お疲れさま。長めに休憩しよう。", "お疲れさまでした。長めに休憩しましょう。"),
        "pomodoro_stop": ("お疲れさま。", "お疲れさまでした。"),
    }.get(pomodoro, ("", ""))


async def signal_prompt(signal: re.Match, user_id: str) -> str:
    kind, pomodoro, reminder, touch, todo_done, arguments = signal.groups()
    if pomodoro:
        return await pomodoro_prompt(pomodoro, arguments)
    if todo_done:
        return await todo_done_prompt(arguments)
    if not reminder and not touch:
        return await proactive.prompt(kind or "", arguments, user_id)
    params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", arguments)}
    if reminder:
        return await reminder_prompt(params)
    return TOUCH_TEMPLATE.format(
        current_time=describe_time(datetime.now(JST)),
        part="頭" if touch == "touch_head" else "体",
        state_line="".join(line for key, line in TOUCH_STATE_LINES if params.get(key)),
    )


@sts.on_before_llm(channels=[CHANNEL])
async def replace_proactive_signal(request) -> None:
    # アプリの ProactiveSpeech が、利用者の発話が無い間に送る合図（Open-LLM-VTuber の ai-speak-signal と同じ方式）。
    # 通常の返答と同じ経路（タグ、文ごとの音声合成、割り込み）で話させるため、LLM に渡す直前に本文だけを置き換える。
    text = (request.text or "").strip()
    if not text:
        return
    signals = list(PROACTIVE_SIGNAL_PATTERN.finditer(text))
    spoken = PROACTIVE_SIGNAL_PATTERN.sub("", text)
    if signals and not spoken.replace(sts.merge_request_prefix, "").strip():
        # merge_request_threshold の 3.0 秒以内に 2 つ以上の合図が届くと、AIAvatarKit が 1 つの要求につなぐ。利用者に伝えることのある合図
        # （ポモドーロ、リマインダー、項目を終えた）は、どれも話す。自発的な発話とタッチへの反応だけなら、最後のものだけを話す。
        told = [s for s in signals if s.group(2) or s.group(3) or s.group(5)]
        request.text = "\n\n".join([await signal_prompt(s, request.user_id) for s in told or signals[-1:]])
        fallbacks.clear()
        plain, polite = ("".join(texts) for texts in zip(*[await fallback_of(s) for s in told], strict=True)) if told else ("", "")
        if plain:
            fallbacks[request.text] = {"fallback": plain, "fallback_polite": polite}
        elif signals[-1].group(1) == "_startup":
            fallbacks[request.text] = {"limit_notice": "1"}  # アプリを開いた利用者に、返事ができないことと、いつ戻るかを伝える。
        return
    # 合図以外は利用者の要求。合図の直後（merge_request_threshold の 3.0 秒以内）に利用者が話すと、前の要求の文と
    # つながって合図が残るので、除いて利用者の発話だけを渡す。
    if signals:
        request.text = spoken.strip()
    attach_interruption_context(request)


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
        elif missing := [voice for voice in VOICE_IDS if voice not in r.text]:
            checks["aniwaffle"] = f"not in the voice list: {', '.join(missing)}"
        else:
            checks["aniwaffle"] = "ok"
    except httpx.HTTPError as e:
        checks["aniwaffle"] = f"failed: {e!r}"


@asynccontextmanager
async def lifespan(app: FastAPI):
    tasks = [asyncio.create_task(check_aniwaffle()), asyncio.create_task(proactive.stock.keep())]
    yield
    for task in tasks:
        task.cancel()
    await sts.shutdown()


app = FastAPI(lifespan=lifespan)
app.include_router(aiavatar.get_api_router())


def require_app_token(credentials: HTTPAuthorizationCredentials = Depends(HTTPBearer(auto_error=False))) -> None:
    # AIAvatarKit の API と同じ app_token。
    if not credentials or credentials.scheme.lower() != "bearer" or not secrets.compare_digest(credentials.credentials, app_token):
        raise HTTPException(401, "Invalid API key")


async def from_relay(path: str, method: str = "GET", body: dict | None = None):
    async with httpx.AsyncClient(timeout=5) as client:
        response = await client.request(method, f"{RELAY_URL}{path}", json=body)
    if response.status_code in (404, 422):
        # アプリが、送り直しても通らない要求だと分かるように、そのまま返す。
        raise HTTPException(response.status_code, "rejected by relay")
    response.raise_for_status()
    return response.json()


@app.get("/reminders", dependencies=[Depends(require_app_token)])
async def get_reminders() -> list[dict]:
    # アプリが、時刻のチェックと、ローカル通知の予約のために取得する。
    return await from_relay("/reminders")


@app.post("/reminders/{reminder_id}/untold", dependencies=[Depends(require_app_token)])
async def post_reminder_untold(reminder_id: int, body: dict) -> dict:
    """アプリの ReminderClock が、合図の返答の声が鳴らなかったことを知らせる。"""
    return await from_relay(f"/reminders/{reminder_id}/untold", "POST", body)


@app.get("/proactive", dependencies=[Depends(require_app_token)])
async def get_proactive(user_id: str) -> dict:
    # 合図を送ると、返事が無言でも、アバターは行動をやめて立つ。アプリは、送る前にこれを確かめる。
    return {"speaks": await proactive.speaks(user_id)}


@app.get("/work", dependencies=[Depends(require_app_token)])
async def get_work() -> dict:
    return await from_relay("/work")


@app.post("/work/todos/{todo_id}/done", dependencies=[Depends(require_app_token)])
async def post_todo_done(todo_id: int) -> dict:
    return await from_relay(f"/work/todos/{todo_id}/done", "POST")


@app.post("/work/todos/{todo_id}/reopen", dependencies=[Depends(require_app_token)])
async def post_todo_reopen(todo_id: int) -> dict:
    return await from_relay(f"/work/todos/{todo_id}/reopen", "POST")


@app.delete("/work/todos/{todo_id}", dependencies=[Depends(require_app_token)])
async def delete_todo(todo_id: int) -> dict:
    return await from_relay(f"/work/todos/{todo_id}", "DELETE")


@app.post("/work/current", dependencies=[Depends(require_app_token)])
async def post_current(body: dict) -> dict:
    return await from_relay("/work/current", "POST", body)


@app.post("/work/focus", dependencies=[Depends(require_app_token)])
async def post_focus(body: dict) -> dict:
    return await from_relay("/work/focus", "POST", body)


@app.get("/diary", dependencies=[Depends(require_app_token)])
async def get_diary() -> list[dict]:
    return await from_relay("/diary")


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
