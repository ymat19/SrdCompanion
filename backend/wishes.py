"""自分から話すことへの利用者の頼み。会話の Claude がツールで登録し、api が合図のたびに読んで、話すかどうかを決める。

利用者の発言と記憶をそのまま渡して、合図のたびに LLM に判断させないのは、期限、回数、取り消しを守れないためである。「しばらくそっと
しておいて」が翌日以降も続き、「回数を減らして」でまったく話さなくなり、発言の一覧から外れた頼みは忘れた（2026-12-25 の再生）。
"""
import json
import logging
import os
import re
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
# 「減らして」は 1 時間、「たまに」は 3 時間に 1 回とする（ツールの説明に書いた 60 と 180）。頻度を段階で選べる Nomi で、よく話すほうの
# 2 段階が、約 1 時間と約 3 時間である。残りの 2 段階（1 日と 4 日）では、机の上のアバターが自分から話さないのと変わらない。
# 種類ごとの「少なめ」で、その種類を次に選ぶまで空ける時間。ふだん、天気は 6 時間、予定は 12 時間空けている（proactive.py）ので、
# それより長くする。
LESS_HOURS = {"豆知識": 3, "ニュース": 3, "天気": 24, "予定": 24}
FORMAT, TIME_FORMAT = "%Y-%m-%d %H:%M", "%H:%M"
# 登録の間の無音を埋める、relay が話す一言。「先に『わかった』と話してから使う」と Claude に指示すると、関係の無い返事の動作まで変わり、
# 話し始めが 3 秒を超える回が増えた（2026-12-25 の計測）。
ACCEPTED, ACCEPTED_POLITELY = "[anim:nod]わかった。", "[anim:nod]わかりました。"
# avoid のうち、アプリを開いた直後のあいさつを表す語。
GREETING = "あいさつ"

# 保存先。relay.py が、ボリュームの下（/data）に置いた値で差し替える。
path = Path(os.environ.get("RELAY_WISHES") or Path(tempfile.gettempdir()) / "wishes.json")
lock = threading.Lock()


def load() -> dict:
    # periods は一度きりの期間、daily は毎日の時間帯。1 つにまとめると、「今日は静かにして」が「毎晩 11 時から」を消す。
    # talk_until は、毎日の時間帯の途中で「いまは話していい」と言われたときの、その回の終わり。
    empty = {"periods": [], "daily": [], "talk_until": None, "interval_minutes": 0, "avoid": [], "less": []}
    try:
        return {**empty, **json.loads(path.read_text())}
    except FileNotFoundError:
        return empty


def save(data: dict) -> None:
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(data, ensure_ascii=False))
    os.replace(temporary, path)


def end_of_day(now: datetime) -> datetime:
    """now に静かにし始めた日が終わって、朝になる時刻。"""
    at = (now + SHORTEST).replace(hour=DAY_STARTS_AT, minute=0, second=0, microsecond=0)
    return at if at >= now + SHORTEST else at + timedelta(days=1)


def in_window(window: dict, at: str) -> bool:
    """at（HH:MM）が、毎日の時間帯に入るか。"""
    if window["from"] < window["until"]:
        return window["from"] <= at < window["until"]
    return at >= window["from"] or at < window["until"]


def active(data: dict, now: datetime) -> list[dict]:
    """いま静かにする理由になっている、期間と時間帯。"""
    at = now.strftime(FORMAT)
    windows = [] if (data["talk_until"] or "") > at else [w for w in data["daily"] if in_window(w, now.strftime(TIME_FORMAT))]
    return [p for p in data["periods"] if p["from"] <= at < p["until"]] + windows


def view() -> dict:
    """api に返す形。"""
    data = load()
    quiet = active(data, datetime.now(JST))
    return {
        "quiet": bool(quiet),
        "greeting": GREETING not in data["avoid"] and all(period["greeting"] for period in quiet),
        "interval_minutes": data["interval_minutes"],
        "avoid": [word for word in data["avoid"] if word != GREETING],
        "less": {word: LESS_HOURS[word] for word in data["less"]},
    }


def describe(data: dict) -> str:
    at = datetime.now(JST).strftime(FORMAT)
    quiet = [(f"{p['from']} から {p['until']} まで", p) for p in data["periods"]] + [(f"毎日 {w['from']} から {w['until']} まで", w) for w in data["daily"]]
    lines = [f"{when}、自分からは話さない" + ("" if p["greeting"] and GREETING not in data["avoid"] else "（アプリを開いたときも、何も話さない）") for when, p in quiet]
    if (data["talk_until"] or "") > at:
        lines.append(f"{data['talk_until']} までは、毎日の時間帯でも話す")
    if data["interval_minutes"]:
        lines.append(f"自分から話すのは、{data['interval_minutes']} 分に 1 回まで")
    if data["avoid"]:
        lines.append(f"話さない種類: {'、'.join(data['avoid'])}")
    if data["less"]:
        lines.append(f"減らす種類: {'、'.join(f'{word}は {LESS_HOURS[word]} 時間に 1 回まで' for word in data['less'])}")
    kept = ""
    if quiet:
        greeting = "アプリを開いたときの短いあいさつと、" if all(p["greeting"] for _, p in quiet) and GREETING not in data["avoid"] else ""
        kept = f"{greeting}リマインダーと、ポモドーロの知らせは、いつもどおりする（静かにする頼みへの返事では、これも一言で伝える）。"
    return f"利用者には「わかった」か「わかりました」と、もう聞こえている。繰り返さず、どうするかから話す。いまの登録: {'。'.join(lines) or '無し（ふつうに話す）'}。{kept}ポモドーロの集中の間は、もともと自分からは話さない。"


# いま返事をしている発言。relay が書く。
said = ""
SAID_HOUR = re.compile(r"[0-9０-９一二三四五六七八九十]\s*時(?!間)")
SAID_START = re.compile(r"時(?:半|[0-9０-９一二三四五六七八九十]+分)?から.*(?:まで|間)")
# 午前か午後か、どの日かが分かる言葉。「15 時」のような 24 時間の言い方も含む。
SAID_WHICH = re.compile(r"朝|昼|夕|夜|晩|午前|午後|深夜|未明|明け方|明日|あした|あす|明後日|あさって|翌|曜|日付|\d日|(?:1[3-9]|2[0-4]|十[三四五六七八九]|二十.?)\s*時")


def clock(text: str, form: str) -> str:
    try:
        return datetime.strptime(text.strip(), form).strftime(form)
    except ValueError:
        raise ValueError(f"時刻「{text}」は、{'HH:MM' if form == TIME_FORMAT else 'YYYY-MM-DD HH:MM'} で書く。") from None


def meant(time: str, after: datetime, morning: bool = False) -> str:
    """「8 時まで」のように時刻を言われたとき、after のあとで、次に来るその時刻。午前か午後かを言われていなければ、先に来るほうにする。

    Claude は、16 時に「8 時まで」と聞いて、過ぎた今日の 8 時を渡し、13 時に「やっぱり 6 時からは話していい」と聞いて、翌朝の 6 時を渡す。
    エラーを返して選び直させると、返事が数秒遅れ、選び直す理由を英語で話すことがあるので、発言を見て直す（2026-12-25 のレビュー）。
    """
    at = datetime.strptime(time, FORMAT).replace(tzinfo=JST)
    if not SAID_HOUR.search(said):
        return time
    step = timedelta(days=1)
    if not morning and not SAID_WHICH.search(said):
        # いまの時刻を発言のたびに渡しても、Claude は、13 時の「6 時からは話していい」を翌朝と受け取る（2026-12-25 の再生で 10 件中 6 件）
        # ので、渡された値の午前と午後は使わない。
        at, step = after.replace(hour=at.hour % 12, minute=at.minute, second=0, microsecond=0), timedelta(hours=12)
    while at <= after:
        at += step
    return at.strftime(FORMAT)


def add_quiet(data: dict, args: dict, now: datetime) -> None:
    greeting = not args.get("no_greeting", False)
    at = now.strftime(FORMAT)
    if args.get("daily"):
        window = {**{key: clock(str(args.get(f"quiet_{key}", ""))[-5:], TIME_FORMAT) for key in ("from", "until")}, "greeting": greeting}
        # 重なる時間帯は、「やっぱり 10 時からに変えて」のような言い直しである。
        data["daily"] = [w for w in data["daily"] if not in_window(w, window["from"]) and not in_window(window, w["from"])] + [window]
        return
    start = clock(args["quiet_from"], FORMAT) if args.get("quiet_from") else at
    if args.get("quiet_from") and SAID_START.search(said):
        start = meant(start, now)
    if args.get("quiet_minutes"):
        until = (now + timedelta(minutes=int(args["quiet_minutes"]))).strftime(FORMAT)
    elif args.get("quiet_until"):
        until = meant(clock(args["quiet_until"], FORMAT), max(now, datetime.strptime(start, FORMAT).replace(tzinfo=JST)), args.get("morning", False))
    else:
        begin = datetime.strptime(start, FORMAT).replace(tzinfo=JST)
        # 「明日は一日」は 0 時から始まる。そのまま渡すと、その日の朝に終わる。
        end = end_of_day(begin if start <= at else max(begin, begin.replace(hour=12)))
        # 「日付が変わるまで」でも、Claude は quiet_until を省くことがある。
        until = ((now + timedelta(days=1)).replace(hour=0, minute=0) if "日付が変わ" in said else end).strftime(FORMAT)
    if until <= max(start, at):
        raise ValueError(f"quiet_until が過ぎている。いまは {at}。")
    # いま始める期間は、いま続いている期間の言い直しである。先の日の期間は、始まる日が同じものだけを言い直しとみなす。
    data["periods"] = [p for p in data["periods"] if (p["from"] > at if start <= at else p["from"][:10] != start[:10] or p["from"] <= at)]
    data["periods"].append({"from": start, "until": until, "greeting": greeting})
    data["talk_until"] = None


def resume(data: dict, now: datetime) -> None:
    """いま静かにしている期間を終える。毎日の時間帯は 1 回だけ飛ばす。いま静かにしていなければ、「今夜は話していいよ」のように、次の回のことである。"""
    at = now.strftime(FORMAT)
    quiet = active(data, now)
    data["periods"] = [p for p in data["periods"] if p["from"] > at]
    for window in data["daily"]:
        if window in quiet or not quiet:
            hour, minute = map(int, window["until"].split(":"))
            end = now.replace(hour=hour, minute=minute)
            data["talk_until"] = max(data["talk_until"] or "", (end if end > now else end + timedelta(days=1)).strftime(FORMAT))


def change(args: dict) -> dict:
    """渡された項目だけを変える。"""
    now = datetime.now(JST)
    with lock:
        data = load()
        data["periods"] = [p for p in data["periods"] if p["until"] > now.strftime(FORMAT)]
        quiet = args.get("quiet")
        if quiet == "on":
            add_quiet(data, args, now)
        elif quiet == "resume":
            resume(data, now)
        elif quiet == "cancel_daily":
            # 1 つだけやめるときに、全部を消して残りを登録し直すと、「夜の分も消えてしまったから、入れ直した」と話す。
            at = clock(str(args["quiet_from"])[-5:], TIME_FORMAT) if args.get("quiet_from") else None
            data["daily"], data["talk_until"] = [w for w in data["daily"] if at and not in_window(w, at)], None
        elif quiet == "cancel_later":
            data["periods"] = [p for p in data["periods"] if p["from"] <= now.strftime(FORMAT)]
        if args.get("interval_minutes") is not None:
            data["interval_minutes"] = max(int(args["interval_minutes"]), 0)
        data["avoid"] = [t for t in dict.fromkeys([*data["avoid"], *args.get("avoid", [])]) if t not in [*args.get("allow", []), *args.get("less", [])]]
        data["less"] = [t for t in dict.fromkeys([*data["less"], *args.get("less", [])]) if t not in [*args.get("allow", []), *data["avoid"]]]
        save(data)
    # 頼みの内容は会話の文なので、出さない。
    logger.info("wishes: changed %s", ", ".join(sorted(args)))
    return data


@tool(
    "self_talk_set",
    "あなたが自分から話しかけることへの、利用者の頼みを登録する。静かにしてほしい、回数を減らしてほしい、この種類の話はいらない、と頼まれたら、必ず返事の前に使う。"
    "口で約束するだけでは反映されない。取り消されたとき（「もう話していいよ」「また豆知識も聞きたい」）も使う。返事では、結果の「いまの登録」のとおりにすることだけを約束する。"
    "いまの時刻を利用者に聞かない。「仕事中は」「会議の間は」だけは、先に登録してから、何時までかを聞き、答えを quiet_until で登録し直す。"
    "曜日や、利用者がしていることを条件にした登録はできないので、頼まれたら、できないと伝え、毎日の時間帯か、今日だけの登録を勧める。"
    "変える項目だけを渡す。前の登録は残る。引数を渡さなければ、いまの登録を返す。登録したことは記憶のファイルに書かない。"
    "頼む言い方をされたときだけ使う。「疲れた」「集中が切れた」「静かなほうが好き」のような様子や好みの話や、ほかの人や物のことでは使わない。",
    {"type": "object", "properties": {
        "quiet": {"type": "string", "enum": ["on", "resume", "cancel_daily", "cancel_later"], "description":
                  "on: 静かにする期間か時間帯を足す。resume: 「もう話していいよ」「いまは話していい」。いま静かにしているのをやめる。「今夜だけは話していい」のように、毎日の時間帯を 1 回だけ飛ばすときも使う。毎日の時間帯は、その次の回から戻る。"
                  "cancel_daily: 毎日の時間帯を、これからずっとやめる。いくつかあるうちの 1 つだけなら、その始まりの時刻を quiet_from に渡す（ほかの時間帯は残る）。cancel_later: 明日からの分など、まだ始まっていない期間をやめる。"},
        "quiet_until": {"type": "string", "description": "話すのを再開する時刻（YYYY-MM-DD HH:MM）。利用者が終わりの時刻を決めたときだけ渡す。「しばらく」「いまは」「今日は」「明日は一日」のように決めていなければ省く。省くと、その日が終わって朝になるまで。"},
        "morning": {"type": "boolean", "description": "quiet_until が次の日の朝で、利用者が「朝」か「明日」と言ったら true。"},
        "quiet_minutes": {"type": "integer", "description": "「3 時間くらい」のように、長さで言われたとき、いまから何分間か。quiet_until の代わりに渡す。「ちょっと」「少し」「もう少し」のように、短い間だと言われたら 60。"},
        "quiet_from": {"type": "string", "description": "いまからでないときの、静かにし始める時刻（YYYY-MM-DD HH:MM）。"},
        "daily": {"type": "boolean", "description": "「夜の 10 時から朝の 7 時までは話しかけないで」のように、毎日同じ時間帯なら true。quiet_from と quiet_until に、時刻だけ（HH:MM）を渡す。言われた時間が「毎晩」「毎日」か、日を限らない時刻の範囲のときに使う。"},
        "no_greeting": {"type": "boolean", "description": "静かにする間、アプリを開いたときのあいさつもいらない、と言われたら true。言われていなければ省く。"},
        "interval_minutes": {"type": "integer", "description": "自分から話す間隔の下限（分）。ふだんは 3 分ほど。「減らして」「控えめに」なら 60、「たまにでいい」「ときどき」なら 180、時間を言われたらその値。0 で元に戻す。1 つの種類の話だけを減らすときは、less を使う。"},
        "avoid": {"type": "array", "items": {"type": "string"}, "description": "話さない種類に足すもの。「豆知識」（雑学、由来、何の日を含む）「ニュース」「天気」「クイズ」「予定」「あいさつ」（アプリを開いたときのあいさつを、これからずっといらないとき）は、この語で書く。ほかは短い名詞句。"},
        "less": {"type": "array", "items": {"type": "string", "enum": list(LESS_HOURS)}, "description": "「豆知識は、もう少し少なめでいい」のように、やめるのではなく、1 つの種類だけを減らすもの。"},
        "allow": {"type": "array", "items": {"type": "string"}, "description": "話さない種類と減らす種類から外すもの。登録した語で書く。"},
    }},
)
async def self_talk_set(args: dict) -> dict:
    try:
        data = change(args) if args else load()
        text = describe(data)
        if args.get("quiet") == "on" and args.get("quiet_until") and not args.get("daily"):
            until = data["periods"][-1]["until"]
            if until != args["quiet_until"].strip():
                # 理由を先に伝えないと、Claude は「うまく登録できなかった」と謝るか、元の時刻で登録し直す。
                text = f"いまは {datetime.now(JST):%H:%M} なので、利用者の言った時刻は、{until} のことである。そのとおりに登録した。登録し直さず、その時刻を伝える。{text}"
        return reply(text)
    except ValueError as e:
        return reply(str(e), error=True)


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[self_talk_set])
