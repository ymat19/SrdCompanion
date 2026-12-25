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
SAID_NO_GREETING = re.compile(r"挨拶|あいさつ|開い|起動|(?:何|なに|一言|ひとこと|ひと言)も|完全|全部|いらない|要らない|声")
SAID_START = re.compile(r"時(?:半|[0-9０-９一二三四五六七八九十]+分)?から.*(?:まで|間)")
# 「明日は一日」「明日の朝から」のように、静かにし始める日を決める言葉。
SAID_LATER = re.compile(r"一日|(?:朝|昼|夕方|夜|晩|明日|あした|曜|日|時|分|半)から")
SAID_DAY = r"明日|あした|あす|明後日|あさって|翌日|翌朝|翌|[月火水木金土日]曜日?|日付|[0-9０-９一二三四五六七八九十]+日"
SAID_MORNING, SAID_NOON = r"朝早く|朝|午前中?|未明|明け方|明けがた", r"お?昼過ぎ|お?昼"
SAID_EVENING, SAID_NIGHT = r"夕方|夕べ|夕|午後", r"今夜|夜中|夜遅く|夜|今晩|晩|深夜"
# 時刻のすぐ前に付いて、午前か午後か、どの日かを決める言葉。「明日の朝の 8 時」「夜は 9 時」のように、重ねても、助詞をはさんでもよい。
SAID_TIME = re.compile(rf"(?P<which>(?:(?:{SAID_DAY}|{SAID_MORNING}|{SAID_NOON}|{SAID_EVENING}|{SAID_NIGHT})(?:の[^、。\s]{{1,8}}は)?[のはに、\s]*)*)"
                       r"(?P<hour>[0-9０-９]{1,2}|[一二三四五六七八九十]{1,3}|零)\s*(?:時(?!間)|[:：][0-5０-５])")
# 「明日は休みだから、9 時まで寝かせて」の 9 時は、起きる時刻である。
SAID_SLEEP = re.compile(r"(?<!昼)寝|おやすみ|(?<!早)起き|起こ")
# 「会議が 5 時までだから、静かにして」の 5 時は、静かにする終わりとは限らないので、「まで」のすぐあとに続く頼みだけに一致させる。
SAID_UNTIL = re.compile(r"(?P<hour>[0-9０-９]{1,2}|[一二三四五六七八九十]{1,3}|零)\s*時(?P<minute>半|[0-9０-９]{1,2}分)?(?:ごろ|頃|くらい|ぐらい)?まで"
                        r"(?:は|、|\s|ちょっと|少し|しばらく|ずっと|わたしに|私に|僕に|俺に)*(?:静か|話しかけ|黙っ|そっと|声(?:を|は)?かけ|(?:一人|ひとり)に|話さない)")
TOMORROW = re.compile("明日|あした|あす")
KANJI_HOURS = {text: hour for hour, text in enumerate("零 一 二 三 四 五 六 七 八 九 十 十一 十二 十三 十四 十五 十六 十七 十八 十九 二十 二十一 二十二 二十三 二十四".split())}


def clock(text: str, form: str) -> str:
    try:
        return datetime.strptime(text.strip(), form).strftime(form)
    except ValueError:
        raise ValueError(f"時刻「{text}」は、{'HH:MM' if form == TIME_FORMAT else 'YYYY-MM-DD HH:MM'} で書く。") from None


def said_time(hour: int, now: datetime) -> tuple[int, bool, bool] | None:
    """発言の中の、hour 時（12 時間の違いは問わない）。24 時間で表した時、午前か午後かが決まっているか、日を言われたかを返す。

    発言のどこかに「明日」や「夜」があるだけで決まっているとみなすと、「明日早いから準備するね。5 時まで話しかけないで」を、翌朝の 5 時と
    登録する。時刻のすぐ前の言葉だけを使う。
    """
    times = [(int(text) if text.isdecimal() else KANJI_HOURS.get(text, -1), which) for which, text in SAID_TIME.findall(said)]
    times = [(at, which) for at, which in times if at % 12 == hour % 12]
    if not times:
        return None
    at, which = next((time for time in times if time[1]), times[-1])
    day = bool(re.search(SAID_DAY, which))
    if at == 0 or at > 12:
        return at % 24, True, day
    if re.search(f"{SAID_MORNING}|翌朝", which):
        return at % 12, True, day
    if re.search(SAID_NOON, which):
        return at if at >= 10 else at + 12, True, day
    if re.search(SAID_EVENING, which):
        return at % 12 + 12, True, day
    if re.search(SAID_NIGHT, which):
        return at % 12 + (12 if 6 <= at < 12 else 0), True, day
    if SAID_SLEEP.search(said) and (now.hour >= 18 or now.hour < 5):
        return at % 12, True, day
    return hour, day, day


def meant(time: str, after: datetime, now: datetime) -> str:
    """「8 時まで」のように時刻を言われたとき、after のあとで、次に来るその時刻。午前か午後かを言われていなければ、先に来るほうにする。

    Claude は、いまの時刻を知らない。16 時に「8 時まで」と聞いて、過ぎた今日の 8 時を渡し、13 時に「6 時からは話していい」と聞いて、翌朝の
    6 時を渡す（いまの時刻を発言のたびに渡しても、10 件中 6 件）。エラーを返して選び直させると、返事が数秒遅れ、選び直す理由を英語で話す
    ことがある（2026-12-25 のレビュー）。そのため、言われた数字だけを受け取り、日と、午前か午後かは、発言から決める。
    """
    only_time = len(time.strip()) <= 5
    if not SAID_TIME.search(said) and (fixed := re.search("日付が変わ|正午", said)):
        time = "12:00" if fixed.group() == "正午" else "00:00"
        only_time = True
    at = datetime.strptime(clock(time, TIME_FORMAT if only_time else FORMAT), TIME_FORMAT if only_time else FORMAT).replace(tzinfo=JST)
    if only_time:
        at = at.replace(year=now.year, month=now.month, day=now.day)
        if re.search("明後日|あさって", said):
            at += timedelta(days=2)
    found = said_time(at.hour, now)
    if not found:
        # 「朝まで」や、「2 時から 1 時間だけ」の終わりのように、Claude が決めた時刻。あとのほうは、午前か午後かが分からない。
        step = timedelta(hours=12 if only_time and SAID_TIME.search(said) else 24)
        if only_time:
            at = after.replace(hour=at.hour % 12 if step == timedelta(hours=12) else at.hour, minute=at.minute, second=0, microsecond=0)
        while at <= after:
            at += step
        return at.strftime(FORMAT)
    hour, sure, day = found
    step = timedelta(days=1)
    if day:
        at = at.replace(hour=hour)
        if only_time and at.date() == now.date() and re.search("明日|あした|あす|翌", said):
            at += step
    else:
        at = after.replace(hour=hour if sure else hour % 12, minute=at.minute, second=0, microsecond=0)
        step = step if sure else timedelta(hours=12)
    while at <= after:
        at += step
    return at.strftime(FORMAT)


def hint() -> str:
    """「明日は早起きだから、10 時まで話しかけないで」のように、「明日」が用事の日の頼みに添える、時刻の意味。

    登録の結果で時刻を伝えても、Claude は、先に明日の 10 時のことだと考えているので、登録し直し、「うまく登録できなかった」と話す（2026-12-25 の
    再生で 144 件中 4 件）。結果に話す文を書いても、登録と違う時刻を話す。考える前に渡す。
    """
    asked = SAID_UNTIL.search(said) if TOMORROW.search(said) and not re.search("時.{0,4}から|(?:朝|昼|夕方|夜|晩|明日|あした)から", said) else None
    if not asked:
        return ""
    hour, minute = asked["hour"], asked["minute"] or ""
    hour = int(hour) if hour.isdecimal() else KANJI_HOURS.get(hour, 24)
    minute = 30 if minute == "半" else int(minute[:-1] or 0) if minute[:-1].isdecimal() else 0
    if hour > 23 or minute > 59:
        return ""
    now = datetime.now(JST)
    until = meant(f"{hour:02}:{minute:02}", now, now)
    if until[:10] != now.strftime(FORMAT)[:10]:
        return ""
    return (f"いまは {now:%H:%M}。利用者が「{asked['hour']}時{asked['minute'] or ''}まで」と言ったのは、今日の {until[11:]} までのことである。「明日」は、用事の日を言っている。"
            f"quiet_until には {until[11:]} を渡す。返事の最後に、明日の {hour} 時のことだったら教えてほしいと、短く添える。")


def add_quiet(data: dict, args: dict, now: datetime) -> None:
    # Claude は、頼まれていなくても、まれに no_greeting を付ける。
    greeting = not (args.get("no_greeting") and SAID_NO_GREETING.search(said))
    at = now.strftime(FORMAT)
    if args.get("daily"):
        window = {**{key: clock(str(args.get(f"quiet_{key}", ""))[-5:], TIME_FORMAT) for key in ("from", "until")}, "greeting": greeting}
        # 重なる時間帯は、「やっぱり 10 時からに変えて」のような言い直しである。
        data["daily"] = [w for w in data["daily"] if not in_window(w, window["from"]) and not in_window(window, w["from"])] + [window]
        return
    start = args.get("quiet_from") if args.get("quiet_from") and not re.search("(?:いま|今)から", said) else at
    if start != at and args.get("quiet_until") and not SAID_LATER.search(said):
        found = said_time(int(args["quiet_until"].strip()[-5:-3]), now)
        if found and not found[2]:
            # 「明日は早起きだから、10 時まで話しかけないで」を、Claude は明日の 0 時からと受け取ることがある。
            start = at
    if len(start.strip()) <= 5 or SAID_START.search(said) and start != at:
        start = meant(start, now, now)
    start = clock(start, FORMAT)
    if args.get("quiet_minutes"):
        begin = max(now, datetime.strptime(start, FORMAT).replace(tzinfo=JST))
        until = (begin + timedelta(minutes=int(args["quiet_minutes"]))).strftime(FORMAT)
    elif args.get("quiet_until"):
        until = meant(args["quiet_until"], max(now, datetime.strptime(start, FORMAT).replace(tzinfo=JST)), now)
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
        "quiet_until": {"type": "string", "description": "話すのを再開する時刻。「8 時まで」なら 08:00、「夜の 9 時まで」なら 21:00 のように、言われた時刻だけを HH:MM で渡す。どの日か、午前か午後かは登録のときに決まるので、いまの時刻を調べず、聞き返さない。日付を言われたときだけ YYYY-MM-DD HH:MM。利用者が終わりの時刻を決めたときだけ渡す。「しばらく」「いまは」「今日は」「明日は一日」のように決めていなければ省く。省くと、その日が終わって朝になるまで。"},
        "quiet_minutes": {"type": "integer", "description": "「3 時間くらい」のように、長さで言われたとき、いまから何分間か。quiet_until の代わりに渡す。「ちょっと」「少し」「もう少し」のように、短い間だと言われたら 60。"},
        "quiet_from": {"type": "string", "description": "いまからでないときの、静かにし始める時刻。「3 時から 5 時まで」なら 03:00。「明日は一日」のように、始まる日を言われたら YYYY-MM-DD HH:MM。"},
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
            now, end = datetime.now(JST), datetime.strptime(until, FORMAT)
            days = (end.date() - now.date()).days
            if not until.endswith(args["quiet_until"].strip()) or days and not re.search(SAID_DAY, said):
                # 理由を先に伝えないと、Claude は「うまく登録できなかった」と謝るか、元の時刻で登録し直す。
                day = {0: "今日", 1: "明日"}.get(days, f"{end:%m-%d}")
                text = f"いまは {now:%H:%M} なので、利用者の言った時刻は、{day}の {end:%H:%M} のことである。そのとおりに登録した。登録し直さず、その時刻を伝える。{text}"
        return reply(text)
    except ValueError as e:
        return reply(str(e), error=True)


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[self_talk_set])
