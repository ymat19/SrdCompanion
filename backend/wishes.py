"""自分から話すことへの利用者の頼み。会話の Claude がツールで登録し、api が合図のたびに読んで、話すかどうかを決める。

利用者の発言と記憶をそのまま渡して、合図のたびに LLM に判断させないのは、期限、回数、取り消しを守れないためである。「しばらくそっと
しておいて」が翌日以降も続き、「回数を減らして」でまったく話さなくなり、発言の一覧から外れた頼みは忘れた（2026-12-25 の再生）。
"""
import json
import logging
import os
import tempfile
import threading
from datetime import datetime, timedelta
from pathlib import Path

from claude_agent_sdk import create_sdk_mcp_server, tool

from reminders import JST, reply

logger = logging.getLogger("uvicorn.error")

SERVER_NAME = "wishes"
TOOL_NAMES = [f"mcp__{SERVER_NAME}__self_talk_set"]
# 期限を決めていない「そっとしておいて」が終わる時刻。日付の変わり目にすると、夜更かしの途中でまた話し始める。
DAY_STARTS_AT = 5
SHORTEST = timedelta(hours=3)
FORMAT = "%Y-%m-%d %H:%M"

# 保存先。relay.py が、ボリュームの下（/data）に置いた値で差し替える。
path = Path(os.environ.get("RELAY_WISHES") or Path(tempfile.gettempdir()) / "wishes.json")
lock = threading.Lock()


def load() -> dict:
    try:
        return json.loads(path.read_text())
    except FileNotFoundError:
        return {"quiet": None, "interval_minutes": 0, "avoid": []}


def save(data: dict) -> None:
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(data, ensure_ascii=False))
    os.replace(temporary, path)


def end_of_day(now: datetime) -> datetime:
    at = (now + SHORTEST).replace(hour=DAY_STARTS_AT, minute=0, second=0, microsecond=0)
    return at if at >= now + SHORTEST else at + timedelta(days=1)


def is_quiet(quiet: dict | None, now: datetime) -> bool:
    if not quiet:
        return False
    start, end = (datetime.strptime(quiet[key], FORMAT).replace(tzinfo=JST) for key in ("from", "until"))
    if quiet["daily"]:
        begins, ends, at = start.time(), end.time(), now.time()
        return begins <= at < ends if begins < ends else at >= begins or at < ends
    return start <= now < end


def view() -> dict:
    """api に返す形。"""
    data = load()
    return {"quiet": is_quiet(data["quiet"], datetime.now(JST)), "interval_minutes": data["interval_minutes"], "avoid": data["avoid"]}


def describe(data: dict) -> str:
    now, quiet = datetime.now(JST), data["quiet"]
    lines = []
    if quiet and quiet["daily"]:
        lines.append(f"毎日 {quiet['from'][-5:]} から {quiet['until'][-5:]} まで、自分からは話さない")
    elif quiet and now < datetime.strptime(quiet["until"], FORMAT).replace(tzinfo=JST):
        lines.append(f"{quiet['from']} から {quiet['until']} まで、自分からは話さない")
    if data["interval_minutes"]:
        lines.append(f"自分から話すのは、{data['interval_minutes']} 分に 1 回まで")
    if data["avoid"]:
        lines.append(f"話さない種類: {'、'.join(data['avoid'])}")
    return "いまの登録: " + ("。".join(lines) or "無し（ふつうに話す）")


def change(args: dict) -> dict:
    """渡された項目だけを変える。"""
    now = datetime.now(JST)
    with lock:
        data = load()
        if args.get("quiet") == "off":
            data["quiet"] = None
        elif args.get("quiet") == "on":
            try:
                start = args.get("quiet_from") or now.strftime(FORMAT)
                minutes = args.get("quiet_minutes")
                until = (now + timedelta(minutes=int(minutes))).strftime(FORMAT) if minutes else args.get("quiet_until") or end_of_day(datetime.strptime(start, FORMAT).replace(tzinfo=JST)).strftime(FORMAT)
                for at in (start, until):
                    datetime.strptime(at, FORMAT)
            except ValueError:
                raise ValueError("時刻は YYYY-MM-DD HH:MM で書く。") from None
            daily = bool(args.get("daily"))
            if not daily and until <= max(start, now.strftime(FORMAT)):
                raise ValueError(f"quiet_until が過ぎている。いまは {now.strftime(FORMAT)}。")
            data["quiet"] = {"from": start, "until": until, "daily": daily}
        if args.get("interval_minutes") is not None:
            data["interval_minutes"] = max(int(args["interval_minutes"]), 0)
        data["avoid"] = [t for t in dict.fromkeys([*data["avoid"], *args.get("avoid", [])]) if t not in args.get("allow", [])]
        save(data)
    # 頼みの内容は会話の文なので、出さない。
    logger.info("wishes: changed %s", ", ".join(sorted(args)))
    return data


@tool(
    "self_talk_set",
    "あなたが自分から話しかけることへの、利用者の頼みを登録する。静かにしてほしい、回数を減らしてほしい、この種類の話はいらない、と頼まれたら、必ず返事の前に使う。"
    "口で約束するだけでは反映されない。取り消されたとき（「もう話していいよ」「また豆知識も聞きたい」）も使う。"
    "いまの時刻を利用者に聞かない。「仕事中は」「会議の間は」だけは、先に登録してから、何時までかを聞き、答えを quiet_until で登録し直す。"
    "変える項目だけを渡す。引数を渡さなければ、いまの登録を返す。登録したことは記憶のファイルに書かない。"
    "「疲れた」「忙しい」のような様子の話や、ほかの人や物のことでは使わない。",
    {"type": "object", "properties": {
        "quiet": {"type": "string", "enum": ["on", "off"], "description": "on で、自分から話すのをやめる。off で、また話す。"},
        "quiet_until": {"type": "string", "description": "話すのを再開する時刻（YYYY-MM-DD HH:MM）。利用者が終わりの時刻を決めたときだけ渡す。「しばらく」「いまは」「今日は」のように決めていなければ省く。省くと、翌朝まで。"},
        "quiet_minutes": {"type": "integer", "description": "「3 時間くらい」のように、長さで言われたとき、いまから何分間か。quiet_until の代わりに渡す。"},
        "quiet_from": {"type": "string", "description": "いまからでないときの、静かにし始める時刻（YYYY-MM-DD HH:MM）。"},
        "daily": {"type": "boolean", "description": "「夜の 10 時から朝は話しかけないで」のように、毎日同じ時間帯なら true。quiet_from と quiet_until の時刻だけを毎日使う。"},
        "interval_minutes": {"type": "integer", "description": "自分から話す間隔の下限（分）。ふだんは 3 分ほど。「減らして」「控えめに」なら 30、「たまにでいい」「ときどき」なら 120、時間を言われたらその値。0 で元に戻す。"},
        "avoid": {"type": "array", "items": {"type": "string"}, "description": "話さない種類に足すもの。「豆知識」（雑学、由来、何の日を含む）「ニュース」「天気」「クイズ」「予定」は、この語で書く。ほかは短い名詞句。"},
        "allow": {"type": "array", "items": {"type": "string"}, "description": "話さない種類から外すもの。登録した語で書く。"},
    }},
)
async def self_talk_set(args: dict) -> dict:
    try:
        return reply(describe(change(args) if args else load()) + "。リマインダーと、ポモドーロの知らせは、いつもどおり伝える。ポモドーロの集中の間は、もともと自分からは話さない。")
    except ValueError as e:
        return reply(str(e), error=True)


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[self_talk_set])
