import asyncio
from collections.abc import AsyncGenerator
from contextlib import asynccontextmanager
from datetime import datetime, timedelta, timezone
import html
import json
import logging
import os
import random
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
from aiavatar.sts.tts.openai import OpenAISpeechSynthesizer
from aiavatar.sts.tts.router import SpeechSynthesizerRouter
from aiavatar.sts.vad import SpeechDetectorDummy
from fastapi import Depends, FastAPI, HTTPException
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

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
# アプリを開いたあと、アバターの表示が済んだ時点の合図で、" last=<前回の会話からの秒>" を付ける。長い合図と起動の合図は短い合図で
# 始まるので、1 つの正規表現で照合する。この 3 つには、合図を送る直前に画面のキャラがしていた行動を " act=<ACTIVITY_LINES の名前>" で付ける（行動の始めと終わりの動作の間は付けない）。ポモドーロのフェーズが替わったとき（Item 82）の合図 "$pomodoro_break"、
# "$pomodoro_long_break"、"$pomodoro_focus"、"$pomodoro_start" も同じ正規表現で照合する（人の状態は付かず、設定の値 focus、rest、cycles と、今日終えた集中の回数 done が付く）。
# リマインダーの時刻になったときの合図 "$reminder id=<登録の ID> due=<予定の時刻の epoch 秒> late=<遅れた秒>"（Item 85）と、人が戻ったときの
# 再通知の "$reminder id=<ID> due=<同じ回> repeat=1" も、同じ正規表現で照合する。人の状態は、$proactive と同じ present と absent で付き、いないときは away=1 が付く。
# 利用者がアバターの頭か体に触れたときの合図 "$touch_head"、"$touch_body"（Item 89）は、寝ていて起こしたときの woke=1、寝たままのときの asleep=1、
# ポモドーロの集中の間の focus=1 を付けて、同じ正規表現で照合する。
PROACTIVE_SIGNAL_PATTERN = re.compile(r"\$(?:proactive(_long|_startup)?|(pomodoro_(?:start|break|long_break|focus))|(reminder)|(touch_(?:head|body)))((?: [a-z]+=[a-z0-9_]+)*)")
# 人が来てからこの秒以内なら、「いま来たところ」として LLM に伝える。
ARRIVED_WITHIN_SECONDS = 60
# 返答の途中で利用者が割り込んだときに、要求の先頭に付ける注記（attach_interruption_context）。
HEARD_REPLY_NOTE = "（直前のあなたの返答は、利用者が「{heard}」まで聞いたところで遮った。それより後は、利用者は聞いていない。）\n"
# 自発的な発話の材料を取得するときの User-Agent。Wikimedia は、httpx の既定の User-Agent を 403 で断る。
FACTS_USER_AGENT = "companion-backend/1.0"
# 記念日が多い日に、プロンプトが長くなりすぎないようにする上限。
FACTS_MAX_CHARS = 6000
PROACTIVE_LONG_TEMPLATE = (Path(__file__).parent / "proactive_long.md").read_text().strip()
PROACTIVE_STARTUP_TEMPLATE = (Path(__file__).parent / "proactive_startup.md").read_text().strip()
# 自発的な発話は、返事が要らない内容で完結させる（オーナーの「私に何か問いかけるようなせりふをやめさせろ」。Item 79）。応答を求めてよいのは、
# 長い間放置されたときの合図（proactive_long.md）だけなので、それ以外の自発的な発話のプロンプトの末尾に付ける。
SELF_CONTAINED_RULE = "\n" + (Path(__file__).parent / "proactive_self_contained.md").read_text().strip()
# 自発的な発話で、キャラが自分の行動を作り話しないための指示（オーナーの「まるで実態とあってない嘘ばかりついてるんだが」。Item 79）。
# astrbot_proactive_reply の既定の TIME_GUIDE が、時刻について、渡した値だけを事実とし、推測と作り話を禁じるのに倣う。
TRUTH_TEMPLATE = "\n" + (Path(__file__).parent / "proactive_truth.md").read_text().strip()
# アプリの IMERIS.json の activities の id と、LLM に渡す説明。読書は姿勢ごとに id が分かれているので、read にまとめる。
ACTIVITY_LINES = {
    "stand": "部屋に立っていて、特に何もしていなかった",
    "work": "机に座って、ノートパソコンを使っていた",
    "drink": "缶のレモンサワーを飲んでいた",
    "phone": "座って、スマートフォンを見ていた",
    "sleep": "ベッドで寝ていた",
    "read": "本を読んでいた",
    "snack": "お菓子を食べていた",
    "game": "携帯ゲーム機で遊んでいた",
    "doze": "うとうとしていた",
}
# 報告（proactive.md）で話すことの候補。1 つのプロンプトに並べて LLM に選ばせると、していた行動があれば毎回それを、無ければリマインダーが
# 無いことと年末が近いことを選ぶ（2026-12-23 に 32 件を生成して確認）ので、話題と同じく random.choice で 1 つを選んで渡す。
# REPORT_MEMORY は、仕事、予定、返答のしかたへの希望を「選ばない」と列挙せず、選ぶ対象だけを書く。列挙すると、thinking を無効にしていても
# thinking block が 7 割の生成で出て、最初の文まで 0.9 秒が 2.3 秒になった（2026-12-25 に前後を同じ時間帯に生成して確認）。
REPORT_MEMORY = "利用者が興味を持っている技術や趣味を、これまでの会話か記憶から 1 つ選んで、その物事の好きなところ。"
REPORT_DOING = "あなたが、話しかける直前までしていたこと（下に書いてある）と、その感想。"
# していた行動の報告の始め方。同じ行動が続くと、LLM は毎回「さっきまで〜していたよ」で始め、「前と違う文で始める」「感想から始める」と
# 指示しても変えない（2026-12-23 に 80 件を生成して確認）。AvatarRoutine の抽選と同じく、直前と同じものを除いて random.choice で選ぶ。
DOING_OPENINGS = [
    "最初の文で、していたことを話し、次の文で感想を話す。",
    "最初の文では、していたことの良さや面白さについての感想だけを、「〜だよね」「〜だね」を使わずに言い切り、そのあとの文で、自分がそれをしていたと話す。",
    "最初に、いまの気分を短い一言で話し、そのあとの文で、その理由として、していたことを話す。",
]
REPORT_REMINDER = "利用者が登録した、これから来るリマインダー: {reminders}。このうち 1 つを、時刻と内容が分かるように話す。"
# していた行動を渡すのは、それを報告するときだけにする。何の日と天気にも渡すと、LLM が 2 つをつなげて「スマートフォンを見ていて知った」
# のような作り話をする（2026-12-23 に 32 件を生成して確認）。
NOT_DOING_LINE = "- 直前まで何をしていたかには、触れない。"
# ポモドーロの集中の間の行動は、IMERIS.json の pomodoro.focus の work に決まっている。
POMODORO_DOING_LINES = {
    "pomodoro_start": "- これからの集中の間、あなたは机に座って、ノートパソコンを使う。",
    "pomodoro_focus": "- これからの集中の間、あなたは机に座って、ノートパソコンを使う。",
    "pomodoro_break": "- いままでの集中の間、あなたは机に座って、ノートパソコンを使っていた。",
    "pomodoro_long_break": "- いままでの集中の間、あなたは机に座って、ノートパソコンを使っていた。",
}
# 短い間隔の自発的な発話の話題と、同じ話題をもう一度選ぶまでに空ける時間。astrbot_proactive_reply が、自発的に話すたびに、プロンプトの
# 一覧から random.choice で 1 件を選ぶのに倣い、合図ごとに独立に引く。どの話題も、利用者が最後に話してから 1 回までにする（上限は自前の
# 規則）。天気は、気象庁が予報を 5 時、11 時、17 時に発表するので、同じ予報を繰り返さないよう 6 時間空ける。何の日は、1 日の間
# 内容が変わらないので、同じ時間を空ける。proactive（報告）は上限が無く、ほかの話題が残っていないときも選ぶ。
TOPIC_INTERVALS = {
    "proactive_news": timedelta(0),
    "proactive_day": timedelta(hours=6),
    "proactive_weather": timedelta(hours=6),
}
TOPIC_TEMPLATES = {name: (Path(__file__).parent / f"{name}.md").read_text().strip() for name in ("proactive", *TOPIC_INTERVALS)}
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
    for name in ("pomodoro_start", "pomodoro_break", "pomodoro_long_break", "pomodoro_focus")
}
# 日本は夏時間が無いので、tzdata の無いイメージでも使える固定のオフセットにする。
JST = timezone(timedelta(hours=9))
# astrbot_proactive_reply の user_last_message_time_ago と unreplied_count に当たる値。メモリーだけに持ち、
# プロセスが終了して消えたら、最後に話した時刻の行は省く。上限は設けず、プロンプトに含めるだけにする。
last_user_request_at: datetime | None = None
unreplied_count = 0
# 話題（TOPIC_INTERVALS）を最後に選んだ時刻。
topic_used_at: dict[str, datetime] = {}
# DOING_OPENINGS のうち、最後に選んだもの。
last_doing_opening = ""


def describe_elapsed(delta: timedelta) -> str:
    seconds = max(int(delta.total_seconds()), 0)
    if seconds < 60:
        return f"約{seconds}秒"
    minutes = seconds // 60
    hours, rest = divmod(minutes, 60)
    if hours >= 24:
        return f"約{hours // 24}日{hours % 24}時間"
    return f"約{hours}時間{rest}分" if hours else f"約{minutes}分"


def presence_line(present: int | None, absent: int | None) -> str:
    # 人が来たばかりか、前からいるかと、来る前にいなかった時間を、LLM に伝える。値が無い（ELF-MN1 に接続していない）ときは省く。
    # オーナーの指示: 「いま来た」ときは、それに基づいた発話が望ましい。前からいるときは参考情報で、発話に反映しなくてもよい。
    if present is None:
        return ""
    before = f"その前の{describe_elapsed(timedelta(seconds=absent))}は、いなかった。" if absent is not None else ""
    if present < ARRIVED_WITHIN_SECONDS:
        return f"利用者は、いま ELF-MN1 の前に来たところ。{before}来たことを踏まえた一言にする（おかえりと迎えるなど）。"
    return f"（参考）利用者は、{describe_elapsed(timedelta(seconds=present))}前から ELF-MN1 の前にいる。{before}この情報は、話しかけの内容に反映しなくてもよい。"


def doing_line(arguments: str) -> str:
    # 行動を付けない古いアプリや、行動の途中でないとき（アプリが付けない）、表に無い行動のときは、空にする。
    found = re.search(r" act=([a-z0-9_]+)", arguments)
    doing = ACTIVITY_LINES.get(re.sub(r"^read_.*", "read", found.group(1))) if found else None
    return f"- あなたは、さっきまで、{doing}。話しかけるためにやめたので、過去のこととして話す。終えたかどうか、中断したこと、続きをいつするかには触れない。" if doing else ""


def truth_rule(line: str = NOT_DOING_LINE) -> str:
    return TRUTH_TEMPLATE.format(activity_line=line)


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


def startup_prompt(last: int | None, presence: str) -> str:
    now = datetime.now(JST)
    elapsed = f"前回の会話は {now - timedelta(seconds=last):%Y年%m月%d日 %H:%M} で、それから{describe_elapsed(timedelta(seconds=last))}が経っている。" if last is not None else "前回の会話の記録は無い。"
    return PROACTIVE_STARTUP_TEMPLATE.format(current_time=now.strftime("%Y年%m月%d日 %H:%M"), elapsed_line=elapsed, presence_line=presence) + truth_rule() + SELF_CONTAINED_RULE


async def day_facts(now: datetime) -> str:
    # Wikimedia の On this day の API（feed/v1/wikipedia/ja/onthisday）は、日本語の Wikipedia では空を返すので、日付の記事の節を読む。
    # 本文をテキストで返す prop=extracts は、1 月 1 日の記事でこの節を落とすので、HTML を取得してタグを除く。
    async with httpx.AsyncClient(timeout=5, headers={"User-Agent": FACTS_USER_AGENT}) as client:
        response = await client.get("https://ja.wikipedia.org/w/api.php", params={
            "action": "parse", "page": f"{now.month}月{now.day}日", "prop": "text", "disableeditsection": 1,
            "format": "json", "formatversion": 2,
        })
    response.raise_for_status()
    section = re.search(r'<h2 id="記念日・年中行事".*?</h2>(.*?)(?=<h2|\Z)', response.json()["parse"]["text"], re.S).group(1)
    section = re.sub(r"<style.*?</style>|<sup.*?</sup>|<[^>]+>", "", section, flags=re.S)
    return re.sub(r"\n\s*", "\n", html.unescape(section)).strip()[:FACTS_MAX_CHARS]


async def weather_facts(now: datetime) -> str:
    # 気象庁のホームページが全国の天気予報の表示に使う JSON。利用者の場所はバックエンドに設定せず、都市の一覧を渡して、会話と記憶から
    # LLM に選ばせる。文書化された Web API ではないので、内容が変わったら、呼び出し元が別の話題に切り替える。
    async with httpx.AsyncClient(timeout=5, headers={"User-Agent": FACTS_USER_AGENT}) as client:
        response = await client.get("https://www.jma.go.jp/bosai/forecast/data/forecast/010000.json")
    response.raise_for_status()
    today, tomorrow = now.date(), now.date() + timedelta(days=1)
    lines = []
    for city in response.json():
        weather, _, temperature = city["srf"]["timeSeries"]
        parts = [
            f"{'今日' if day == today else '明日'}は{text.replace('　', '')}"
            for at, text in zip(weather["timeDefines"], weather["areas"]["weathers"])
            if (day := datetime.fromisoformat(at).date()) in (today, tomorrow)
        ]
        # 0 時の値が最低気温、9 時の値が最高気温。今日の最低気温の欄には、最高気温と同じ値が入るので使わない。
        for at, value in zip(temperature["timeDefines"], temperature["areas"]["temps"]):
            time = datetime.fromisoformat(at)
            if time.date() == tomorrow or (time.date() == today and time.hour == 9):
                parts.append(f"{'今日' if time.date() == today else '明日'}の{'最高' if time.hour == 9 else '最低'}気温{value}度")
        lines.append(f"{city['name']}: {'、'.join(parts)}")
    return "\n".join(lines)


TOPIC_FACTS = {"proactive_day": day_facts, "proactive_weather": weather_facts}


def topic_available(name: str, now: datetime) -> bool:
    used = topic_used_at.get(name)
    if used is None:
        return True
    return last_user_request_at is not None and used < last_user_request_at and now - used >= TOPIC_INTERVALS[name]


async def proactive_prompt(long: bool, presence: str, doing: str) -> str:
    global last_doing_opening
    now = datetime.now(JST)
    values = {
        "current_time": now.strftime("%Y年%m月%d日 %H:%M"),
        "elapsed_line": f"利用者が最後に話してから、{describe_elapsed(now - last_user_request_at)}が経っている。" if last_user_request_at else "",
        "presence_line": presence,
    }
    if long:
        logger.info("proactive のプロンプト: proactive_long")
        return PROACTIVE_LONG_TEMPLATE.format(**values, unreplied=unreplied_count) + truth_rule()
    name = random.choice(["proactive", *(topic for topic in TOPIC_INTERVALS if topic_available(topic, now))])
    facts = ""
    if name in TOPIC_FACTS:
        try:
            facts = await TOPIC_FACTS[name](now)
        except Exception as e:
            # 外部のサービスの障害や内容の変更で、自発的な発話を失敗させない。
            logger.warning("proactive: %s の情報を取得できない: %r", name, e)
        if not facts:
            name = "proactive"
    if name in TOPIC_INTERVALS:
        topic_used_at[name] = now
    report = ""
    if name == "proactive":
        reminders = await coming_reminders(now)
        report = random.choice([REPORT_MEMORY, *([REPORT_DOING] if doing else []), *([REPORT_REMINDER.format(reminders=reminders)] if reminders else [])])
    # 割合を実機で確認するため、選んだプロンプトの名前だけを出す。会話の文は出さない。
    logger.info("proactive のプロンプト: %s", name)
    truth = truth_rule()
    if report == REPORT_DOING:
        truth = truth_rule(doing)
        last_doing_opening = random.choice([opening for opening in DOING_OPENINGS if opening != last_doing_opening])
        report += last_doing_opening
    return TOPIC_TEMPLATES[name].format(**values, facts=facts, report=report) + truth + SELF_CONTAINED_RULE


logger = logging.getLogger("server")


async def raise_on_4xx_5xx(response: httpx.Response) -> None:
    response.raise_for_status()


class AniwaffleSpeechSynthesizer(OpenAISpeechSynthesizer):
    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        # aiavatar 0.9.2 の OpenAISpeechSynthesizer.generate はステータスを見ずに本文を返し、/synthesize は Aniwaffle の
        # エラーの JSON を 200 audio/wav で返してしまう（SRDCOMPANION-APP-A）。generate を上書きすると aiavatar の非公開の
        # _build_request に頼ることになるので、httpx の Event Hooks の例（raise_on_4xx_5xx）で、合成用のクライアントだけを
        # 2xx 以外で例外にする。aiavatar の set_config("timeout") は http_client を作り直す実装で、作り直せばこのフックは
        # 消える（httpx 0.29.0 では作り直す前に AttributeError で止まる）。server.py は、それを呼ぶ admin のルーターを組み込んでいない。
        self.http_client.event_hooks["response"] = [raise_on_4xx_5xx]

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
            # 保存してから LLM に渡すので、同じ回を 2 回話さない。人が戻ったときの再通知（repeat=1）は、同じ回なので保存しない。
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
    return REMINDER_TEMPLATE.format(current_time=now.strftime("%Y年%m月%d日 %H:%M"), text=item["text"], timing_line=timing, presence_line=line) + SELF_CONTAINED_RULE


@sts.on_before_llm(channels=[CHANNEL])
async def replace_proactive_signal(request) -> None:
    # アプリの ProactiveSpeech が、利用者の発話が無い間に送る合図（Open-LLM-VTuber の ai-speak-signal と同じ方式）。
    # 通常の返答と同じ経路（タグ、文ごとの音声合成、割り込み）で話させるため、LLM に渡す直前に本文だけを置き換える。
    global last_user_request_at, unreplied_count
    text = (request.text or "").strip()
    if not text:
        return
    signal = PROACTIVE_SIGNAL_PATTERN.fullmatch(text)
    if signal and signal.group(3):
        # リマインダーの合図も、ポモドーロと同じく、利用者の発言にも自発的な発話の回数にも数えない。
        request.text = await reminder_prompt({k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", signal.group(5))})
        return
    if signal and signal.group(4):
        # 触れられた合図は利用者の操作なので、利用者の要求と同じく最後に話した時刻を更新し、返事をしていない回数を数え直す。
        params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", signal.group(5))}
        now = datetime.now(JST)
        last_user_request_at = now
        unreplied_count = 0
        request.text = TOUCH_TEMPLATE.format(
            current_time=now.strftime("%Y年%m月%d日 %H:%M"),
            part="頭" if signal.group(4) == "touch_head" else "体",
            state_line="".join(line for key, line in TOUCH_STATE_LINES if params.get(key)),
        )
        return
    if signal and signal.group(2):
        # ポモドーロの合図は、利用者の発言ではなく、利用者への自発的な発話の回数にも数えない。
        params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", signal.group(5))}
        done = params.get("done", 0)
        request.text = POMODORO_TEMPLATES[signal.group(2)].format(
            current_time=datetime.now(JST).strftime("%Y年%m月%d日 %H:%M"),
            focus=params.get("focus", 25),
            rest=params.get("rest", 5),
            cycles=params.get("cycles", 4),
            done_line=f"今日、集中を終えたのは、これで {done} 回目。回数に触れてもよい。" if done else "",
        ) + truth_rule(POMODORO_DOING_LINES[signal.group(2)]) + SELF_CONTAINED_RULE
        return
    if signal:
        params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", signal.group(5))}
        line = presence_line(params.get("present"), params.get("absent"))
        if signal.group(1) == "_startup":
            # 利用者が開いたアプリの最初の発話なので、返事をしていない回数には数えない。
            request.text = startup_prompt(params.get("last"), line)
            return
        unreplied_count += 1
        request.text = await proactive_prompt(bool(signal.group(1)), line, doing_line(signal.group(5)))
    else:
        # 合図以外は利用者の要求。合図の直後（merge_request_threshold の 3.0 秒以内）に利用者が話すと、前の要求の文と
        # つながって合図が残るので、除いて利用者の発話だけを渡す。
        if "$proactive" in text or "$pomodoro_" in text or "$reminder" in text or "$touch_" in text:
            request.text = PROACTIVE_SIGNAL_PATTERN.sub("", text).strip()
        attach_interruption_context(request)
        last_user_request_at = datetime.now(JST)
        unreplied_count = 0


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
    check = asyncio.create_task(check_aniwaffle())
    yield
    check.cancel()
    await sts.shutdown()


app = FastAPI(lifespan=lifespan)
app.include_router(aiavatar.get_api_router())


def require_app_token(credentials: HTTPAuthorizationCredentials = Depends(HTTPBearer(auto_error=False))) -> None:
    # AIAvatarKit の API と同じ app_token。
    if not credentials or credentials.scheme.lower() != "bearer" or not secrets.compare_digest(credentials.credentials, app_token):
        raise HTTPException(401, "Invalid API key")


async def from_relay(path: str) -> list[dict]:
    async with httpx.AsyncClient(timeout=5) as client:
        response = await client.get(f"{RELAY_URL}{path}")
    response.raise_for_status()
    return response.json()


@app.get("/reminders", dependencies=[Depends(require_app_token)])
async def get_reminders() -> list[dict]:
    # アプリが、時刻のチェックと、ローカル通知の予約のために取得する。
    return await from_relay("/reminders")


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
