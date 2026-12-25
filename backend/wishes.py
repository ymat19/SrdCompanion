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
import unicodedata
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
SAID_NO_GREETING = re.compile(r"挨拶|あいさつ|開い|起動|(?:何|なに|一言|ひとこと|ひと言)も|完全|全部|いらない|要らない|声")
# 時刻を添える発言。リマインダーの「5 時に起こして」には添えない。
SAID_TIME = re.compile(r"(?:時|分|半|[:：][0-9]{2})\s*まで|時.{0,8}話して|静かに|静かで|しずかに|話しかけ|黙|そっと|邪魔")
SAID_CLOCK = re.compile(r"(?<!\d)((2[0-4]|1\d|\d)\s*(?::([0-5]\d)|時(?!間)(?:(半)|\s*([0-5]?\d)\s*分)?))\s*(から|まで)?")
# 日か時間帯が、すぐ前に付いた時刻。「次に来る時刻」を添えると、「朝の 7 時まで」を今夜の 19 時とすることがあるので、Claude に任せる。
SAID_WHICH = re.compile(r"(?:朝|昼|夕方|夜|晩|夜中|深夜|午前|午後|明日|あした|明後日|あさって|翌日|曜日?|\d日)[のは、]?\s*\Z")
KANJI_HOUR = re.compile("(?<![一二三四五六七八九十])(十[一二]?|[一二三四五六七八九])(?=時)")
KANJI_HOURS = {text: str(hour) for hour, text in enumerate("一 二 三 四 五 六 七 八 九 十 十一 十二".split(), 1)}


def clock(text: str, form: str) -> str:
    try:
        return datetime.strptime(text.strip(), form).strftime(form)
    except ValueError:
        raise ValueError(f"時刻「{text}」は、{'HH:MM' if form == TIME_FORMAT else 'YYYY-MM-DD HH:MM'} で書く。") from None


def clock_note() -> str:
    """時刻を言う頼みに添える、いまの時刻と、言われた時刻が次に来る時刻。

    「明日」や「寝る」のような言葉から、コードが時刻を決めることはしない。その言葉が時刻のことか用事のことかは、発言の全体を読まないと決まらず、
    言葉を足すたびに、別の発言で違う時刻を登録した（2026-12-25 の 3 回のレビュー）。いまの時刻だけを渡しても、Claude は 17 時の「7 時まで」を
    翌朝の 7 時とする。
    """
    heard = KANJI_HOUR.sub(lambda match: KANJI_HOURS[match[1]], unicodedata.normalize("NFKC", said))
    # 「しばらく」や「夕方まで」にも添えると、Claude が考える回が増えて、話し始めが遅れる。
    if not SAID_TIME.search(heard) or not SAID_CLOCK.search(heard):
        return ""
    now = datetime.now(JST)
    text = f"いまは {now:%Y-%m-%d %H:%M}（{'月火水木金土日'[now.weekday()]}曜日）。"
    if now.hour < DAY_STARTS_AT:
        text += f"日付が変わったばかりなので、「明日の朝」は、{now:%m-%d} の朝のこと。"
    clocks = []
    for match in SAID_CLOCK.finditer(heard):
        word, hour, colon, half, minute, particle = match.groups()
        # 13 時や 0 時のように、午前か午後かが決まっている時刻は、1 日に 1 回来る。
        step = timedelta(hours=12 if 1 <= int(hour) <= 12 else 24)
        at = now.replace(hour=int(hour) % 24, minute=30 if half else int(colon or minute or 0), second=0, microsecond=0) - timedelta(days=1)
        while at <= now:
            at += step
        # 「明日の 1 時から 3 時まで」の 3 時も、明日のことである。
        which = bool(SAID_WHICH.search(heard[:match.start()])) or bool(clocks and clocks[-1][1] == "から" and clocks[-1][4])
        clocks.append((word, particle, at, step, which))
    for index, (word, particle, at, step, which) in enumerate(clocks):
        until = next((clock[2] for clock in clocks[index + 1:] if clock[1] == "まで"), None)
        if which:
            continue
        if particle == "から" and until and until < at:
            # 「1 時から 3 時まで会議だから」を 13 時半に聞くと、次に来る 1 時は、夜中の 1 時である。
            text += f"「{word}から」はもう始まっている（{at - step:%H:%M}）ので、quiet_from を省く。"
        elif step < timedelta(days=1):
            line = f"次に来る「{word}」は{'今日' if at.date() == now.date() else '明日'}の {at:%H:%M}。"
            text += line if line not in text else ""
    return text + ("「明日は早起きだから」の「明日」は用事の日で、時刻の日ではない。「9 時まで寝かせて」のように朝だと分かるときは、朝にする。"
                   "ほかは、次に来る時刻で、迷わず、すぐに登録する。" if "次に来る" in text else "")


def later(time: str, after: str) -> str:
    """Claude が決めた時刻。日付を省いたときと、過ぎた時刻を渡したときだけ、after のあとで先に来るその時刻にする。

    過ぎた時刻をエラーにして選び直させると、返事が数秒遅れ、選び直す理由を英語で話すことがある（2026-12-25 のレビュー）。
    """
    form = TIME_FORMAT if len(time.strip()) <= 5 else FORMAT
    at = datetime.strptime(clock(time, form), form)
    start = datetime.strptime(after, FORMAT)
    if form == TIME_FORMAT:
        at = start.replace(hour=at.hour, minute=at.minute)
        while at <= start:
            at += timedelta(days=1)
    else:
        while at <= start:
            at += timedelta(hours=12)
    return at.strftime(FORMAT)


def add_quiet(data: dict, args: dict, now: datetime) -> None:
    # Claude は、頼まれていなくても、まれに no_greeting を付ける。
    greeting = not (args.get("no_greeting") and SAID_NO_GREETING.search(said))
    at = now.strftime(FORMAT)
    if args.get("daily"):
        window = {**{key: clock(str(args.get(f"quiet_{key}", ""))[-5:], TIME_FORMAT) for key in ("from", "until")}, "greeting": greeting}
        # 重なる時間帯は、「やっぱり 10 時からに変えて」のような言い直しである。
        data["daily"] = [w for w in data["daily"] if not in_window(w, window["from"]) and not in_window(window, w["from"])] + [window]
        return
    start = (args.get("quiet_from") or at).strip()
    if len(start) <= 5:
        # 「今から」に、いまの時刻を渡すことがある。過ぎたばかりの時刻は、翌日ではなく、いまのこととする。
        start = later(start, (now - timedelta(hours=1)).strftime(FORMAT))
    start = max(clock(start, FORMAT), at)
    if args.get("quiet_minutes"):
        until = (datetime.strptime(start, FORMAT) + timedelta(minutes=int(args["quiet_minutes"]))).strftime(FORMAT)
    elif args.get("quiet_until"):
        until = later(args["quiet_until"], start)
    else:
        begin = datetime.strptime(start, FORMAT).replace(tzinfo=JST)
        # 「明日は一日」は 0 時から始まる。そのまま渡すと、その日の朝に終わる。
        end = end_of_day(begin if start <= at else max(begin, begin.replace(hour=12)))
        until = end.strftime(FORMAT)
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
        "quiet_until": {"type": "string", "description": "話すのを再開する時刻（24 時間制の HH:MM）。午前か午後かを言われていなければ、発言に添えた「次に来る」時刻を渡す。次に来るその時刻より先の日のことなら、日付も付ける（YYYY-MM-DD HH:MM）。「明日は早起きだから、10 時まで」の「明日」のように、用事の日を言っているだけなら、日付を付けず、次に来る時刻を渡す。「日付が変わるまで」は 00:00、「正午」は 12:00。聞き返さず、決めた時刻を返事で伝える。利用者が終わりの時刻を決めたときだけ渡す。「しばらく」「いまは」「今日は」「明日は一日」のように決めていなければ省く。省くと、その日が終わって朝になるまで。"},
        "quiet_minutes": {"type": "integer", "description": "「3 時間くらい」のように、長さで言われたとき、いまから何分間か。quiet_until の代わりに渡す。「ちょっと」「少し」「もう少し」のように、短い間だと言われたら 60。"},
        "quiet_from": {"type": "string", "description": "いまからでないときの、静かにし始める時刻。quiet_until と同じように書く。「明日の 1 時から 3 時まで」なら、夜中ではなく、明日の 13:00 から 15:00 まで。「3 時に電話があるから、4 時まで」のように、用事の時刻を言われただけなら、いまからなので省く。"},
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
        return reply(text)
    except ValueError as e:
        return reply(str(e), error=True)


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[self_talk_set])
