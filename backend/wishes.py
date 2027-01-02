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
from calendar import monthrange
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
# 終わった期間を残す長さ。「昨日」「おととい」の頼みと同じ、と言われたときに使う。
KEPT_FOR = timedelta(days=3)
# 「減らして」は 1 時間、「たまに」は 3 時間に 1 回とする（ツールの説明に書いた 60 と 180）。頻度を段階で選べる Nomi で、よく話すほうの
# 2 段階が、約 1 時間と約 3 時間である。残りの 2 段階（1 日と 4 日）では、机の上のアバターが自分から話さないのと変わらない。
# 種類ごとの「少なめ」で、その種類を次に選ぶまで空ける時間。ふだん、天気は 6 時間、予定は 12 時間空けている（proactive.py）ので、
# それより長くする。
LESS_HOURS = {"豆知識": 3, "ニュース": 3, "天気": 24, "予定": 24}
FORMAT, TIME_FORMAT = "%Y-%m-%d %H:%M", "%H:%M"
# 登録の間の無音を埋める、relay が話す一言。「先に『わかった』と話してから使う」と Claude に指示すると、関係の無い返事の動作まで変わり、
# 話し始めが 3 秒を超える回が増えた（2026-12-25 の計測）。
ACCEPTED, ACCEPTED_POLITELY = "[anim:nod]わかった。", "[anim:nod]わかりました。"
# 登録を保留する発言（お礼など）への一言。「わかった。」では、「わかった。どういたしまして。」のように、頼みを受けた返事になる。何も話さないと、無音が約 1 秒延びる。
HEARD, HEARD_POLITELY = "[anim:nod]うん。", "[anim:nod]はい。"
# avoid のうち、アプリを開いた直後のあいさつを表す語。
GREETING = "あいさつ"

# 保存先。relay.py が、ボリュームの下（/data）に置いた値で差し替える。
path = Path(os.environ.get("RELAY_WISHES") or Path(tempfile.gettempdir()) / "wishes.json")
lock = threading.Lock()


def load() -> dict:
    # periods は一度きりの期間、daily は毎日の時間帯。1 つにまとめると、「今日は静かにして」が「毎晩 11 時から」を消す。
    # past は、終わった一度きりの期間。「昨日は 3 時まで静かにしててくれてありがとう。明日もよろしく」の 3 時が、昼か夜中かを決める。
    # talk_until は、毎日の時間帯の途中で「いまは話していい」と言われたときの、その回の終わり。
    empty = {"periods": [], "past": [], "daily": [], "talk_until": None, "interval_minutes": 0, "avoid": [], "less": []}
    try:
        return {**empty, **json.loads(path.read_text())}
    except FileNotFoundError:
        return empty


def current(now: datetime) -> dict:
    """終わった期間を past に移した登録。"""
    data = load()
    at = now.strftime(FORMAT)
    ended = [*data["past"], *(p for p in data["periods"] if p["until"] <= at)]
    return {**data, "periods": [p for p in data["periods"] if p["until"] > at], "past": [p for p in ended if p["until"] > (now - KEPT_FOR).strftime(FORMAT)][-10:]}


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


def registered(data: dict) -> str:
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
    return f"いまの登録: {'。'.join(lines) or '無し（ふつうに話す）'}。"


def describe(data: dict) -> str:
    quiet = [*data["periods"], *data["daily"]]
    kept = ""
    if quiet:
        greeting = "アプリを開いたときの短いあいさつと、" if all(p["greeting"] for p in quiet) and GREETING not in data["avoid"] else ""
        kept = f"{greeting}リマインダーと、ポモドーロの知らせは、いつもどおりする（静かにする頼みへの返事では、これも一言で伝える）。"
    heard = "「うん」か「はい」" if doubtful() else "「わかった」か「わかりました」"
    return f"利用者には{heard}と、もう聞こえている。繰り返さず、どうするかから話す。{registered(data)}{kept}ポモドーロの集中の間は、もともと自分からは話さない。"


# いま返事をしている発言。relay が書く。
said = ""
# 新しい頼みかを聞き返した発言と、そのときの引数。同じ言葉の別の発言と分けるために、値ではなく、オブジェクトで比べる。
doubted: tuple[str, list[dict]] = "", []
# 静かにする登録を最後に変えた発言と、その前と後の登録と、変えた時刻。
at_once: tuple[str, dict, dict, datetime] | None = None
# これより後の、同じ言葉で始まる発言は、続きではない。つなぐのは、3 秒以内に続けたときと、返事を聞く前に話したときである。
SAID_ON_WITHIN = timedelta(minutes=1)
# 頼みを変えない続き。「って言ったの、覚えてる？」で戻すと、Claude が登録し直さず、3 件中 2 件で登録が消えた（2027-01-02 の再生）。
SAID_ON_SAME = re.compile(r"(?:ありがと[うー]*(?:ございます)?ね?|助かる(?:よ|ね)?|うん|ごめんね?|じゃあね|(?:お願い|おねがい)(?:ね|します|いたします)?|よろしく(?:ね|お願いします)?|おやすみ(?:なさい)?|頼[むん](?:ね|だ|だよ)?|[、。！!\s])*"
                          r"|[、。\s]*って(?:さっき)?(?:言った|いった|頼んだ|お願いした)(?:んだ|の)?(?:よね|っけ|(?:の|こと|んだけど|けど)(?:は|を)?[、\s]*(?:ちゃんと)?(?:(?:覚えて|おぼえて)(?:い)?(?:る|ます)|聞いて(?:い)?た|聞こえ(?:て(?:い)?)?た)(?:か|よね|の)?)[。！!？?\s]*")
SAID_NO_GREETING = re.compile(r"挨拶|あいさつ|開い|起動|(?:何|なに|一言|ひとこと|ひと言)も|完全|全部|いらない|要らない|声")
# Claude が書き写した時刻の言葉。
SPOKEN_CLOCK = re.compile(r"(?<!\d)(2[0-4]|1\d|0?\d)(?::([0-5]\d)|\s*時(?:(半)|\s*([0-5]?\d)\s*分)?)")
SPOKEN_DATE = re.compile(r"(?:(\d{1,2})(?:-|月))?(\d{1,2})(?:日|(?=\s))")
# 日の数え方が決まらない言葉。違う日に登録するより、日付に直させる。
SPOKEN_FAR = re.compile(r"[\d一二三四五六七八九十]\s*(?:日|週間|か月|ヶ月|カ月)後|来月|再来|来年|年末|年始|年明け|月末|月初|週末|来週(?!.{0,2}[月火水木金土日]曜)")
# 数字を言わない「夕方まで」の時刻。Claude には数字で書くように指示しているが、「夕方」とだけ書くことがある。
SPOKEN_ROUGHLY = [("午前中", "昼の12時"), ("夜中|深夜", "夜の12時"), ("お?昼(?:過ぎ|すぎ)|午後", "午後1時"), ("夕方", "夕方の5時"), ("朝", "朝の7時"), ("昼", "昼の12時"), ("夜|晩", "夜の7時")]
SPOKEN_PARTS = [("morning", "朝|午前"), ("noon", "昼|正午"), ("evening", "夕方|午後"), ("midnight", "夜中|深夜|未明"), ("night", "夜|晩")]
# 「十分」は「じゅうぶん」とも読むので、分は、時のすぐあとだけを直す。
KANJI_CLOCK = re.compile(r"(?<![零一二三四五六七八九十])[零一二三四五六七八九十]+(?=\s*時)|(?<=時)[一二三四五六七八九十]+(?=分)")
# 音声認識は、「よるの 8 じから」と、ひらがなで書くことがある。
HIRAGANA = {"きょう": "今日", "こんや": "今夜", "よる": "夜", "ひる": "昼", "あさ": "朝", "ゆうがた": "夕方", "ばん": "晩", "ごご": "午後", "ごぜん": "午前"}
HIRAGANA_PART = re.compile(r"(?:(?<![ぁ-んァ-ヶ])|(?<=[のは])|(?<=から)|(?<=ずっと)|(?<=いつも)|(?<=あと))(?:お?(よる|ひる|あさ|ゆうがた|ばん|ごご|ごぜん)(?=(?:ごろ|ころ|頃|くらい|ぐらい)?(?:から|まで)|の?\d)|(きょう|こんや)(?=[のは]|\d|から))")
HIRAGANA_HOUR = re.compile(r"(?<=[\d一二三四五六七八九十])\s*じ(?!かん|[ゃゅょ])")
MINUTES_BEFORE = re.compile(r"(?<!\d)(\d{1,2})\s*時の?\s*(\d{1,2})\s*分前")
KANJI_NUMBERS = {(["", "十", "二十", "三十", "四十", "五十"][n // 10] + "零一二三四五六七八九"[n % 10]).removesuffix("零") or "零": str(n) for n in range(60)}


# AIAvatarKit（merge_request_prefix）と server.py（LIKELY_NOISE_NOTE、HEARD_REPLY_NOTE）が、利用者の発言の前に付ける文。遮った返事の引用には、時刻が入ることがある。
NOT_SAID = re.compile(r"\A\s*(?:（直前のあなたの返答は、利用者が「.*?」まで聞いたところで遮った。[^\n]*\n)?\s*(?:（次の文は、利用者の小さい声か、[^\n]*\n)?\s*(?:\$Previous user's request and your response have been canceled\.[^\n]*\n\s*)?", re.S)
# 「…静かにして」のすぐあとに続けた「って妻に言われたの」。改行でつないだ 1 つの要求になるので、続けて言ったときと同じ 1 文に直す。
SAID_ON = re.compile(r"[。、]?\s*\n\s*(?=って|んだって|と(?:言|い)(?:われ|って)|と(?:頼|注意|怒)[^\n]{0,4}れ)")


def normalized(text: str) -> str:
    """全角、漢数字、ひらがなの時刻を直し、「5 時 15 分前」を 4:45 にする。直さないと、5:15 と読む。"""
    text = SAID_ON.sub("", NOT_SAID.sub("", text))
    words = KANJI_CLOCK.sub(lambda match: KANJI_NUMBERS.get(match[0], match[0]), HIRAGANA_HOUR.sub("時", unicodedata.normalize("NFKC", text)))
    words = HIRAGANA_PART.sub(lambda match: HIRAGANA[match[1] or match[2]], words)
    return MINUTES_BEFORE.sub(lambda match: f"{(int(match[1]) - 1) % 24 or 12}:{60 - int(match[2]):02d}" if 0 < int(match[2]) < 60 else match[0], words)


def in_digits(words: str) -> str:
    """「夕方」「明日の朝」のように、数字の無い時刻を、「夕方の5時」「明日の朝の7時」に直す。"""
    for pattern, clock in SPOKEN_ROUGHLY if not SPOKEN_CLOCK.search(words) else []:
        words, found = re.subn(rf"(?:{pattern})\s*(?:まで|ごろ|頃)*\Z", clock, words)
        if found:
            break
    return words


def spoken(text: str) -> tuple[str | int | tuple | None, str | None, int, int]:
    """Claude が書き写した時刻の、日、時間帯、時（24 時間制。時間帯が無ければ、言われた数字）、分。"""
    words = in_digits(re.sub("日付が変.*|正午", lambda match: "昼12:00" if match[0] == "正午" else "0:00", normalized(str(text))))
    clocks = list(SPOKEN_CLOCK.finditer(words))
    if not clocks:
        raise ValueError(f"まだ登録していない。「{text}」を、「10時」「朝の7時半」「明日の昼の1時」のような数字の時刻に直して、もう一度このツールを使う。")
    found, before = clocks[-1], words[:clocks[-1].start()]
    if SPOKEN_FAR.search(before):
        raise ValueError(f"まだ登録していない。「{text}」の日を、「1月3日の朝の9時」のような日付に直して、もう一度このツールを使う。")
    hour, minute = int(found[1]), 30 if found[3] else int(found[2] or found[4] or 0)
    part = next((name for name, pattern in SPOKEN_PARTS if re.search(pattern, before)), None)
    date = SPOKEN_DATE.search(re.sub(r"\d{4}[-年]", "", before.replace("元日", "1月1日").replace("元旦", "1月1日").replace("大晦日", "12月31日")))
    week = re.search("(来週.{0,2})?([月火水木金土日])曜", before)
    day = ((int(date[1]) if date[1] else None, int(date[2])) if date else "月火水木金土日".index(week[2]) + (7 if week[1] else 0) if week
           else "しあさって" if re.search("しあさって|明々後日|明明後日", before) else "あさって" if re.search("あさって|明後日", before) else "明日" if re.search("明|あした|あす|翌", before) else "今日" if re.search("今", before) else None)
    if hour == 24:
        hour, part = 0, "midnight"  # 「明日の 24 時」は、「明日の夜の 12 時」と同じで、明日が終わるときである。
    elif hour == 0 or hour > 12:
        hour, part = hour % 24, part or "24"
    elif part == "noon":
        hour += 12 if hour < 10 else 0
    elif part == "evening" or part == "night" and hour >= 5:
        hour = (hour % 12 + 12) % 24 if part == "evening" else (hour + 12) % 24
    elif part:
        hour %= 12
    return day, part, hour, minute


def open_end(start: datetime) -> datetime:
    """終わりを言われていない、先の期間が終わる時刻。「明日は一日」は 0 時から始まるので、そのまま渡すと、その日の朝に終わる。"""
    return end_of_day(max(start, start.replace(hour=12)))


def cycle(day: str | int | tuple | None, part: str | None) -> timedelta:
    """同じ言葉が、次に指す日時までの間隔。"""
    return timedelta(days=7) if isinstance(day, int) else timedelta(hours=24 if part else 12)


def exactly(text: str) -> datetime | None:
    """「2026-12-28 02:00」のように、日付と 24 時間制で書いた日時。"""
    try:
        return datetime.strptime(normalized(str(text)).strip(), FORMAT).replace(tzinfo=JST)
    except ValueError:
        return None


def meant(text: str, after: datetime, now: datetime) -> datetime:
    """Claude が書き写した「10時」「朝の7時」「明日の昼の1時」が指す、after のあとの日時。

    「明日」や「寝る」が時刻のことか用事のことかは、発言の全体を読まないと決まらないので、時刻に付ける言葉は Claude が選ぶ。コードが発言の言葉から
    決めると、言葉を足すたびに、別の発言で違う時刻を登録した（2026-12-25 の 3 回のレビュー）。いまの時刻からの計算は、コードが行う。Claude に
    計算した時刻を書かせると、話し始めが遅れ、付いていない「明日の朝」を足す（2026-12-26 の再生で 24 件中 13 件）。
    """
    day, part, hour, minute = spoken(text)
    if isinstance(day, tuple) and day[1] == now.day and (day[0] or now.month) == now.month:
        # 27 日の 16 時に言う「27 日の 8 時」は、過ぎた朝ではなく、今夜の 8 時である。
        day = "今日"
    if day not in (None, "今日") and not part:
        part, hour = "day", hour + 12 if hour <= 5 else hour
    step = cycle(day, part)
    at = after.replace(hour=hour, minute=minute, second=0, microsecond=0)
    if day is None:
        at -= timedelta(days=1)
    elif isinstance(day, tuple):
        month = day[0] or now.month + (day[1] < now.day)
        # 2 月 1 日に言う「30 日」は、3 月 30 日である。
        while not day[0] and monthrange(now.year + (month > 12), (month - 1) % 12 + 1)[1] < day[1] <= 31:
            month += 1
        at = at.replace(year=now.year + (month > 12 or month < now.month), month=(month - 1) % 12 + 1, day=day[1])
    else:
        # 7 からの番号は、来週の曜日である。
        days = ((day - now.weekday()) % 7 if day < 7 else day - now.weekday()) if isinstance(day, int) else ["今日", "明日", "あさって", "しあさって"].index(day)
        # 日付が変わったばかりのときの「明日」は、寝て起きたあとの、今日のことである。
        days -= day == "明日" and now.hour < DAY_STARTS_AT
        at = at.replace(year=now.year, month=now.month, day=now.day) + timedelta(days=days)
    # 「明日の夜の 12 時」は、明日が終わるときである。日付が変わってからの「今夜の 1 時」は、いまの夜のことである。
    if part in ("night", "midnight") and hour < DAY_STARTS_AT and day is not None and not (day == "今日" and now.hour < DAY_STARTS_AT):
        at += timedelta(days=1)
    while at <= after:
        at += step
    return at


# 朝早くか夜中のことだと分かる言葉。「昼寝」は除く。
SAID_EARLY = re.compile("起き|起こ|(?<!昼)寝|眠|朝|午前|夜中|深夜|未明|明け方|早[いく番出]|始発|日の出")


def by_day(heard: str, now: datetime) -> bool:
    """「明日は撮影だから、3 時から 6 時まで」のように、別の日の用事を言う頼みか。この頼みの 1〜5 時は、昼とみなす。

    次に来る時刻とみなすと、22 時には朝の 3 時からの登録になり、用事の間に話しかける（2026-12-27 のレビューで 4 件中 4 件）。日付が変わってからの
    「1 時から 6 時まで」は、これから寝る間のこともあるので、次に来る時刻のままにする。
    """
    dated = any(int(re.search(r"(\d+)日", found[0])[1]) != now.day for found in SAID_DATE.finditer(heard))
    return now.hour >= DAY_STARTS_AT and (dated or bool(SAID_OTHER_DAY.search(heard))) and not SAID_EARLY.search(heard)


def coming(quiet_from: str, quiet_until: str | None, now: datetime) -> datetime | None:
    """静かにし始める日時。もう始まっている範囲なら None。"""
    exact, ends = exactly(quiet_from), exactly(quiet_until or "")
    if exact and exact <= now and exact.hour >= 12:
        return None  # 13 時 10 分に書いた「2026-12-27 13:00」は、次の日の 1 時ではなく、もう始まっている。
    if exact and (spans := either_span(now)) and (exact == spans[0] or now < exact <= spans[2] and exact.time() == spans[2].time()):
        return exact  # 両方の範囲を添えて、Claude が選んだ日時である。
    if exact and (same := same_span(now)) and exact == same[0]:
        return exact  # 前の期間から計算して添えた日時である。
    start = meant(quiet_from, now, now)
    # 18 時に「明日は会議だから、1 時から 3 時まで」と頼まれた Claude は、次に来る 01:00 から 03:00 までと書くことがあるので、始まりの 1〜5 時は、昼とみなす。
    # 「明日の 5 時に起きるの。8 時まで」の 05:00 から 08:00 までは、昼とみなすと、始まりが終わりを追い越す。
    # 「もう寝るね。1 時から 3 時まで」のように、別の日を言わない頼みは、書かれた日時のままにする。
    heard = normalized(said)
    if exact and ends and now < exact < ends < start and (ends.hour > 5 and not by_day(heard, now) or not re.search(f"(?!今日){SAID_DAY}|あす|翌日|明朝|大晦日|元日|週末|来週", heard)):
        return exact
    day, part, hour, _ = spoken(quiet_from)
    # 「1 時から 3 時まで会議だから」を 13 時半に聞くと、次に来る 1 時は、夜中の 1 時である。1 つ前の 1 時から数えて、まだ終わっていなければ、
    # その途中である。
    if quiet_until and (day in (None, "今日") or isinstance(day, int)):
        if now < meant(quiet_until, start - cycle(day, part or day), now) < start:
            return None
    elif day == "明日" and hour == 0 and part == "24" and now.hour < DAY_STARTS_AT:
        return now  # 日付が変わってからの「明日は一日」は、もう始まっている。
    return start


# 過ぎたことか、人から聞いたことの文の終わり。「8 時まで静かなお店で飲んでたんだ」にも時刻を添えると、話し始めが 0.4 秒ほど遅れる（2026-12-26 の
# レビュー）。頼む言い方のほうを並べると、「静かにしててほしいな」のような漏れがあり、漏れた頼みは、違う時刻を登録する。
SAID_TOLD = re.compile(r"(?:た(?:んだ|の)?|[るたい](?:んだって|って|らしい|みたい))(?:よ|ね|な|なあ|けど|し|もん|って)*[。！!…\s]*\Z")
QUIET_WORDS = "時.{0,8}(?<!電)話して|静かに|しずかに|話しかけ|はなしかけ|黙|そっと|邪魔|声.?かけ|一人に|ひとりに|寝かせて|[さかたなまらわ]せて(?=[。、！!ねよくほ]|\\Z)|(?:放|ほ)っ(?:と|てお)"
SAID_QUIET = re.compile(rf"{QUIET_WORDS}|\A.{{0,12}}まで.{{0,4}}\Z")
SAID_SLEEP = re.compile(r"寝|(?<!早)起き|起こ|おやすみ")
SAID_OTHER_DAY = re.compile("明日|あした|あさって|明後日|[月火水木金土日]曜日?|来週|週末")
# 終わりの時刻と、そのすぐ前に付いて、日か時間帯か始まりを決める言葉。付いていれば、書き写すだけで決まるので、何も添えない。
SAID_UNTIL = re.compile(r"(?:正午|日付が変わる|(?<!\d)(?:2[0-4]|1\d|\d)\s*(?::[0-5]\d|時(?!間)(?:半|\s*[0-5]?\d\s*分)?))(?=まで|.*それまで|からは(?!\d)|になったら[、\s]*(?:また|もう)?[、\s]*(?:話して|話しかけて)も?(?:いい|大丈夫)|(?<=いいのは.時)から|(?<=いいのは..時)から)")
SAID_WHICH = re.compile(r"(?:朝|昼|夕方|夜|晩|夜中|深夜|午前|午後|明日|あした|明後日|あさって|翌日|曜日?|\d日|[時半分]から)[のは、]?\s*\Z")


# 日本語の日時を取り出すライブラリは使わない。2026-12-26 に調べたうち、ja-timex 0.2.8 は「夕方」「しあさって」「正午」を取り出さず、「朝の 7 時半」の
# 「朝」を落とす。これで取り出す方式は、同じ頼み 276 件の誤りが 17 件で、この方式の元になった正規表現の方式は 8 件だった。pynormalizenumexp 0.2.1 も
# 「夕方」と「しあさって」を取り出さない。dateparser 1.5.1 は、13 時に言われた「8 時」を 8 時間後の 21 時とする。
# 日も時間帯も付いていない範囲。
SAID_CLOCK = r"(?:2[0-4]|1\d|\d)\s*(?::[0-5]\d|時(?!間)(?:半|\s*[0-5]?\d\s*分)?)"
SAID_RANGE = re.compile(rf"(?<!\d)({SAID_CLOCK})から[、\s]*({SAID_CLOCK})まで")
# 始まりを数字で言わない範囲。「9 時まで」だけを見ると、いまから始まる頼みと区別できない。
SAID_DAY = r"(?:今日|しあさって|明々後日|明明後日|明日|あした|あさって|明後日|(?:来週の?)?[月火水木金土日]曜日?|\d{1,2}日)"
SAID_PART = r"(?:(?<!今)朝|お?昼(?:過ぎ|すぎ)?|午後|夕方|今夜|今晩|夜中|深夜|夜|晩)"
SAID_PART_RANGE = re.compile(rf"(?:({SAID_DAY})[のは、]?)?({SAID_PART})からは?[、\s]*(?:ずっと)?((?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK})まで")
# 「夕飯のあとから 11 時まで」「帰ってから 9 時まで」。
SAID_EVENT_RANGE = re.compile(rf"([^、。\s]{{1,10}}(?:あと|後|[てで]))から[、\s]*((?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK})まで")
# 「夕方から仕事で 9 時まで」と「朝から忙しくて 8 時まで」は、始まりがいまかどうかが、言葉の並びからは決まらない。
SAID_PART_LOOSE = re.compile(rf"(?:({SAID_DAY})[のは、]?)?({SAID_PART})から(?:(?!から|ので|[、。]).){{1,8}}?(?<!\d)({SAID_CLOCK})まで")
# 「朝から 5 時まで仕事だったから」は、もう終わった範囲で、頼みの時刻ではない。
# 「7 時から 8 時までと、10 時から 11 時まで」のように、いくつかの範囲を 1 度に頼むこともある。
SAID_START = rf"(?:(?:({SAID_DAY})[のは、]?)?((?:{SAID_PART}の?)?{SAID_CLOCK}|{SAID_PART}))"
SAID_ANY_RANGE = re.compile(rf"(?<!\d){SAID_START}から[、\s]*((?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK})まで")
SAID_PART_UNTIL = re.compile(rf"({SAID_PART}の?{SAID_CLOCK})まで")
# 「昼えーっとから 3 時まで」「昼から 3 時なるほどまで」。
SAID_BLURRED = re.compile(rf"({SAID_PART})(?!寝|休み|ご|食|更|間)([^、。\d]{{0,12}}?)(?<![てで])から[、\s]*((?:{SAID_PART}の?)?{SAID_CLOCK})([^、。\d]{{0,12}}?)まで")
# 終わりの時刻を言わない範囲。「9 時からずっと働いてる」は、頼む範囲ではない。
SAID_NO_END = re.compile(rf"(?<!\d){SAID_START}から[、\s]*(?:ずっと(?![^。]*(?:まで|て(?:る|いる|た)|た(?:から|の|ん)))|[^、。]{{0,6}}寝るまで)")
# 「3 時から仕事が終わるまで」「6 時から晩ごはんまで」。「2 時から夕方まで」は、言葉のとおりに登録できる。
SAID_EVENT_END = re.compile(rf"(?<!\d){SAID_START}から[、\s]*((?:(?!から|{SAID_PART}まで|起き|日付|寝|それ)[^、。\d]){{2,12}})まで")
SAID_IN_THREE_DAYS = re.compile("しあさって|明々後日|明明後日")
# 「朝から働いてたから、」の「朝から」も、頼みの始まりではない。
SAID_PAST_RANGE = re.compile(rf"(?:昨日の?)?{SAID_PART}から(?:[、\s]*{SAID_CLOCK}まで[^、。]{{0,8}}?(?:(?<!あし)た(?:から|の|ん|し|けど)|てて?疲)|[^、。\d]{{1,8}}?て(?:い)?た(?:から|ので|んだ|の|し|けど)[、。])")
SAID_DATE = re.compile(rf"(?<!\d)(?:\d{{1,2}}月)?\d{{1,2}}日(?!間|前|後|目|ぶり)([のは、]?(?:{SAID_PART}の?)?{SAID_CLOCK}(?!まで|から))?")
SAID_DATED = re.compile(rf"(?<!\d)(?:{SAID_DAY}[のは、]?)?(?:{SAID_PART}の?)?(?:{SAID_CLOCK}|正午)(?!間)")
# 「疲れたから 9 時まで」「仕込むから 7 時まで」の「から」は、理由である。
SAID_UNKNOWN_START = re.compile(rf"(?<!\d時)(?<!\d\s時)(?<!時半)(?<!\d分)(?<!いま)(?<!今)(?<!これ)(?<!さっき)(?:(?<=[くぐ]らい)|(?<![うくぐすつぬぶむるたいだ]))から[、\s]*(?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK}まで\Z")
# 同じ意味の書き方を、発言を読む前に 1 つにそろえる。下のほかの規則が書き方を 1 つずつ許すと、許し忘れた規則が、違う期間を添える。頼みの言い方を変えた 32,582 文で、
# 「9:00から」「9時ごろから」「9時からずっと」「9時〜11時」などの約 900 文が、いまから始まる頼みになっていた。
SAID_LAST = rf"(?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK}"
PLAINLY = [(re.compile(pattern), plain) for pattern, plain in [
    (r"(?<![\d:])(\d{1,2}):([0-5]\d)(?![\d:])", lambda match: f"{match[1]}時" + {"00": "", "30": "半"}.get(match[2], f"{match[2]}分")),
    (r"(?:(?<![ぁ-ん])|(?<=から))あす(?=[のは、朝昼夜夕午\d])", "明日"),
    # 「明日の午前 1 時」と「明日の夜中の 1 時」は、違う日である。
    (r"午前の?\s*(?=(?:[4-9]|1[01])時)", "朝の"),
    # 「授業が終わるころから」の「ころ」を除くと、「終わるから」になり、理由と区別できない。
    (r"(?:(?<![るた])(?:ごろ|(?<!と)ころ|頃|くらい|ぐらい|あたり|ちょうど|きっかり|(?<=[時分半])(?:過ぎ|すぎ|前))(?=から|[〜~])"
     r"|(?:ごろ|(?<!と)ころ|頃|くらい|ぐらい|あたり|ちょうど|きっかり|(?<=[時分半])(?:過ぎ|すぎ|前))(?=まで|の間))", ""),
    (rf"({SAID_CLOCK})\s*[〜~–-]\s*(?={SAID_LAST})", r"\1から"),
    (rf"(?<![うくぐすつぬぶむるたいだ])から(?:は|ずっと|、|\s)+(?={SAID_LAST}(?:まで|の間|、|\Z))", "から"),
    (rf"(?<=から)今日の(?={SAID_CLOCK}まで)", ""),
    # 「明日は静かにしてて。9 時から 11 時まで」の 9 時は、明日のことである。
    (rf"(?:\A|(?<=[、。\s]))({SAID_DAY})[は、]*((?:静かに|話しかけ|黙)[^、。\d]*?[、。]?)\s*(?={SAID_START}(?:から|まで))(?!{SAID_DAY})", r"\2\1の"),
    (rf"((?:{SAID_DAY}の?)?(?:{SAID_PART}の?)?{SAID_CLOCK}から)、?((?:静かに|話しかけ|黙)[^、。]*[、。])\s*(?={SAID_LAST}まで)", r"\2\1"),
    (rf"((?:{SAID_CLOCK}|{SAID_PART})から{SAID_LAST})(?=は|[とや][、\s]*{SAID_LAST}|、|静かに|話しかけ|黙|\Z)", r"\1まで"),
    (rf"(から{SAID_LAST})の(?:間|あいだ)", r"\1まで"),
    (r"まで(?:ずっと|の間)", "まで"),
    (r"からずっと(?=\d+(?:時間|分))", "から"),
]]
# 発言の中の、日、時間帯、時刻。
SAID_TIME = re.compile(rf"(?:({SAID_DAY})[のは、]?\s*)?(?:({SAID_PART})の?\s*)?({SAID_CLOCK}|正午)(?![間〇一二三四五六七八九十])|(?:({SAID_DAY})[のは、]?)?({SAID_PART})(?=から|まで)")
SAID_DAY_ALONE = re.compile(rf"{SAID_DAY}|来週|週末")
# 「昼寝」「夜ごはん」「夜更かし」「夜勤明け」は、時間帯ではない。
SAID_PART_ALONE = re.compile(rf"(?:{SAID_PART}|午前|早朝|明け方)(?!寝|休み|ご|食|更|間|勤)")
PART_HOURS = [("午前", 5, 11), ("朝", 5, 11), ("明け方", 3, 6), ("午後", 12, 18), ("昼", 11, 16), ("夕方", 15, 19), ("夜中", 0, 4), ("深夜", 0, 4), ("夜", 18, 23), ("晩", 18, 23)]
# 「明日は朝が早いから」と「明日は朝からバイトだから」の朝は、頼みの時刻を決めない。
SAID_WHEN = re.compile(rf"(?:({SAID_DAY_ALONE.pattern})[のは、]?)?({SAID_PART_ALONE.pattern})(?!(?:が|は)?早|から)|({SAID_DAY_ALONE.pattern})")
SAID_FOR_HOURS = re.compile(rf"{SAID_CLOCK}(?:から(?:の|、)?\d{{1,2}}(?:時間|分)|台)")
SAID_FROM_NOW = re.compile(rf"(?:やっぱり?|今日は?|今夜は?|今から|いまから|これから|[、\s])*{SAID_TIME.pattern}")
# 「そのあと作業する」「そしたら寝る」「7 時になったら話していいよ」は、静かにし始める出来事ではない。
# 「30 分後に会議だから、5 時まで」の 30 分後は、静かにし始める時刻ではないので、終わりの時刻が続くときだけにする。
SAID_IN_A_WHILE = re.compile(rf"(?:あと|今から|いまから)?\s*(?=\d)(?:(\d+)時間(半)?)?(?:(\d+)分)?(?:くらい|ぐらい|ほど)?(?:(?:し|たっ|経っ)(?:たら|てから)|後(?:から|に)?)[、\s]*({SAID_LAST})まで")
# 「よかったら」「可能だったら」「できたら」「気が向いたら」は、頼みを和らげる言い方で、出来事ではない。
SAID_LATER = re.compile(r"(?<!そし)(?<!時になっ)(?<!よかっ)(?<!良かっ)(?<!なかっ)(?<!しかっ)(?<!だっ)(?<!向い)(?<!っとし)(?<!しかし)(?<!思っ)(?<!\Aでき)(?<![。、]でき)(?<!もしでき)[ただ]ら|(?<![そこ])[のた](?:あと|後)(?!だ)|次第")
# 頼みとは別の節で言う、用事の日か時間帯。
SAID_PAST_WHEN = re.compile(rf"(?:昨日|きのう|おととい|一昨日|昨|先週)の?{SAID_PART_ALONE.pattern}")
SAID_ERRAND_WHEN = re.compile(rf"(?!今日|今夜)(?:{SAID_DAY_ALONE.pattern})|{SAID_PART_ALONE.pattern}")
# 理由と文の切れ目。
SAID_BREAK = re.compile(r"から|ので(?![ぁ-ん])|けど|んだ(?=[、。よねけし])|なの|[。！!？?\n]")
SAID_BETWEEN = re.compile(rf"({SAID_CLOCK}から)([^。！!？?\n\d]{{1,12}})({SAID_CLOCK}まで)")
# 時刻のあとの「まで」。「3 時ちょっと過ぎまで」のように、あいだに言葉が入ることがある。
SAID_TO = re.compile(r"(?:(?!から)[^、。\d]){0,8}?まで")
# 「9 時ちょうどぐらいから」「9 時からなんだけど」のように、始まりを言う「から」。「9 時に起きたから」「夜遅かったから」は、理由である。どちらか
# 決まらないときは、始まりとみなす。節が長くなり、使っていない時刻が残るので、期間を断定しない。
SAID_START_FROM = re.compile(rf"(?:{SAID_CLOCK}(?![にがを]|まで)(?:(?!から)[^、。]){{0,8}}?|(?:{SAID_PART_ALONE.pattern})(?:(?!から)[^にがはをでのへと、。]){{0,8}}?)(?<![っいてしき]た)(?<![早遅しなむたさ]い)から(?:(?:なん)?だ?けど|なんだ|なので)?\Z|(?:{SAID_DAY}|{SAID_PART}|午前)中?(?:の(?:こと|話))?(?:なんだ|だ|です)?(?:けど)?\Z")
SAID_QUIET_FROM = re.compile(rf"から(?:は|、)*(?:{SAID_LAST}まで)?(?:は|、)*(?:静かに|話しかけ|黙)")
SAID_OTHER_START = re.compile(rf"{SAID_QUIET_FROM.pattern}|から(?!(?:(?!から)[^、。！!？?\n])*(?:た|てて)|[、\s]*{SAID_LAST}まで)")
# 「明日 5 時起きだから」の 5 時は、次に来る 17 時ではなく、朝である。
SAID_WAKE_AT = re.compile(r"(?<!\d)(?<!夕方)(?<!夕方の)(?<!午後)(?<!午後の)(?:[4-9]|1[01])\s?時(?:半|\d+分)?に?起き")
# 「疲れたから」のように、理由を言う「から」の前。
SAID_REASON = re.compile(r"(?:[うくぐすつぬぶむるたいだ]|いま|今|これ|さっき)\Z")
SAID_EVERY = re.compile("毎|いつも|ずっと|平日|普段|ふだん")
SAID_SPLIT = re.compile("|".join([SAID_BREAK.pattern, SAID_EVERY.pattern, SAID_DAY, SAID_PART, "[日曜]"]))
SAID_EVERY_DAY = re.compile("毎|いつも|平日|普段|ふだん")
SAID_TOMORROW = re.compile("(?:明日|あした)(?:の.{0,6}(?:\\d|朝|昼|夕方|夜)|[、は]?(?:朝|昼|夕方|夜).{0,3}(?:から|まで)|は.{0,3}(?:一日|1日|ずっと|静か))")
SAID_WHOLE_TOMORROW = re.compile("\\A(?!.*(?:まで|\\d\\s*時)).*(?:明日|あした)は.{0,3}(?:一日|1日)", re.S)
# 登録した頼みがあるときの、「やっぱり 9 時までにしてくれる？」のような短い発言。
SAID_AGAIN = re.compile(r"\A.{0,20}(?:まで|からは).{0,12}\Z")
# 毎日の時間帯の言い直しとみなす間。毎日の時間帯は消えないので、いつまでも言い直しとみなすと、関係の無い頼みにも添える。
DAILY_AGAIN = timedelta(hours=1)


def written(at: datetime, day: bool = True) -> str:
    """quiet_from と quiet_until に書くと、at を指す言葉。"""
    return (f"{at.day}日の" if day else "") + ("朝の" if 0 < at.hour < 12 else "昼の" if at.hour == 12 else "") + f"{at.hour}:{at:%M}"


def read(at: datetime, now: datetime) -> str:
    days = (at.date() - now.date()).days
    return f"{['今日', '明日', 'あさって'][days] if days < 3 else f'{at.month}月{at.day}日'}の {at:%H:%M}"


def revision_note(word: str, now: datetime) -> str:
    """「明日の朝まで」のあとの「やっぱり 9 時まで」に添える、言い直しのときと、新しい頼みのときの書き方。

    言い直しかどうかは、会話を読まないと決まらないので、Claude が選ぶ。次に来る時刻だけを添えると、今夜の 21 時を登録し、利用者が寝ている間に
    話しかける（2026-12-26 のレビューで 12 件中 12 件）。
    """
    data = load()
    periods = [p for p in data["periods"] if p["until"] > now.strftime(FORMAT)]
    if not (made := [r for r in periods + data["daily"] if r.get("made")]):
        return ""
    last = sorted(made, key=lambda record: record["made"])[-1]
    if last.get("open"):
        return ""  # 「今日は」のように、終わりを言われていない期間には、言い直す時刻が無い。
    daily = len(last["until"]) == 5
    if daily and datetime.strptime(last["made"], FORMAT).replace(tzinfo=JST) < now - DAILY_AGAIN:
        return ""
    # 毎日の時間帯は、次に来る回で計算する。
    start = meant(written(datetime.strptime(last["from"], TIME_FORMAT), day=False), now, now) if daily else datetime.strptime(last["from"], FORMAT).replace(tzinfo=JST)
    until = meant(written(datetime.strptime(last["until"], TIME_FORMAT), day=False), start, now) if daily else datetime.strptime(last["until"], FORMAT).replace(tzinfo=JST)
    morning = now.replace(hour=DAY_STARTS_AT, minute=0, second=0, microsecond=0)
    # 「朝まで」は、5:00 までと登録することがある。
    tonight = start <= now and until < (morning if now < morning else morning + timedelta(days=1))
    _, part, hour, minute = spoken(word)
    near = [until.replace(hour=hour, minute=minute) + n * cycle(None, part) for n in range(-2, 3)]
    # 言い直した終わりは、前の終わりにいちばん近い、その時刻とみなす。今夜までの頼みなら、今日のうちの時刻から選ぶ。
    near = [at for at in near if at > max(start, now) and (not tonight or at.date() == now.date())]
    if not near:
        return ""
    again = min(near, key=lambda at: (abs(at - until), -at.timestamp()))
    new = meant(word, now, now)
    # 中断した期間への「やっぱり 11 時まで静かにして」も、いまからの頼みである。別の頼みの書き方も添えると、「わかった。」のあとに約 4 秒の間が空いた（2027-01-02 の再生）。
    if (start <= now or last.get("paused") and re.search(QUIET_WORDS, heard_plainly())) and again == new:
        return ""
    if daily:
        how = f"daily を true、quiet_from を {written(start, day=False)}、quiet_until を {written(again, day=False)} にする。毎日 {start:%H:%M} から {again:%H:%M} まで登録される"
        before = f"毎日 {start:%H:%M} から {until:%H:%M} まで"
    elif start > now:
        how = f"quiet_from を {written(start)}、quiet_until を {written(again)} にする。{read(start, now)} から {read(again, now)} まで登録される"
        before = f"{read(start, now)} から {read(until, now)} まで"
    else:
        how = f"quiet_until を {written(again)} にして、quiet_from は省く。{read(again, now)} まで登録される"
        before = f"{read(until, now)} まで"
    return (f"いまは {now:%H:%M}。利用者の前の頼みで、{before}静かにする登録がある。「{word}」が、その頼みの終わりの時刻の言い直しなら、{how}。"
            f"いまから静かにする、別の新しい頼みなら、quiet_until を {word} にして、quiet_from は省く。{read(new, now)} まで登録される。")


def errand_day(heard: str, found: re.Match) -> str | None:
    """「明日は休みだから、朝の 9 時まで」の「明日」のように、時刻に付けずに、前の節で言った用事の日。「明日、話しかけないで。」の日は、頼みの日である。"""
    *before, last = re.split("から|ので|けど|んだ|なの|[。！!？?\n]", heard[:found.start()])
    if SAID_OTHER_DAY.search(last + heard[found.start():]):
        return None
    clause = next((part for part in before if SAID_OTHER_DAY.search(part)), "")
    return SAID_OTHER_DAY.search(clause)[0] if clause and not SAID_QUIET.search(clause) else None


def range_note(words: str, first: str, last: str, now: datetime, once: str = "1 回だけの頼み") -> str:
    """範囲を言う 1 回だけの頼みに添える、登録される始まりと終わり。

    添えないと、18 時の「8 時から 10 時まで」や、「夕方から 9 時まで」に「朝の」を足して、次の朝に登録することがある。
    """
    start = coming(first, last, now)
    when = f"次に来る{read(start, now)} から {read(meant(last, start, now), now)} まで" if start else f"もう始まっていて、{read(meant(last, now, now), now)} まで"
    # 過ぎた時刻を書かせると、話し始めが約 0.3 秒遅れる（2026-12-26 の再生）。
    write = f"quiet_from には {first}、" if start else "quiet_from は省き、"
    return f"いまは {now:%H:%M}。{once}なら、「{words}」は、{when}。{write}quiet_until には {last} と書く。"


def errand_note(words: str, first: str, last: str, errand: str, now: datetime) -> str:
    """用事の日を言ってから、朝か夜かだけを付けて範囲を頼む発言に添える文。

    「明日テストだから、夜の 7 時から 10 時まで」は今日の頼みで、「明日は面接だから、昼の 2 時から 4 時まで」は明日の頼みである。昼の頼みに今日の計算だけを
    添えると、今日に登録することがあり、夜の頼みに両方の日の計算を添えると、明日に登録することがある（2026-12-26 の再生）。昼の頼みがどちらの日かは、
    Claude が決める。
    """
    if re.match(r"(?:夕方|夜|晩|今夜|今晩)の?\d", first):
        return range_note(words, first, last, now)
    first = in_digits(first)

    def span(first: str) -> str:
        start = coming(first, last, now) or now
        return f"{read(start, now)} から {read(meant(last, start, now), now)} まで（quiet_from {first}、quiet_until {last}）"

    return f"いまは {now:%H:%M}。「{words}」は、次に来る時刻なら {span(first)}、{errand}のことなら {span(f'{errand}の{first}')}。"


def said_when(words: str) -> tuple[str, str]:
    """最後に言った日と時間帯。「昨日の夜は遅かったの。明日の朝は会議だから」の日と時間帯は、明日の朝である。"""
    *_, last = [(match[1] or match[3] or "", match[2] or "") for match in SAID_WHEN.finditer(SAID_PAST_WHEN.sub("", words))] or [("", "")]
    return last


def in_part(clause: str, part: str) -> bool:
    """「明日は朝が早いから、2 時から 5 時まで」の 2 時は、朝の時刻ではないので、朝のことを頼んでいない。"""
    first, last = next(((low, high) for name, low, high in PART_HOURS if part and name in part), (0, 24))
    clock = next((time[3] for time in SAID_TIME.finditer(clause) if time[3]), "")
    hour = re.match(r"\d+", clock)
    return not hour or any(first <= (int(hour[0]) + noon) % 24 <= last for noon in ((0, 12) if int(hour[0]) <= 12 else (0,)))


def both_note(heard: str, day: str, part: str, now: datetime) -> str:
    """「明日の夜は飲み会だから、8 時から 10 時まで」のように、用事の日の頼みとも、次に来る時刻の頼みとも取れる範囲に、両方の計算を添える。"""
    # 「明日の朝なんだけど、9 時からえっと 11 時まで」にも、間に言葉が無いときと同じ計算を添える。
    if part:
        heard = SAID_BETWEEN.sub(lambda match: match[0] if SAID_SPLIT.search(match[2]) else match[1] + match[3], heard)
    found = SAID_ANY_RANGE.search(heard)
    if not found or found[1] and (found[1] != "今日" or day not in (None, "", "今日")) or SAID_EVERY.search(heard) or len(SAID_TIME.findall(heard)) != 2 or day and not re.fullmatch(SAID_DAY, day):
        return ""
    first, last = found.groups()[1:]
    clock = re.sub(rf"\A{SAID_PART}の?", "", first)
    if not clock or clock != first and part not in first:
        return ""
    when = "の".join(filter(None, ["" if day == "今日" else day, part]))
    that = "の".join(filter(None, ["" if day == "今日" else day, {"午前": "朝", "早朝": "朝", "明け方": "朝"}.get(part, part), clock]))
    start, near = coming(that, last, now), coming(first, last, now)
    if not start:
        return ""
    if start == near:
        return range_note(found[0], that, last, now)
    soon = f"{read(near, now)} から {read(meant(last, near, now), now)} まで（quiet_from {first}、quiet_until {last}）" if near else f"もう始まっていて、{read(meant(last, now, now), now)} まで（quiet_from は省き、quiet_until {last}）"
    # 「朝ドラの録画を見るから、10 時から 11 時まで」の「朝」は、用事の時間帯ではないことが多い。両方の期間を並べると、話し始めが約 1.5 秒遅れ、翌朝に登録する。
    # 熟語の字を並べて除く案では、挙げていない「朝ドラ」が残った。どちらかを基本と書く案でも、24 件に 5 件以上を翌朝に登録した（2026-12-27 の再生）。
    if not day and near and re.search(rf"{part}の?[^はがにをで、。\s\d]{{1,8}}の[^はがにをで、。\s\d]{{1,8}}を", heard[:found.start()]):
        return range_note(found[0], first, last, now)
    if not day and re.search(rf"{part}[一-龠ァ-ヶ]", heard[:found.start()]):
        return listed_note()
    if not day or day == "今日":
        return f"いまは {now:%H:%M}。「{found[0]}」は、{when}のことなら {read(start, now)} から {read(meant(last, start, now), now)} まで（quiet_from {that}、quiet_until {last}）、次に来る時刻なら {soon}。"
    then = f"{read(start, now)} から {read(meant(last, start, now), now)} まで（quiet_from {that}、quiet_until {last}）"
    # 「金曜の飲み会、7 時から 9 時まで」を朝の 7 時と計算して添えると、20 件に 7 件を朝に登録し、話し始めも遅れる。朝と夜の両方の計算を添えると、
    # 「あさっての発表、8 時から 10 時まで練習するね」の話し始めが約 1 秒遅れる（2026-12-27 の再生）。
    if not part and 6 <= start.hour < 12 and re.search(rf"{day}の[^はがにをで、。\s\d]{{1,8}}[、。]", heard[:found.start()]):
        return listed_note()
    if first != clock and near:
        # 夜の時刻は、言葉を書き写させると、書き方を考えて、備える頼み（「明日は受験だから、夜の 7 時から」）の話し始めが遅れる（2026-12-26 の再生）。
        soon, then = [f"{read(at, now)} から {read(end, now)} まで（quiet_from {at.strftime(FORMAT)}、quiet_until {end.strftime(FORMAT)}）"
                      for at in (near, start) for end in [meant(last, at, now)]]
        return f"いまは {now:%H:%M}。1 回だけの頼みなら、「{found[0]}」は {soon}。{when}の用事の間に静かにする頼みなら {then}。迷わず選び、すぐに登録する。"
    # 並べるだけだと、どちらかを考えて話し始めが約 1 秒遅れるので、基本と例外に分けて書く。基本を次に来る時刻にすると、「明日は早番だから、8 時から」を
    # 明日の 8:00 から登録しやすい（2026-12-26 の再生）。
    if first == clock:
        choice = f"{then}。ただし、早起き、試験、荷造りのように、{when}に備えて早く寝たり、準備したりする頼みなら、{soon}。"
    else:
        choice = f"{soon}。ただし、会議、来客、通話、集まりのように、{when}の用事の間に静かにする頼みなら、{then}。"
    return f"いまは {now:%H:%M}。「{found[0]}」は、{choice}どちらかを迷わず選び、すぐに登録する。"


ASKING_TAIL = (r"(?:[ねよなーぇぁっ〜]*(?:[。、！!？?\s\d]|\Z)|(?:は)?[ねよ]|ほし|欲し|くれ(?:る|ない(?!の|ん)|ま|れ|よ|たら|ると|ん|[。、！!？?]|\Z)|もら(?:え|い(?:た|ま)|って(?:も)?(?:い|大))"
               r"|ちょうだい|頂戴|くだ|下さ|お願い|おねがい|いただ|頂|よろしく|頼む)")
SAID_DAYS_AFTER = re.compile(r"(?<!\d)(\d{1,2})(日|週間)後")
# 静かにする頼みの言い方。「9 時まで静かにしててくれてありがとう」「10 時まで話しかけていいよ」「静かにしてたの、えらいね」のような、頼みではない言い方を
# 1 つずつ除くと、挙げていない言い方に登録の計算を添える。頼みの言い方は少ないので、そちらを書く。
SAID_ASKING = re.compile("|".join([
    rf"(?:静かに|しずかに|黙|そっと|一人に|ひとりに|(?:放|ほ)っ(?:と|てお))[^。、！!？?]{{0,8}}?(?<!くれ)(?<![てで]っ)[てで](?:て|おいて|といて|いて)?{ASKING_TAIL}",
    rf"(?:話しかけ|はなしかけ|話さ|声.?かけ|邪魔|うるさく|起こさ)[^。、！!？?]{{0,6}}?(?:ないで(?:て|おいて|いて)?{ASKING_TAIL}|ないように|ずに(?:い|お))",
    r"(?:静か|しずか)に(?:ね|お願い|おねがい|頼む|よろしく|[。、！!\s]|\Z)|(?:静か|しずか)に(?:したい|しなさい|するように|しといて)",
    r"(?:寝かせて|[さかたなまらわ]せて)(?=[。、！!ねよほ]|く(?!れ[てた])|\Z)|\A.{0,12}まで.{0,4}\Z|まで(?:に|で)?(?:して|お願い|おねがい|延ば|のば|続け)",
    # 「6 時からは話しかけていいよ」は、6 時まで静かにする頼みである。
    r"(?:(?<=[くぐ]らい)|(?<![うくぐすつぬぶむるたいだ]))から(?:(?!まで)[^。]){0,8}(?:話し|話しかけ|声.?かけ)て|(?:話しかけ|声.?かけ)[^。、]{0,5}のは[^。]*から",
]))


def heard_plainly() -> str:
    """いま返事をしている発言から、終わった範囲を除き、時刻の書き方をそろえたもの。"""
    words = normalized(said)
    for pattern, plain in PLAINLY:
        words = pattern.sub(plain, words)
    return SAID_PAST_RANGE.sub("", words)


def asks_quiet(heard: str) -> bool:
    return any(SAID_QUIET.search(part) and ("ないで" in part or not SAID_TOLD.search(part)) for part in re.split("(?<=[。！!？?\n])", heard))


# 静かにしていることへの、お礼や感想。「静かにしててくれると助かる」は頼みである。
SAID_THANKS = re.compile("ありがと|ありがた|有難|有り難|サンキュ|感謝|感動|助か|たすか|[嬉うれ]し|えら[いか]|偉い|優し|やさし|さすが|すご[いく]|ナイス|どうも|おかげ|いい子|よかった|良かった|快適|落ち着[くい]|ほっと[すし]|安心|最高|好き|気が利|集中でき|おつかれ|お疲れ|進んだ|終わった|捗|はかど")
SAID_KEPT = re.compile(r"(?:くれ|くださっ|下さっ)て(?!ほし|も|ね|いい|良い|大丈夫|[いる]*(?:と|たら|ば))|(?:もらっ|もらえ)て(?=[^。]*(?:ありがと|た))(?!も|いい|良い|大丈夫|から)|くださり"
                       r"|(?:くれ|もらっ|もらえ|くださっ|下さっ)(?:た(?:の(?!が)|から|ん|こと|お|よ?ね)|る(?:の(?!が)|から|んだ(?!った)|なんて|ところ))|いただ(?:き|いて)(?!ま[すせ]|たい|け|も|いい|よろし)"
                       r"|(?<!くれ)[てで](?:い)?(?:た|る)(?:の(?!が|を)|から|ん)|[てで](?=[、\s]*(?:ありがと|サンキュ|えら[いか]))|なかった(?:の|から|ね)|おかげ")
# お礼に続けて、新しく頼む言い方。これがあれば聞き返さない。
SAID_ANEW = re.compile(r"[今本]日も|今夜|今晩|明日|あした|あす|毎日|毎晩|毎朝|いまから|今から|これから|あと\d|もう(?:少し|しばらく|ちょっと)|延長|そのまま|そうして|そのように|同じ|みたいに|ほう|方が|けど|頼[むん]|よろしく|(?:お願い|おねがい)(?!どおり|通り|した)")

# お礼のあとにあるときだけ、新しい頼みとみなす言い方。「いつも静かにしてくれてありがとう」は、お礼である。
SAID_MORE = re.compile(r"続け|つづけ|変え|変更|[延伸の]ば|もうちょい|すこし|少し|ほど|あと[半\d一二三四五六七八九十少]|もう[\d一二三四五六七八九十]|また(?:し|や|お)|こうして|いつも|ずっと|平日|曜も|来週|(?:午前|午後|朝|昼|夜|夕方|次)も|次回|引き続き|ひきつづき|このまま|もっと|まだ|じゃあ|しばらく|[そこ]れで|がいい|\d\s*時(?:ね|に?して|が|で)|\d\s*(?:分|時間)")


def only_thanks(heard: str) -> bool:
    """静かにすることを言う文が、どれもお礼か感想か。「昨日はありがとう。今日も 3 時まで静かにしてね」は、2 文目が頼みなので違う。"""
    about = [part for part in re.split("(?<=[。！!？?\n])", heard) if SAID_QUIET.search(part) or re.search(rf"{SAID_CLOCK}(?:まで|も)", part) and not SAID_TOLD.search(part)]
    if not about or not SAID_THANKS.search(heard) or SAID_ANEW.search(heard):
        return False
    after = heard[found.end():] if (found := SAID_KEPT.search(heard)) else ""
    # 「静かにしてくれて助かる。会議の間もね」のような、お礼に続く短い文は、お礼か、過ぎたことでなければ、新しい頼みとみなす。
    short = any(len(part) <= 12 and re.search(r"(?:も|で|て|だけ|時間|分|まで|これで)[ねよ]?[！!\s]*\Z", part) and not SAID_THANKS.search(part) and not SAID_TOLD.search(part) for part in re.split("[。、！!？?\n]", after)[1:])
    if SAID_MORE.search(after) or short:
        return False
    return all((kept := SAID_KEPT.search(part)) and not re.search(rf"{SAID_ASKING.pattern}|{SAID_CLOCK}まで|[？?]", part[kept.end():]) for part in about)


# ほかの人に言われたこと、しないといけないこと、前の頼みの確認、「10 時まで話しかけていいよ」のような話してよい時間。「会議中は 5 時まで黙ってないといけないの」は、遠回しの頼みのこともあるので、聞き返すだけにする。
SAID_TALE = re.compile(r"[^。、！!？?\n]*(?:(?:って|と|ように)[^。、]{0,6}(?:言われ|頼まれ|注意され|怒られ)|(?:って|と)(?:言った|いった|頼んだ|お願いした)(?:の(?!に)|よね|っけ|こと)|(?<!もらわ)(?<!くれ)(?:ない|なきゃ|なくちゃ|ねば)と?(?:いけな|ならな|だめ|ダメ)|約束(?:だった|してた|したよね)|まで(?:は|なら|に)?[、\s]*(?:話し|話しかけ|はなしかけ|声.?かけ)て(?:も)?(?:いい|良い|大丈夫|平気|OK|オッケー)(?:から[ねさ]?(?=[。、！!\s]|\Z))?)(?:(?!から|ので|けど|のに)[^。、！!？?\n])*")


def only_tale(heard: str) -> bool:
    """ほかの文が、覚えているかを聞く文か、過ぎたことのときだけ、話とみなす。「言われたの。だから話さないで」「約束したよね。守ってね」は、頼みである。"""
    rest = re.split("[。、！!？?\n]|(?<=の)よ|けど", SAID_TALE.sub("。", heard))
    return bool(SAID_TALE.search(heard)) and all(not part.strip() or not SAID_QUIET.search(part) and (re.search("覚えて(?:る|い|ない)", part) or SAID_TOLD.search(part)) for part in rest)


def doubtful() -> bool:
    """いまの発言が、新しい頼みかを聞き返すものか。"""
    return len(said) <= MAX_CHARS and (only_thanks(heard := heard_plainly()) or only_tale(heard))


def opening(polite: bool) -> str:
    """静かにする頼みへの返事として、relay が先に話す一言。"""
    if doubtful():
        return HEARD_POLITELY if polite else HEARD
    return ACCEPTED_POLITELY if polite else ACCEPTED


# 静かにする頼みで終わる発言。「静かにしてほしいんだけど、どうしたらいい？」「3 時から 6 時まで歌って」に「わかった」と話さないよう、終わりまで見る。
# 「3 時から 6 時までテレビを静かにして」は物のこと、「隣の人に静かにしてほしいな」は、ほかの人のことである。
SAID_QUIET_LAST = re.compile(r"まで(?:は|に)?[、\s]*(?:(?:静かに|しずかに)し|黙っ|そっと[^。、！!？?]{0,4}?|(?:話しかけ|声.?かけ|邪魔し)ない)[てで]"
                             r"(?:て|おいて|いて|ね|ください|くれる|くれない|もらえる|もらえない|ほしい(?:な|の)?|[よなー])*[。！!？?\s]*(?:おやすみ(?:なさい)?[。！!\s]*)?\Z")
SAID_TO_OTHERS = re.compile(r"(?:人|子|[妻夫弟妹兄姉父母犬猫]|家族|さん|ちゃん|くん|君|たち|達|みんな)に(?:は|も)?[^。、！!？?]*(?:静かに|しずかに|黙っ)")


def accepts_at_once() -> bool:
    """Claude の応答が始まったら、ツールの使用を待たずに opening を話してよいか。静かにする頼みで、夜中か昼かだけを Claude が選ぶ発言である。

    「明日は寝かしつけのあと会議だから 2 時から 4 時まで」は、期間を 1 つだけ添えても、ツールを使う前に 10 件中 10 件で思考し、話し始めが中央値 2.2 秒だった。
    読点と時刻だけが違う文は思考せず、0.8 秒だった（2027-01-02 の再生）。添える文では、思考するかどうかを決められない。
    """
    if len(said) > MAX_CHARS or doubtful() or not asks_quiet(heard := heard_plainly()) or not SAID_QUIET_LAST.search(heard) or SAID_TO_OTHERS.search(heard):
        return False
    # 中断した期間が残っているときの「やっぱり 11 時まで静かにして」も、話し始めが中央値 4.5 秒だった（2027-01-02 の再生）。
    if SAID_FROM_NOW.match(heard) and not re.search(r"[。！!\n]", heard.rstrip("。！! \n")):
        return True
    return bool(note := clock_note()) and note == either_note(datetime.now(JST))


# 「昨日は 3 時まで静かにしててくれてありがとう。明日もよろしく」。「明日も」のあとに、別の頼みや話が続く文は除く。
SAID_SAME = re.compile(rf"(?:({SAID_CLOCK})から)?((?:{SAID_PART}の?)?{SAID_CLOCK})まで(?=[^。]*(?:{SAID_KEPT.pattern})).*?(?:({SAID_DAY})|あす)も[、\s]*"
                       r"(?:(?:また|同じ(?:時間|時刻)?(?:で|に|ように)?|そう|静かに|どうぞ|どうか)*[、\s]*(?:よろしく|(?:お願い|おねがい)|頼む|頼んだ|頼みます|して(?:て)?(?:ほしい|欲しい|くれる)?))?"
                       r"(?:[ねよなー〜]|です|します|いたします|ください|(?:お願い|おねがい)|できる|できます|か)*[。！!？?\s]*(?:おやすみ(?:なさい)?|じゃあね|またね)?[。！!？?\s]*\Z", re.S)


# 「10 時まで話しかけていいよ」だけの発言。「明日は」「毎日」「妻に言われた」が付く文は、いまのことではない。
SAID_ALLOWED = re.compile(rf"\A(?:(?:うん|ねえ|じゃあ|今日は|今夜は|いまは|今は|あと)[、。\s]*)*((?:{SAID_PART}の?)?{SAID_CLOCK})まで(?:は|なら|に)?[、\s]*"
                          r"(?:話し|話しかけ|はなしかけ|声.?かけ)て(?:も)?(?:いい|良い|大丈夫|平気|OK|オッケー)(?:んだ|です|だ|から|[よねさ])*[。！!\s]*\Z")


def allowed_note(heard: str, now: datetime) -> str:
    """静かにしている途中で、話してよい時間を言われたときに添える、いまの登録を中断する書き方。

    何も添えないと、「10 時までは話しかけるね」と答えるのに、登録が残るので話さない（2027-01-02 の再生で 4 件中 4 件）。
    """
    if not (found := SAID_ALLOWED.search(heard)):
        return ""
    data, until = current(now), meant(found[1], now, now)
    minutes = int((until - now).total_seconds() // 60)
    if not any(active(data, now + timedelta(minutes=n)) for n in range(minutes)):
        # 登録するかを考えて、話し始めまで中央値 3.9 秒かかった（2027-01-02 の再生）。
        return f"いまは {now:%H:%M}。{read(until, now)} までに静かにする登録は無く、もともと自分から話せる。登録は要らないので、ツールを使わず、迷わず、すぐに答える。"
    return (f"いまは {now:%H:%M}。静かにする登録があるので、このままでは自分から話せない。{read(until, now)} まで話してよいと言われたので、返事の前に、quiet に resume、"
            f"quiet_until に {until.strftime(FORMAT)} と書いて登録する。そのあとは、いまの登録に戻る。")


def said_same(heard: str) -> re.Match | None:
    found = SAID_SAME.search(heard)
    if not found or found[3] == "今日" or not SAID_THANKS.search(heard):
        return None
    thanks = SAID_KEPT.search(heard, found.end(2))
    # 「話しかけてくれてありがとう」と、「明日も」の前に別の頼みがある「いまから 5 時まで静かにして。明日もよろしく」を除く。
    between = heard[thanks.end():found.start(3) if found[3] else heard.rfind("あすも")]
    quiet = re.search("静か|黙|そっと|(?:話しかけ|話さ|声.?かけ|邪魔し|起こさ)ない", heard[:thanks.end()])
    return found if quiet and not re.search(rf"{SAID_CLOCK}|{SAID_ASKING.pattern}|{QUIET_WORDS}|今日|今夜|いまから|今から", between) else None


def same_span(now: datetime) -> tuple[datetime, datetime, dict] | None:
    """「明日もよろしく」の、前の期間と同じ時刻の範囲と、前の期間。"""
    if not (found := said_same(heard_plainly())):
        return None
    _, part, hour, minute = spoken(found[2])
    target = meant(f"{found[3] or '明日'}の12時", now, now).date()
    data = current(now)
    for period in reversed([*data["past"], *(p for p in data["periods"] if p["from"] <= now.strftime(FORMAT))]):
        start, until = exactly(period["from"]), exactly(period["until"])
        if (until.hour - hour) % (24 if part or hour > 12 else 12) or until.minute != minute or found[1] and (start.hour - spoken(found[1])[2]) % 12:
            continue
        # 日付が変わってから始めた期間は、前の日の夜のことである。
        shift = timedelta(days=(target - (start - timedelta(hours=DAY_STARTS_AT)).date()).days)
        return start + shift, until + shift, period
    return None


def same_note(heard: str, now: datetime) -> str:
    """前と同じ時刻の頼みに添える、前の期間から計算した日時。前の期間が無ければ、昼か夜中かを聞かせる。

    何も添えないと、「昨日は 3 時まで」の「明日も」を、0 時から 3 時まで、0 時から 15 時まで、登録せずに聞き返す、のどれにもした（2027-01-01 の再生）。
    """
    if not (found := said_same(heard)):
        return ""
    day = found[3] or "明日"
    if same := same_span(now):
        start, until, period = same
        return (f"いまは {now:%H:%M}。前は、{period['from']} から {period['until']} まで静かにしていた。{day}も同じにする頼みなら、{read(start, now)} から {read(until, now)} まで。"
                f"quiet_from には {start.strftime(FORMAT)}、quiet_until には {until.strftime(FORMAT)} と書く。迷わず、すぐに登録する。")
    _, part, hour, _ = spoken(found[2])
    data = current(now)
    if part or hour > 12 or found[1] or data["periods"] or data["daily"]:
        return ""
    return f"いまは {now:%H:%M}。「{found[2]}」が昼か夜中（朝か夜）か、何時からかは、この発言では決まらない。{day}の頼みなら、登録せずに、何時から何時までかを、昼か夜かも含めて、すぐに短く聞く。"


def event_note(began: str, last: str, now: datetime) -> str:
    """始まりの時刻を計算できない範囲に添える、いまからではないことと、書き方。"""
    # 「7 時えっとから 9 時まで」と「2 時間後から 5 時まで」の始まりは、出来事ではない。
    if re.search(rf"{SAID_CLOCK}|\d(?:時間|分)", began):
        return ""
    return (f"いまは {now:%H:%M}。1 回だけの頼みなら、「{began}から」なので、いまからではない。quiet_from には、それがふつう始まる時刻を、数字で書き、"
            f"quiet_until には {last} とだけ書き、「朝の」などを足さない。始まりのあとに来る{last}まで登録される。")


def said_ranges() -> list[re.Match]:
    """1 度に頼まれた、いくつかの範囲。1 つか、毎日の頼みなら、空を返す。「9 時から 5 時まで仕事で、8 時から 10 時まで静かに」の仕事の時間は、頼む範囲
    ではないので、「と」などでつながるものだけを数える。"""
    heard = heard_plainly()
    found = list(SAID_ANY_RANGE.finditer(heard))
    joined = all(re.fullmatch(r"(?:と|や|も|は|、|それと|それから|あと|\s)*", heard[a.end():b.start()]) for a, b in zip(found, found[1:]))
    return found if len(found) > 1 and joined and not SAID_EVERY_DAY.search(heard) else []


def ranges_note(ranges: list[re.Match], now: datetime) -> str:
    """添えないと、最後の範囲だけを登録して、全部で静かにすると話す（2026-12-26 のレビューで 6 件中 6 件）。"""
    after, calls, times = now, [], []
    for found in ranges:
        day, clock, last = found.groups()
        first = in_digits(f"{day}の{clock}" if day else clock)
        # 日を言わない 2 つ目は、1 つ目のあとに来る時刻である。「明日の 9 時から 10 時までと、2 時から 3 時まで」の 2 時は、明日の 14 時である。
        start = coming(first, last, now) if day or after is now else meant(first, after, now)
        until = after = meant(last, start or now, now)
        calls.append(f"{len(calls) + 1} 回目は {f'quiet_from に {written(start)}、' if start else ''}quiet_until に {written(until)}")
        times.append(f"{read(start, now) if start else 'いま'} から {read(until, now)} まで")
    return f"いまは {now:%H:%M}。頼まれた範囲は {len(ranges)} つで、{'と、'.join(times)}。self_talk_set を {len(ranges)} 回使って、1 つずつ登録する。{'、'.join(calls)} と書く。"


def times_note(heard: str, now: datetime) -> str:
    """日が付いた時刻を計算した結果。どれが静かにする時刻かは、Claude が決める。

    添えないと、「金曜の 9 時から 11 時まで」を、曜日の登録はできないと断るか、日を数えるために話し始めが遅れる。
    """
    facts, words = [], []
    for found in SAID_ANY_RANGE.finditer(heard):
        day, clock, last = found.groups()
        first = in_digits(f"{day}の{clock}" if day else clock)
        start = coming(first, last, now)
        until = read(meant(last, start or now, now), now)
        facts.append(f"「{found[0]}」は、" + (f"{read(start, now)} から {until} まで" if start else f"もう始まっていて、{until} まで"))
        words += [first, last]
    rest = SAID_ANY_RANGE.sub("。", heard)
    for found in SAID_DATED.finditer(rest):
        # 「明日の昼休みから 2 時まで」の 2 時だけを取り出しても、日が決まらない。
        if not re.match(SAID_DAY, found[0]) and re.search(rf"{SAID_DAY}[^、。]*から[、\s]*\Z", rest[:found.start()]):
            continue
        word = in_digits(re.sub("[は、]", "の", found[0]))
        facts.append(f"「{found[0]}」は、{read(meant(word, now, now), now)}")
        words.append(word)
    if not any(re.match(SAID_DAY, word) for word in words):
        return ""
    return f"いまは {now:%H:%M}。発言の時刻を計算すると、{'。'.join(facts)}。どれが静かにする時刻で、どれが用事の時刻かは、発言を読んで決める。登録には、{'、'.join(dict.fromkeys(words))} のように書く。"


def clauses(heard: str) -> list[str]:
    """理由と文の切れ目で分けた節。「9 時からえっと 11 時まで」の「から」は、始まりなので、切れ目ではない。"""
    cuts = [0, *(cut.end() for cut in SAID_BREAK.finditer(heard) if not SAID_START_FROM.search(heard[:cut.end()])
                 and (cut[0] != "から" or SAID_REASON.search(heard[:cut.start()]))), len(heard)]
    return [heard[a:b] for a, b in zip(cuts, cuts[1:])]


def request_clause(heard: str) -> str:
    """終わりの時刻を言う、最後の節。"""
    ended = [part for part in clauses(heard) if any(SAID_TO.match(part, time.end()) for time in SAID_TIME.finditer(part))]
    # 「夕方から 9 時までバイトなの。目覚ましは 6 時。それまで」の「それ」は、別の節の時刻である。
    if not ended or re.search("それまで|その間", heard):
        return heard
    return next((part for part in reversed(ended) if re.search(QUIET_WORDS, part)), ended[-1])


def in_words(note: str) -> str:
    """note から、発言の言葉ではない日を除いたもの。「「9時」に「明日」は付いていない」と、計算の結果の「明日の 21:00」は、発言の「明日」を使ったことにならない。"""
    return re.sub(r"「[^」]*」に「.*?付いていない。|「[^」]*」は用事の日で、時刻の日ではない。|(?:今日|明日|あさって|\d+月\d+日)の \d\d:\d\d", "", note)


def left_out(heard: str, clause: str, note: str) -> bool:
    """頼みの時刻のうち、note が触れていない日、時刻、始まりがあるか。"""
    note = in_words(note)

    def used(word: str, alone: bool = False) -> bool:
        # 「明日の 5 時に会議があるから、5 時まで」に「明日の 5 時」だけを計算しても、頼みの 5 時は使っていない。
        return bool(re.search(rf"(?<!\d){'(?<!の)' if alone else ''}{re.escape(word)}", note))

    # 「明日の 10 時から 3 時間」の 3 が残る。
    if re.search(r"\d", SAID_TIME.sub("", clause)):
        return True
    times = list(SAID_TIME.finditer(clause))
    for time in times:
        days = [day[0] for day in SAID_DAY_ALONE.finditer(clauses(clause[:time.end()])[-1])]
        if not used(time[3] or time[5], not any(time.group(1, 2, 4))) or any(day not in note for day in days if day != "今日"):
            return True
    if any(part[0] not in note for part in SAID_PART_ALONE.finditer(clause)):
        return True
    # 「3 時からは静かにしてて。5 時まででいいよ」「10 時まで静かにしてて、8 時から」の始まりは、終わりとは別の節にある。「9 時から人が来るから、11 時まで」は、
    # 9 時からとも、いまからとも取れる。「9 時から働いて疲れたから」と「2 時から 4 時まで来客があるの」は、頼みの始まりではない。
    if any(SAID_OTHER_START.match(heard, time.end()) and not used(time[3] or time[5]) for time in SAID_TIME.finditer(heard) if time[3] or SAID_QUIET_FROM.match(heard, time.end())):
        return True
    ends = [time.start() for time in times if SAID_TO.match(clause, time.end())]
    for start in re.finditer("から", clause[:ends[-1]] if ends else ""):
        before = clause[:start.start()]
        if not SAID_REASON.search(before) and not any(time.end() == start.start() for time in times) and not used(before[-2:] + "から"):
            return True
    return False


def part_note(heard: str, clause: str, now: datetime) -> str:
    """「明日の朝なんだけど、9 時から 11 時まで」のように、時刻とは離れて言う日と時間帯に、両方の計算を添える。"""
    day, part = said_when(SAID_TIME.sub("", heard))
    return both_note(heard, day, part, now) if (day or part) and in_part(clause, part) else ""


def joined_note(heard: str, clause: str, now: datetime) -> str:
    """「9 時からえっと 11 時まで」のように、始まりと終わりのあいだに、ほかの言葉がある範囲に添える文。"""
    times = list(SAID_TIME.finditer(clause))
    if len(times) != 2 or SAID_EVERY_DAY.search(heard) or SAID_DAY_ALONE.search(heard.replace(clause, "")) or re.search(SAID_PART, heard.replace(clause, "")):
        return ""
    first, last = times
    if not clause.startswith("から", first.end()) or SAID_BREAK.search(clause[first.end() + 2:last.start()]) or not clause.startswith("まで", last.end()) or not last[3]:
        return ""
    day, part, clock = first[1] or first[4], first[2] or first[5], first[3]
    began = "の".join(filter(None, [day, part, clock]))
    return range_note(f"{first[0]}から{last[0]}まで", in_digits(began), "の".join(filter(None, last.group(1, 2, 3))), now)


# listed_note が使う。
LISTED_FOR = re.compile(r"(?:時|分|半|[:：][0-9]{2})\s*まで|時.{0,8}話して|静かに|静かで|しずかに|話しかけ|黙|そっと|邪魔")
LISTED_CLOCK = re.compile(r"(?<!\d)((2[0-4]|1\d|\d)\s*(?::([0-5]\d)|時(?!間)(?:(半)|\s*([0-5]?\d)\s*分)?))\s*(から|まで)?")
LISTED_WHICH = re.compile(r"(?:朝|昼|夕方|夜|晩|夜中|深夜|午前|午後|明日|あした|明後日|あさって|翌日|曜日?|\d日)[のは、]?\s*\Z")


# 「3 日後」「2 日間」「あと 5 日」「1 日中」は、日付ではない。「この前の土曜」は過ぎた日で、「明日の深夜」は夜中と決まっている。
EITHER_DAY = re.compile(rf"(?<!この前の)(?<!こないだの)(?<!先週の)(?<!\d)(?!\d+日(?:間|前|後|目|ぶり|中|寝|\d食|あと)|(?<=あと)\d)(?:\d{{1,2}}月)?{SAID_DAY}(?!(?<=曜)日)"
                        r"(?![のは、]?(?:深夜|夜中|(?:夜|晩)(?![通勤明更遅ご食会行景])))")

# 「4 時起き」「4 時に起きる」「4 時に目覚まし」の時刻は、静かにする範囲ではない。
SAID_WAKING = re.compile(r"\s*(?:くらい|ぐらい|ごろ|ころ|頃)?に?(?:は|も)?(?:起き|起こ|起床|早起き|目覚|アラーム)")

# 「3 日後に試験だったけど延期になったから」には、用事が無い。
SAID_CALLED_OFF = re.compile(rf"だったけど(?:(?!{SAID_DAY})[^。])*?(?:延期|中止|キャンセル|[な無]くな)(?:に?なっ)?(?:し?[たて])?(?:から|ので|んだ|の)?[、。\s]*(?=\d)")
SAID_TO_DO = re.compile(r"\d\s*(?:時半?|分)まで[^。]*?(?:ミュート|サイレント|スリープ|大人しく|おとなしく|しゃべ|喋|(?<![もにと])話さ|よろしく|(?:お願い|おねがい)(?!され|した))"
                        rf"|(?:から|ので)[、\s]*{SAID_CLOCK}から[、\s]*{SAID_CLOCK}まで[。！!\s]*\Z")

# 「元旦那」「地元日野」「あすみ」は、日ではない。後ろに助詞、漢字、読点が続くものだけを日とみなす。「退院の 3 日後」「ワクチンの翌日」は、いつから数えるかが
# 分からず、「去年の大晦日」は過ぎた日である。
AS_DAY = r"(?=[はもにのがで、。\s]|だ|な(?:の|ん)|から(?![^。]*(?:て(?:い)?な|熱|続))|まで|\Z)"
DAYS_AFTER = r"(\d{1,2})(日|週間)(?:後|あと(?=[にのはで、]))"
SAID_DATES = [(re.compile(pattern), plain) for pattern, plain in [
    (r"(?<!去年の)(?<!昨年の)(?<!前の)(?:大晦日|大みそか|おおみそか)(?!の話)(?!みたい|っぽ|並|から[^。]*(?:て(?:い)?な|熱|続))", "12月31日"),
    (rf"(?<!去年の)(?<!昨年の)(?<![一-龥])(?:元日|元旦)(?:{AS_DAY}|(?=撮影|会議|仕事|出勤|来客|親戚|旅行|用事|朝|午後))", "1月1日"),
    (rf"(?:(?<![ぁ-んァ-ヶ])|(?<=ねえ)|(?<=でも)|(?<=じゃあ)|(?<=えっと)|(?<=実は)|(?<=影が)|(?<=議が)|(?<=事が)|(?<=験が)|(?<=のが))あす(?:{AS_DAY}|(?=(?![美香菜奈花華])[一-龥\d]))", "明日"),
    (r"(?:(?<=また)|(?<![のた]))(?:翌日|次の日)(?!曜|配送|に残)", "明日"),
]]
KANJI_DAYS = re.compile(r"(?<![一-龥])[一二三四五六七八九十]+(?=日(?:後|あと)|週間(?:後|あと)|月の?[一二三四五六七八九十\d]+日)|(?:(?<=月)|(?<=月の))[一二三四五六七八九十]+(?=日)"
                        r"|(?<![一-龥])[二三]?十[一二三四五六七八九]?(?=日(?:[はが]|に(?!一|1)))")


def days_later(count: str, unit: str, base: datetime) -> str:
    at = base + timedelta(days=int(count) * (7 if unit == "週間" else 1))
    return f"{at.month}月{at.day}日"


def joined_days(heard: str, now: datetime) -> str:
    """「2 月の 15 日」「明日の翌日」「土曜の 3 日後」を、1 つの日に直す。分けて読むと、「15 日」「明日」「土曜」が用事の日になる。"""
    heard = KANJI_DAYS.sub(lambda match: KANJI_NUMBERS.get(match[0], match[0]), heard)
    heard = re.sub(r"(\d{1,2}月)の(?=\d{1,2}日)", r"\1", heard)
    after = rf"(?={DAYS_AFTER}|翌日|次の日(?!曜))"
    heard = re.sub(rf"(?:大晦日|大みそか)の{after}", "12月31日の", re.sub(rf"(?:元日|元旦)の{after}", "1月1日の", heard))
    heard = re.sub(rf"(?<!この前の)(?<!先週の)((?:\d{{1,2}}月)?{SAID_DAY})の(?:翌日|次の日)(?!曜)", r"\1の1日後", heard)
    return re.sub(rf"((?:\d{{1,2}}月)?{SAID_DAY})の{DAYS_AFTER}", lambda match: days_later(match[2], match[3], meant(f"{match[1]}の12時", now, now)), heard)


def dated(heard: str, now: datetime) -> str:
    """「3 日後」「2 週間後」「大晦日」「元日」「あす」を、日付か「明日」に直す。"""
    for pattern, plain in SAID_DATES:
        heard = pattern.sub(plain, heard)
    return re.sub(rf"(?:(?<=また)|(?<=今度の)|(?<![のた\d])){DAYS_AFTER}", lambda match: days_later(match[1], match[2], now), heard)


def either_span(now: datetime) -> tuple[datetime, datetime, datetime, datetime] | None:
    """夜に言う「明日は撮影だから、3 時から 6 時まで」の、用事の日の昼の範囲と、次に来る夜中の範囲。どちらの頼みかは、Claude が選ぶ。

    昼と決めると、「明日は休みだから夜更かしする。2 時から 6 時まで」を翌日の 14 時から登録する。夜中のことだと分かる言葉を並べて除く案では、
    「今夜はありがとう。明日は撮影だから」「昨日は眠れなくて疲れた。明日は会議だから」を夜中に登録し、並べていない「おやすみ」「オールする」が残った
    （2027-01-01 のレビュー）。
    """
    def days_in(text: str) -> set[str]:
        # 「12 月 27 日は」を 28 日に言うと、過ぎた日のことである。「27 日は」は、来月のこともある。
        found = [day for day in EITHER_DAY.finditer(text) if not ("月" in day[0] and "日" in day[0] and SAID_DATE.match(day[0]) and gone(day, now))]
        return {day[0] for day in found} - {"今日", f"{now.day}日", f"{now.month}月{now.day}日"}

    try:
        heard = joined_days(heard_plainly(), now)
    except ValueError:
        return None
    # 「3 日後に試験だから明日は模試」の用事の日は、明日である。
    if not days_in(heard):
        heard = dated(heard, now)
    clocks = [clock for clock in LISTED_CLOCK.finditer(heard) if clock[6] or not SAID_WAKING.match(heard, clock.end())]
    days = days_in(heard)
    if now.hour < DAY_STARTS_AT or len(clocks) != 2 or [clock[6] for clock in clocks] != ["から", "まで"] or not days:
        return None
    if SAID_EVERY_DAY.search(heard.replace("毎週", "")) or SAID_CALLED_OFF.search(heard) or any(gone(date, now) and re.match(r"[^。]*?(?:だった|た(?:[のしよね。、]|から|けど|ん))", heard[date.end():]) for date in SAID_DATE.finditer(heard)):
        return None
    if not 1 <= int(clocks[0][2]) <= 5 or any(LISTED_WHICH.search(heard[:clock.start()]) for clock in clocks):
        return None
    first, last = clocks[0][1], clocks[1][1]
    night = meant(first, now, now)
    try:
        starts = {meant(f"{day}の{first}", now, now) for day in days}
    except ValueError:
        return None  # 「45 日」のような、無い日付である。
    if len(starts) != 1:
        return None
    start = starts.pop()
    if night.hour > 5 or start.date() == now.date() or now.hour >= 12 and meant(last, now, now) < night:
        return None  # 昼に言う「3 時から」は、次に来る 15 時である。「3 時から 6 時まで」を 16 時に言うと、もう始まっている。
    dawn = meant(last, night, now)
    if SAID_TOMORROW_NIGHT.search(said_plainly := heard_plainly()) and not SAID_THEN_SLEEPS.fullmatch(said_plainly):
        # 用事の日の夜が明ける前のこと。今夜の期間を添えると、日付を直そうとして登録を 5〜7 回くり返し、「わかった。」のあとに 13 秒の間が空いた（2027-01-02 の再生）。
        later = start.date() + timedelta(days=1) - night.date()
        night, dawn = night + later, dawn + later
    return start, meant(last, start, now), night, dawn


# 「明日の試験の勉強をするから」「明日プレゼンだから資料を作る」の、いまからする準備。「明日の勉強会があるから」「明日は勉強するから」「明日は大掃除だから」は、
# 明日することなので、勉強や準備の語だけでは決めない。
READYING = r"(?:(?:勉強|準備|支度|用意|練習|予習|復習|暗記|宿題|課題|仕上げ|掃除|片付け|片づけ|荷造り|資料|原稿)[^、。も]{0,3}?(?:する|やる|しなきゃ|しないと|してる|している|したい|作る|作って|書く|書いて)(?!けど)|(?:仕上げ|片付け|片づけ|書き上げ)る(?!けど))"
SAID_READYING_NOW = re.compile(rf"(?:{SAID_DAY}|元日|大晦日|\d日後|週間後)(?:まで)?の(?:(?!午前|午後|[朝昼夕晩夜])[^、。の]{{1,8}}の{READYING}|(?:準備|支度|用意|予習|資料|原稿|宿題)を?(?:する|やる|してる|している|しなきゃ|しないと|作る|書く))"
                               rf"|(?<!休み)(?<!休日)(?<!祝日)(?<!有給)(?<!代休)(?:だから|なので|なんだ|なの|があるから|が来るから)[、。\s]*(?:今夜|今晩|いま|今)?[はも、]?(?:(?!明日|あした)[^、。]){{0,4}}?{READYING}")


# 「明日は寝かしつけのあと会議だから」の理由。「寝」を、睡眠の間の頼みと読み違えるおそれのある言い方だけに使う。
SAID_THEN = re.compile(r"(?:明日|あした|あす|あさって|明後日|[月火水木金土日]曜日?|\d日)[はにも、]?[^、。]{0,6}?(?:寝かしつけ|寝かせ|昼寝)[^、。]{0,4}(?:あと|後|てから)[にはで、]*"
                       r"((?:(?!徹夜|更かし|ふかし|寝|眠|休み|早|朝|夜|晩|始発|オール|おやすみ|ゲーム|作業|勉強|準備|練習|資料|家事)[^、。\d]){1,10}?)(?:だから|なので|があるから|が来るから)")
# 理由に続く頼み。「4 時起きで、2 時から 4 時まで寝るから静かにして」「静かにしなくていいよ」「静かにしてって言ったっけ？」は除く。頼みのあとの「おやすみ」は、あいさつで、
# 理由ではない。
THEN_ASKED = re.compile(r"[、。\s]*\d[^。、ま]*まで(?:は|に)?[、\s]*(?![^。]*(?:[てで]って|っけ|なくて))(?:静かに|しずかに|黙|そっと|話しかけ|声.?かけ|邪魔)[^。、\n]*[。！!\s]*(?:おやすみ(?:なさい)?[。！!\s]*)?\Z")


# 昼にすると決められる用事。「寝かしつけのあと映画だから」「飲み会だから」「海外と会議だから」は、夜中のこともあり、「明日仕事だから」は、寝るためのこともあるので、
# Claude に選ばせる。
BY_DAY = (r"(?:大事な|大切な|オンライン|オンラインで|リモート|リモートで|Web|ウェブ|ビデオ)*(?:会議|ミーティング|打ち合わせ|打合せ|商談|来客|お?客さん?|面接|面談|病院|診察|歯医者|健診|検診|検査|撮影|取材|工事|点検|レッスン)")
SAID_MEETING = re.compile(rf"(?:明日|あした|あす|あさって|明後日|[月火水木金土日]曜日?|\d日)[はにも、]*({BY_DAY})(?:だから|なので|があるから|が来るから)")


def day_reason(heard: str) -> str | None:
    """用事の間の頼みだと決まるときの、その用事。「会議だから、もう布団に入るね」のように、ほかの話もある発言は、Claude に選ばせる。"""
    then = SAID_THEN.search(heard) or SAID_MEETING.search(heard)
    return then[1] if then and re.fullmatch(BY_DAY, then[1]) and asks_quiet(heard) and re.fullmatch(r"[、。\s]*", heard[:then.start()]) and THEN_ASKED.match(heard[then.end():]) else None


# 「明日は寝かしつけのあと会議だからおやすみ。3 時から 6 時まで静かにして」だけの発言。両方の期間を添えると、6 件中 1 件を昼に登録し、「わかった。」のあとに
# 4〜8 秒の間が空いた（2027-01-02 の再生）。「明日は午後から会議だからおやすみ」「日曜は来客だからおやすみ」「3 時から 6 時まで会議だから静かにして」は、昼のこともあるので除く。
SAID_THEN_SLEEPS = re.compile(r"[、。\s]*(?:明日|あした|あす)(?!(?:(?!おやすみ)[^。])*(?:昼|午後|夕方|ランチ|曜|\d))[^。、！!？?]*(?:から|ので)[、\s]*(?:もう|先に)?おやすみ(?:なさい)?[。、！!\s]*"
                              r"\d[^。ま]*まで(?:は|に)?[、\s]*(?:静かに|しずかに|黙|そっと|話しかけ|声.?かけ|邪魔)[^。、\n]*[。！!\s]*")


# 「明日は寝かしつけのあと映画だから、1 時から 3 時まで」の夜中は、今夜ではなく、明日の夜が明ける前である。
# 「明日は休みだから寝かしつけのあと映画を見る」の寝かしつけは、今夜のことなので、日の語との間には、子どもを指す語だけを許す。
SAID_TOMORROW_NIGHT = re.compile(r"(?:明日|あした|あす|あさって|明後日|[月火水木金土日]曜日?|\d日)[はのにも、]?(?:(?:子ども|子供|こども|息子|娘|赤ちゃん|[上下]の子)(?:たち)?[のを])?(?:寝かしつけ|寝かせ)[^、。]{0,4}(?:あと|後|てから)")


def settled(spans: tuple[datetime, datetime, datetime, datetime]) -> tuple[str, datetime, datetime] | None:
    """either_span の期間のうち、発言から 1 つに決まるものと、その理由。"""
    heard = heard_plainly()
    # 「明日会議だから、2 時から 7 時まで」のように長い頼みは、寝る間のこともあるので、Claude に選ばせる。
    if (reason := day_reason(heard)) and spans[1] - spans[0] < timedelta(hours=5):
        return f"「{reason}」", *spans[:2]
    return ("睡眠", *spans[2:]) if asks_quiet(heard) and SAID_THEN_SLEEPS.fullmatch(heard) else None


def register_at_once() -> str:
    """期間が 1 つに決まる頼みを、Claude に渡す前に登録し、登録したことを伝える文を返す。決まらなければ、何もしない。

    期間を 1 つだけ添えて Claude に登録させると、ツールを使う前に思考して、「わかった。」のあとに 3〜10 秒の間が空き、6 件中 1 件は、添えた 13 時ではなく
    1 時に登録した（2027-01-02 の再生）。
    """
    global at_once
    if not accepts_at_once():
        return ""
    now = datetime.now(JST)
    before = current(now)
    if not (spans := either_span(now)) or not (one := settled(spans)):
        return ""
    reason, start, until = one
    same = any((p["from"], p["until"]) == (start.strftime(FORMAT), until.strftime(FORMAT)) for p in before["periods"])
    # 同じ日にほかの登録があると、言い直しか、別の頼みかが決まらない。
    if not same and any(p["from"][:10] == start.strftime(FORMAT)[:10] and p["from"] > now.strftime(FORMAT) for p in before["periods"]):
        return ""
    if same:
        # 「おやすみ」と続いたか、同じ頼みをくり返した。
        at_once, data = at_once if at_once and at_once[0] is said else None, before
    else:
        try:
            data = change({"quiet": "on", "quiet_from": start.strftime(FORMAT), "quiet_until": until.strftime(FORMAT)})
        except (OSError, ValueError) as e:
            logger.error("wishes: failed to register a request at once (%s)", type(e).__name__)
            return ""
        at_once = said, before, data, now
    return (f"いまは {now:%H:%M}。この頼みは、{reason}の間のこととして、{read(start, now)} から {read(until, now)} まで、正しく登録した。"
            f"ツールは使わず、確かめず、登録したことを一言で伝える。{describe(data)}")


def take_back() -> str:
    """静かにする登録を変えた発言に、続きの発話がつながったら、登録を元に戻し、そのことを伝える文を返す。

    「…2 時から 4 時まで静かにして」のあと、3 秒以内に「って妻に言われたの」「やっぱりいいや」と続くと、AIAvatarKit か server.py が、前の発言とつないだ 1 つの要求にする。
    """
    # 発言をつなぐときは、改行を挟む。「『…静かにして』って、さっき頼んだよね？」のような質問では、戻さない。
    global at_once
    if not at_once or said == at_once[0] or datetime.now(JST) - at_once[3] > SAID_ON_WITHIN:
        return ""
    first, words = (NOT_SAID.sub("", text) for text in (at_once[0], said))
    if not words.startswith(f"{first.strip()}\n"):
        return ""
    if SAID_ON_SAME.fullmatch(words.removeprefix(first.strip())):
        at_once = said, *at_once[1:]  # このあとの続きで、最初に変える前に戻せるようにする。
        return ""
    if not undo():
        return ""
    if doubtful():
        # 時刻と登録の書き方も添えると、登録するかを考えて、話し始めまで中央値 3.7 秒かかり、5 件中 2 件で登録の経緯を話した（2027-01-02 の再生）。
        return (f"いまは {datetime.now(JST):%H:%M}。発話の続きから、人に言われた話などで、利用者の頼みではないようだと分かったので、静かにする登録を、前の発言の前に戻した。"
                f"ツールを使わず、迷わず、すぐに答える。話に一言こたえて、{'いまも静かにする時間なので、話しかけてよいか' if view()['quiet'] else '静かにしたほうがよいか'}を聞く。登録したことや戻したことは話さない。")
    return "前の要求で変えた静かにする登録は、発話の続きが届いたので、変える前に戻した。続きまで読んで、いまも頼まれているなら、登録し直す。"


def undo() -> bool:
    """静かにする登録を、at_once の発言の前に戻す。そのあとに変わっていれば、戻さない。"""
    global at_once
    if not at_once:
        return False
    _, before, after, _ = at_once
    at_once = None
    with lock:
        data = load()
        if any(data[key] != after[key] for key in ("periods", "daily", "talk_until")):
            return False
        save({**data, **{key: before[key] for key in ("periods", "daily", "talk_until")}})
    return True


def either_note(now: datetime) -> str:
    if not (spans := either_span(now)):
        return ""
    if one := settled(spans):
        # 両方の期間を添えると、どちらの間かを考えて、話し始めまで 3〜5 秒かかった。用事の間だと書き足しても、2.5 秒までしか縮まらない（2027-01-01 の再生）。
        reason, start, until = one
        return (f"いまは {now:%H:%M}。この頼みは、{reason}の間のことなので、{read(start, now)} から {read(until, now)} まで。"
                f"quiet_from には {start.strftime(FORMAT)}、quiet_until には {until.strftime(FORMAT)} と書く。迷わず、すぐに登録する。")
    day, night = [f"{read(start, now)} から {read(until, now)} まで（quiet_from は {start.strftime(FORMAT)}、quiet_until は {until.strftime(FORMAT)}）"
                  for start, until in (spans[:2], spans[2:])]
    # 「用事に備えた準備や勉強」も夜中とすると書き足すと、「明日は寝かしつけのあと会議だから」の 10 件中 4 件を夜中に登録した（2027-01-01 の再生）。
    return (f"いまは {now:%H:%M}。会議、仕事、外出、来客のような用事の間の頼みなら、{day}。夜更かし、睡眠、早起きのように、夜中か早朝の間の頼みなら、{night}。"
            "「明日会議だからおやすみ」「明日仕事だから横になるね」のように、用事に備えて、いまから寝ると言って頼むなら、用事の間ではなく、睡眠の間とする。"
            "「寝る前に頼んでおくね。明日来客だから」は、用事の間である。"
            + ("「明日の試験の勉強をするから」「明日発表だから練習する」のように、用事に備えて、いまからすることの間の頼みなら、用事の間ではなく、夜中とする。" if SAID_READYING_NOW.search(heard_plainly()) else "") +
            # 添えないと、「明日会議だから 2 時から 4 時まで静かにして。おやすみ」の 14 件中 2 件を夜中に登録した（2027-01-02 の再生）。
            ("頼みのあとの「おやすみ」は、あいさつなので、理由にしない。" if re.search(r"[。！!\n]\s*(?:じゃあ|それじゃあ?)?[、\s]*おやすみ(?:なさい)?[。！!\s]*\Z", heard_plainly()) else "") +
            "静かにする理由で選び、関係の無い話では決めない。どちらか分からなければ、用事の間とする。迷わず、すぐに登録する。")


def listed_note() -> str:
    """いまの時刻と、言われた時刻が次に来る時刻を並べる文。どれが頼みの時刻かは、Claude が決める。

    c2f44ef の処理のままにする。書き直したときに、もう始まっている「〇時から」の分岐が抜けて、「8 時から映画を見てるから、10 時まで」の話し始めが
    1.6 秒遅れた（689838e のレビュー）。
    """
    heard = normalized(said)
    # 「しばらく」や「夕方まで」にも添えると、Claude が考える回が増えて、話し始めが遅れる。
    if not LISTED_FOR.search(heard) or not LISTED_CLOCK.search(heard):
        return ""
    now = datetime.now(JST)
    text = f"いまは {now:%Y-%m-%d %H:%M}（{'月火水木金土日'[now.weekday()]}曜日）。"
    if now.hour < DAY_STARTS_AT:
        text += f"日付が変わったばかりなので、「明日の朝」は、{now:%m-%d} の朝のこと。"
    clocks = []
    for match in LISTED_CLOCK.finditer(heard):
        word, hour, colon, half, minute, particle = match.groups()
        # 13 時や 0 時のように、午前か午後かが決まっている時刻は、1 日に 1 回来る。
        step = timedelta(hours=12 if 1 <= int(hour) <= 12 else 24)
        at = now.replace(hour=int(hour) % 24, minute=30 if half else int(colon or minute or 0), second=0, microsecond=0) - timedelta(days=1)
        while at <= now:
            at += step
        # 「10 時から朝の 6 時まで」の 6 時を今日の 18 時とみなすと、「10 時から」はもう始まっていると添える。
        if at.hour >= 12 and re.search(r"(?:朝|午前)の?\s*\Z", heard[:match.start()]):
            at += step
        # 「明日の 1 時から 3 時まで」の 3 時も、明日のことである。
        which = bool(LISTED_WHICH.search(heard[:match.start()])) or bool(clocks and clocks[-1][1] == "から" and clocks[-1][4])
        clocks.append((word, particle, at, step, which))
    # 「〜まで話さないで」「〜までよろしく」のように、asks_quiet が頼みと分からない言い方。
    if note := either_note(now):
        return note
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
    if "次に来る" in text:
        text += ("「明日は早起きだから」の「明日」は用事の日で、時刻の日ではない。「9 時まで寝かせて」のように朝だと分かるときは、朝にする。"
                 "ほかは、次に来る時刻で、迷わず、すぐに登録する。")
    # 発言の言葉を書き写させると、用事の日を選んでも、次に来る時刻で登録される。時刻を言葉に戻す分、話し始めも遅れる（2026-12-26 の再生）。
    if not all(which for *_, which in clocks):
        text += "この頼みでは、quiet_from と quiet_until を、発言の言葉ではなく、日付と 24 時間制の時刻（YYYY-MM-DD HH:MM）で書く。"
    return text


def during_errand(errand: str, last: str) -> bool:
    """「9 時に会議があるから、11 時まで」のように、終わりが用事の時刻のあとか。「10 時に出かけるから、9 時まで」は、用事の間の頼みとは読めない。

    用事の語で分けると、一覧に無い語で誤る（2026-12-26 のレビュー）ので、時刻だけで分ける。午前か午後かを言わない時刻は、12 時間ごとに来る。
    """
    (*_, hour, minute), (*_, last_hour, last_minute) = spoken(errand), spoken(last)
    return 0 < (last_hour * 60 + last_minute - hour * 60 - minute) % 720 <= 360


# 用事を言い終えてから言う、「勉強するから」「資料を作るから」のような、いまからすることの理由。「大事な会議だから」と、「長くなるから」のような様子の動詞は、
# 用事の間のことなので除く。「混んでるから」「お金がかかってるから」「疲れるから」のような、続いている様子も同じである。「明日の 6 時に起きるの。9 時まで支度するから」のように、時刻より後ろで言う理由は、起きたあとのことなので、見ない。
# 除ききれない動詞があると、話し始めが遅れる。
SAID_READYING = re.compile(r"[。、][^。、]*(?:(?<!ていう)(?<!くれ)(?<!あ)(?<!い)(?<!な)(?<!困)(?<!かか)(?<!始ま)(?<!終わ)(?<!入)(?<!来)(?<!でき)(?<!つづ)(?<!続)(?<![てでれ])(?<!ちゃ)(?<!じゃ)[うくぐすつぬぶむる]|して(?:い)?る)(?:から|ので)(?=、?[^。、\d]{0,6}\d)")


# 夜に「明日は 6 時に起きるから、10 時まで」と言う頼みは、いまからである。用事の間の期間も並べると、話し始めが約 1 秒遅れる。「明日の 9 時に会議があるから」
# 「明日の 10 時に検査なの。心配だから」のような、続いている用事の頼みは、夜でもどちらとも取れる（2026-12-27 の再生）。
EVENING = 18
SAID_HELD = re.compile(r"があ[るっ]|[。、][^。、]*だから")
# 「明日の 5 時に起きるの。9 時まで支度するから」は用事の日の頼みで、「明日は 8 時集合なんだ。11 時まで準備するから」と「29 日の 6 時に打ち合わせがあるから、
# 7 時まで資料を直すね」は今日の頼みである。「明日の 1 時に映画を見るの。4 時まで外にいるから」は、どちらとも取れるので、今日の計算を添えると、4 件に 3 件を
# 今日に登録した（2026-12-27 の再生）。
SAID_WHILE = re.compile(r"まで(?!静か|話しかけ)[^。、]+[うくぐすつぬぶむる](?:(から|ので)|ね|よ)")


# 「寝かしつけてから 11 時まで」のように、すぐ終わる頼みで、いつ始まるかを考えさせると、話し始めが約 1 秒遅れる。「夕飯を食べてから 9 時まで」と朝に言う頼みでは、
# 考えさせないと、朝から静かにする（2026-12-27 の再生で、c2f44ef は 72 件に 49 件）。朝の 9 時に言う「夕飯を食べてから 10 時まで」は、1 時間後の 10 時ではないので、
# 午前には、いつも考えさせる。
SAID_AFTER = re.compile(rf"[てで]から[^。、]{{0,3}}?((?:{SAID_PART}の?)?{SAID_CLOCK})まで")
SOON = timedelta(hours=5)
# 食事と風呂の「〜てから」は、ふつうの時刻を添えれば、考えさせずに始まりを決められる。
SAID_AFTER_MEAL = re.compile(r"(?:ご飯|ごはん|[朝昼夕]食|昼|ランチ|夕飯|ディナー)[^。、]{0,4}(?:食べ|済ま|すま|とっ)て(?:しまって)?から|(?:風呂|シャワー)[^。、]{0,6}[てで]から")
# 「夕飯を食べてから 10 時まで」を朝 9 時に言うと、次に来る 10 時は、夕飯より前である。
MEAL_BEGINS = [("[夕晩夜]|ディナー", 17), ("昼|ランチ", 11)]
USUAL_HOURS = [("朝食", 7), ("昼食", 12), ("夕食", 19), ("風呂", 21)]


def begins_with_event(now: datetime, until: datetime) -> str:
    """始まりを出来事で言う頼みに添える、始まりの決め方。

    食事と風呂の時刻を書かないと、いつにするかを考えて話し始めが遅れ、昼に「お風呂からあがったら 11 時まで」と言われると、いまから登録する（2026-12-27 の再生）。
    過ぎた時刻と、終わりより遅い時刻を書くと、「風呂に入ってから 9 時まで」を翌朝の 9 時まで登録しかねないので、間にある時刻だけを書く。
    """
    usual = "、".join(f"{name}なら {hour}:00" for name, hour in USUAL_HOURS
                      if any(now < now.replace(hour=hour, minute=0) + timedelta(days=days) < until for days in (0, 1)))
    return ("始まりが「〜たら」「〜てから」「〜のあと」のように、出来事で言われていて、それがふつう何時ごろか分かるときだけ、quiet_from に、その時刻を数字で書く。"
            + (f"{usual} とする。" if usual else "") + "分からなければ、quiet_from は省いて、いまからにする。聞き返さずに、すぐに登録する。")


def until_note(heard: str, last: str, errand: str, now: datetime) -> str:
    """終わりが用事の時刻のあとにある頼みに添える文。

    用事の間の頼みとも、いまからの頼みとも取れるので、両方の期間を計算して並べ、Claude に選ばせる。いまからと決めると、「明日の 2 時に会議があるの。大事な会議だから
    3 時まで」の話し始めが約 3 秒遅れ、今日の頼みとして登録することもある。言われた時刻を並べるだけでは、Claude が用事の日の期間を計算し、会話の最初で、
    「今日から明日の 18 時まで」のように誤る（2026-12-27 の再生で 42 件に 8 件）。
    """
    until = meant(last, now, now)
    told = heard.partition(errand)[2]
    doing = until.date() == now.date() and SAID_WHILE.search(told)
    if doing and doing[1]:
        return listed_note()
    tonight = now.hour >= EVENING and until - now <= SOON and not SAID_HELD.search(told)
    if until.date() > now.date() and 1 <= spoken(errand)[2] <= 5 and by_day(heard, now):
        tonight = False  # 夜に言う「28 日の 1 時に歯医者だから、2 時まで」は、28 日の昼のことである。
    if SAID_READYING.search(heard) or tonight or doing:
        return (f"いまは {now:%H:%M}。「{last}まで」は、次に来る{read(until, now)} まで。いまからの頼みなら、quiet_until には {last} と書き、"
                "quiet_from は省く。すぐに登録する。")
    begins = errand_start(errand, now)
    length = (until.hour * 60 + until.minute - begins.hour * 60 - begins.minute) % 720
    if (until - timedelta(minutes=length)).date() == begins.date() and not (1 <= spoken(errand)[2] <= 5 and by_day(heard, now)):
        # 「明日の 4 時に来客があるから、7 時まで」は、16 時からである。夜に言う「明日の 5 時に起きるの。8 時まで」は、明日の朝の 5 時からである。
        begins = until - timedelta(minutes=length)
    ends = begins + timedelta(minutes=length)
    return (f"いまは {now:%H:%M}。用事の間の頼みなら、{read(begins, now)} から {read(ends, now)} まで（quiet_from は {begins:%Y-%m-%d %H:%M}、"
            f"quiet_until は {ends:%Y-%m-%d %H:%M}）。いまからの頼みなら、{read(until, now)} まで（quiet_until は {last}、quiet_from は省く）。"
            "どちらかを選び、迷わず、すぐに登録する。")


def errand_start(errand: str, now: datetime) -> datetime:
    """「明日の 7 時に忘年会」のような、用事の始まる日時。朝か夜かを言わなければ、8 時から 11 時までは午前、ほかは午後とみなす。"""
    at = meant(errand, now, now)
    _, part, hour, _ = spoken(errand)
    return at if part or not 1 <= hour <= 12 else at.replace(hour=hour if 8 <= hour <= 11 else hour % 12 + 12)


def gone(date: re.Match, now: datetime) -> bool:
    """「31 日の夜から寝てなくて」のように、次に来る日より、過ぎた日のほうが近いか。"""
    found = re.match(r"(?:(\d{1,2})月)?(\d{1,2})日", date[0])
    days = [now.date() + timedelta(days=n) for n in range(-40, 41)]
    near = [abs((day - now.date()).days) * (1 if day >= now.date() else -1) for day in days if day.day == int(found[2]) and int(found[1] or day.month) == day.month]
    return bool(near) and min(near, key=abs) < 0


def checked_note() -> str:
    """計算の結果が正しいと決まるときだけ、それを添える。決まらないときは、どれが頼みの時刻かを書かずに、時刻を並べる。

    頼みの節の時刻が残るときは、「11 時まで」だけを見て、いまからの頼みと書いてしまう。用事の日や時間帯を別の節で言うときは、「明日は早起きだから、
    8 時から 10 時まで」が今日の頼み、「明日の夜は飲み会だから、8 時から 10 時まで」が明日の頼みで、言葉からは決まらない。言い方を規則に足しても、
    足していない言い方で同じ誤りが残る（2026-12-26 の 7 回のレビュー）。
    """
    heard, now = heard_plainly(), datetime.now(JST)
    if note := allowed_note(heard, now) or same_note(heard, now):
        return note
    # お礼や質問 43 種を 4 回ずつ話すと、時刻を並べる文では 26 件、この文では 17 件を、頼みとして登録した。何も添えないと 18 件で、話し始めが
    # この文より遅い（2026-12-27 の再生）。
    if SAID_QUIET.search(heard) and not SAID_ASKING.search(heard):
        return f"いまは {now:%H:%M}。静かにすることを頼まれたのでなければ、登録せずに、すぐに答える。頼まれたのなら、すぐに登録する。" + either_note(now) if SAID_TIME.search(heard) else ""
    if asks_quiet(heard) and (note := either_note(now)):
        return note
    # 「3 日後の 2 時から」を「3 日の 2 時」と読むと、次の月の 3 日を添える。
    if found := re.search(rf"{SAID_DAYS_AFTER.pattern}の(?:{SAID_PART}の?)?\s*{SAID_CLOCK}", heard):
        at = now + timedelta(days=int(found[1]) * (7 if found[2] == "週間" else 1))
        return f"いまは {now:%H:%M}。「{found[1]}{found[2]}後」は、{at.month}月{at.day}日（{'月火水木金土日'[at.weekday()]}曜）のこと。頼みの時刻に付いていれば、{at.month}月{at.day}日の を付けて書く。"
    # 曜日ごとの繰り返しは登録できない。過ぎた日付は、頼みの時刻ではない。
    if "毎週" in heard or any(gone(match, now) and re.match(rf"[のは、]?(?:{SAID_PART}の?)?(?:{SAID_CLOCK})?から(?![^。]*まで)", heard[match.end():]) for match in SAID_DATE.finditer(heard)):
        return listed_note()
    clause = request_clause(heard)
    others = [part for part in clauses(heard) if part != clause and not re.search(QUIET_WORDS, part)]
    # 「昼から 3 時まで会議で、3 時に起こして。それまで静かにしてて」の「それまで」は、どの時刻かが決まらない。
    times = len(SAID_ANY_RANGE.findall(heard)) + len(SAID_TIME.findall(SAID_ANY_RANGE.sub("。", heard)))
    if len(SAID_TIME.findall(heard)) == 1 and asks_quiet(heard) and not SAID_EVERY.search(heard) and (found := SAID_IN_A_WHILE.search(heard)):
        hours, half, minutes, last = found.groups()
        start = now + timedelta(hours=int(hours or 0), minutes=int(minutes or 0) + (30 if half else 0))
        until = meant(last, start, now)
        return (f"いまは {now:%H:%M}。1 回だけの頼みなら、「{found[0].strip()}」は、{read(start, now)} から {read(until, now)} まで。"
                f"quiet_from には {written(start)}、quiet_until には {written(until)} と書く。")
    if clause == heard and re.search("それまで|その間", heard) and times > 1:
        return listed_note()
    rest = "。".join(others)
    if clause == heard and SAID_ERRAND_WHEN.search(SAID_TIME.sub("", rest)):
        return listed_note()
    day, part = said_when(rest)
    asked_day, asked_part = next(((time[1] or time[4], time[2] or time[5]) for time in SAID_TIME.finditer(clause)), (None, None))
    # 「朝から働いてたから、明日の夜は 8 時から 10 時まで」のように、頼みの節が日や時間帯を言えば、前の節の日や時間帯は、頼みの時刻のことではない。
    asks = "。".join(part for part in clauses(heard) if part == clause or re.search(QUIET_WORDS, part))
    # 「夜に通話するの。今日の 8 時から 10 時まで」の「今日」は、朝か夜かを決めない。
    same_day = not asked_day or asked_day == "今日" and part and day in (None, "", "今日")
    if same_day and not any(said_when(SAID_TIME.sub("", asks))) and not SAID_EVERY.search(heard) and (day and day != "今日" or part):
        if asked_part and asked_part != part and (note := both_note(clause, day, asked_part, now)):
            return note
        if not part and not asked_part and SAID_ANY_RANGE.search(clause):
            # 用事の間の頼みか、準備の頼みかを、用事の語で分けると、一覧に無い語（「ミーティング」）と、一覧の語を含む準備（「友だちが来るから、掃除するね」）で
            # 誤る（2026-12-26 のレビュー）。
            return listed_note()
        if part and asked_part in (None, part) and in_part(clause, part):
            return both_note(heard, day, part, now) or listed_note()
    # 「明日の朝なんだけど、9 時からえっと 11 時まで」は、終わりの時刻だけの計算になる。
    if SAID_BETWEEN.search(heard) and asks_quiet(heard) and (note := part_note(heard, clause, now)):
        return note
    note = computed_note()
    if not note:
        # 「3 時から 6 時までミュートで」のような、asks_quiet が頼みと分からない言い方。「明日は 3 時から 6 時までバイトなの」のような話には添えない。
        # 「あす」「3 日後」のような日と、「4 時起きだから」には、添えないと、時刻を並べる文も添わない。
        if (SAID_TO_DO.search(heard) or not EITHER_DAY.search(heard) or any(SAID_WAKING.match(heard, clock.end()) for clock in LISTED_CLOCK.finditer(heard))) and (either := either_note(now)):
            return "静かにすることを頼まれたのでなければ、登録せずに、すぐに答える。" + either
        if SAID_EVERY_DAY.search(heard) and asks_quiet(heard) and (blurred := SAID_BLURRED.search(heard)):
            # 添えないと「聞き取れなかった」と聞き返す。「夜ドラマから」「夜勤から」のような出来事と、言いよどみは、言葉では分けられないので、両方の書き方を添える。
            part, *words, last = blurred[1], blurred[2], blurred[4], blurred[3]
            start = coming(in_digits(part), None, now)
            until = meant(last, start, now)
            extra = "」と「".join(word.strip() for word in words if word.strip())
            return (f"毎日の頼みで、「{blurred[0]}」の「{extra}」が、聞き間違いか言いよどみなら、{start:%H:%M} から {until:%H:%M} まで。quiet_from には {start:%H:%M}、"
                    f"quiet_until には {until:%H:%M} と書き、聞き返さずに、すぐに登録する。出来事なら、quiet_from には、それがふつう始まる時刻を書く。")
        listed = listed_note() if (asks_quiet(heard) or not SAID_TOLD.search(heard)) and not SAID_EVERY_DAY.search(heard) else ""
        # 日付だけの文は、書き写せば済む頼みの話し始めを遅らせる。「夜の 9 時から 1 時間」「3 時台は」には、無いと、毎日の頼みとして登録する。
        return listed if ("まで" in heard or len(SAID_TIME.findall(heard)) > 1) and re.search("次に来る「|もう始まっている", listed) or SAID_FOR_HOURS.search(heard) else ""
    if "発言の時刻を計算" in note and SAID_WAKE_AT.search(heard):
        return listed_note()
    # 「明日の 8 時に出かけるから準備するね。8 時ぴったりまで」に、用事の時刻も並べて書き方を添えるか、日時で書かせると、用事の時刻まで登録する
    # （2026-12-26 の再生）。
    if "発言の時刻を計算" in note and clause != heard and not asked_part and asked_day in (None, "", "今日") and len(SAID_TIME.findall(clause)) == 1:
        last = next(time[3] for time in SAID_TIME.finditer(clause))
        errand = next((time[0] for time in SAID_TIME.finditer(rest) if time[1] and time[3]), "")
        if not last or not errand:
            return listed_note()
        if asked_day != "今日" and during_errand(errand, last):
            return until_note(heard, last, errand, now)
        until = meant(last, now, now)
        return (f"いまは {now:%H:%M}。この頼みは、いまから、次に来る{read(until, now)} まで。用事のある{read(meant(in_digits(errand), now, now), now)} までではない。"
                f"quiet_until には {until.strftime(FORMAT)} と書き、quiet_from は省く。")
    until = meant(after[1], now, now) if (after := SAID_AFTER.search(clause)) else now
    if after and SAID_AFTER_MEAL.search(clause) and not any(re.search(meal, clause) and until <= now.replace(hour=hour, minute=0) for meal, hour in MEAL_BEGINS):
        return f"いまは {now:%H:%M}。「{after[1]}まで」は、次に来る{read(until, now)} まで。quiet_until には {after[1]} と書く。{begins_with_event(now, until)}"
    if now.hour >= 12 and after and until - now <= SOON:
        return (f"いまは {now:%H:%M}。「{after[1]}まで」は、次に来る{read(until, now)} まで。quiet_until には {after[1]} と書き、"
                "quiet_from は省く。すぐに登録する。")
    if not re.search(r"の \d\d:\d\d", note):
        return note
    # 「荷物が届いたら、6 時まで」に c2f44ef の文を添えると、「できごとをきっかけにはできない」と断ることがある。始まりをいまからと決める文では、
    # 「お昼ごはんを食べたら」もいまからになる（2026-12-26 の再生）。
    if "quiet_from は省く" in note and "前の頼み" not in note and SAID_IN_A_WHILE.search(heard):
        return listed_note()
    if "quiet_from は省く" in note and "前の頼み" not in note and SAID_LATER.search(heard):
        # 「いまから」と言い切ると、「あと 1 時間したら」でも、いまから登録するように読める。
        note = note.replace("は、いまから、次に来る", "は、次に来る").replace("と書き、quiet_from は省く。", "と書く。")
        return note + begins_with_event(now, meant(SAID_UNTIL.findall(clause)[-1], now, now) if SAID_UNTIL.search(clause) else now)
    if "quiet_from は省く" in note and "前の頼み" not in note:
        # 「明日の 9 時に会議があるから、11 時まで」は、いまからの頼みとも、用事の間の頼みとも取れる。いまからと決めて添えると、Claude の読み方と食い違い、
        # 話し始めが 1 秒以上遅れる（2026-12-26 の再生）。
        last, dated = SAID_UNTIL.findall(clause)[-1:], SAID_DATE.search(rest)
        errand = dated[0] if dated and dated[1] else next((time[0] for time in SAID_TIME.finditer(rest) if time[1] and time[1] != "今日" and time[3]), None)
        if dated and not errand:
            return listed_note()
        if errand and last and during_errand(errand, last[0]):
            return until_note(heard, last[0], errand, now)
    # 始まりの言い方は数えきれないので、時刻の前に何も無いときだけ、いまからとみなす。
    if "quiet_from は省く" in note and "前の頼み" not in note and not SAID_FROM_NOW.match(clause):
        return listed_note()
    if not left_out(heard, clause, note):
        if "は、もう始まっていて" in note and "夜の頼みなら" not in note:
            # 始まりの時刻を省かせる文では、「おはよう」のあとの話し始めが約 0.35 秒遅れる（2026-12-27 の再生）。
            return listed_note()
        # 計算が正しくても、「明日」に触れないと、「明日テストだから、8 時から 10 時まで」を、明日の朝に登録する（2026-12-26 の再生）。
        errand = any(day[0] not in in_words(note) and day[0] not in ("今日", "今夜") for day in SAID_DAY_ALONE.finditer(heard))
        return note + ("「明日は早起きだから」の「明日」は用事の日で、時刻の日ではない。次に来る時刻で、迷わず、すぐに登録する。" if errand and "1 回だけの頼み" in note and "夜の頼みなら" not in note else "")
    joined = joined_note(heard, clause, now)
    if joined and not left_out(heard, clause, joined):
        # 「2 時からゲームしてて、7 時まで」に計算の文を添えると、いつから登録するかを考えて、話し始めが約 0.4 秒遅れる（2026-12-26 の再生）。
        return listed_note() if "もう始まっていて" in joined else joined
    return part_note(heard, clause, now) or listed_note()


# 声で 3 分以上話す長さ。
MAX_CHARS = 1000


def clock_note() -> str:
    """頼みの時刻を計算して添える文。計算できなければ、何も添えない。"""
    # 計算の時間は、長さの 2 乗で延びる。約 4 万文字の発言では、relay が固まったとみなされて終了した。
    if len(said) > MAX_CHARS:
        return ""
    try:
        return checked_note()
    except Exception as e:
        # 添える文が無くても Claude は登録できるので、2 月に「31 日の 8 時から寝てなくて」と言われた ValueError で、返事を止めない。例外の文には
        # 発言が入るので、ログに出さない。
        logger.error("wishes: failed to compute the times in a request (%s)", type(e).__name__)
        return ""


def computed_note() -> str:
    """「10 時まで」のように、時刻だけを言う頼みに添える、登録される時刻。

    計算の結果があると、考える回が減って、話し始めが早くなる。正しいと決まらない言い方は、checked_note が先に除く。
    """
    heard = heard_plainly()
    clocks = [match for match in SAID_UNTIL.finditer(heard) if not SAID_WHICH.search(heard[:match.start()])]
    now = datetime.now(JST)
    asked = asks_quiet(heard)
    if asked and (ranges := said_ranges()):
        return ranges_note(ranges, now)
    if asked and (word := SAID_IN_THREE_DAYS.search(heard)) and not SAID_EVERY_DAY.search(heard):
        if (found := SAID_ANY_RANGE.search(heard)) and found[1] == word[0]:
            return range_note(found[0], in_digits(f"{found[1]}の{found[2]}"), found[3], now)
        # 添えないと、正しく登録したあとに、日を数え直して、1 日早い日で登録し直すことがある。
        at = now + timedelta(days=3)
        return f"「{word[0]}」は、{at.month}月{at.day}日（{'月火水木金土日'[at.weekday()]}曜）のこと。頼みの時刻に付いていれば、{word[0]}の を付けたまま書く。"
    if asked and (found := SAID_NO_END.search(heard)) and not SAID_ANY_RANGE.search(heard) and not SAID_EVERY_DAY.search(heard):
        day, clock = found.groups()
        first = in_digits(f"{day}の{clock}" if day else clock)
        start = coming(first, None, now) or now
        return f"いまは {now:%H:%M}。1 回だけの頼みなら、「{found[0]}」は、{read(start, now)} から {read(open_end(start), now)} まで。quiet_from には {first} と書き、quiet_until は省く。終わりの時刻は聞かない。"
    if asked and (found := SAID_EVENT_END.search(heard)) and not SAID_ANY_RANGE.search(heard) and not SAID_EVERY.search(heard):
        day, clock, event = found.groups()
        first = in_digits(f"{day}の{clock}" if day else clock)
        start = coming(first, None, now) or now
        return f"いまは {now:%H:%M}。1 回だけの頼みなら、「{found[0]}」は、{read(start, now)} から。quiet_from には {first} と書き、quiet_until には、「{event}」がふつう来る時刻を、数字で書く。"
    ends = [match.end() for match in re.finditer(rf"{SAID_CLOCK}まで", heard)]
    # 「夕方から 9 時までバイトだから、3 時まで寝るね」の夕方からは、頼みの範囲ではない。どちらも計算して並べ、Claude に選ばせると、両方を登録する。
    lone = len(ends) < 2
    if asked and lone and (from_part := SAID_PART_RANGE.search(heard)):
        day, part, last = from_part.groups()
        if re.search("毎日|いつも", heard) and not day and not SAID_OTHER_DAY.search(heard):
            # 添えないと、「夕方から 8 時まで」の 8 時を、朝の 8 時として登録することがある。
            start = coming(in_digits(part), None, now)
            until = meant(last, start, now)
            return f"毎日の頼みなら、「{from_part[0]}」は、{start:%H:%M} から {until:%H:%M} まで。quiet_from には {written(start, day=False)}、quiet_until には {written(until, day=False)} と書く。"
        errand = errand_day(heard, from_part)
        if SAID_EVERY.search(heard) or not day and not errand and SAID_OTHER_DAY.search(heard[:from_part.start()] + heard[from_part.end():]):
            return ""
        if errand:
            return errand_note(from_part[0], part, last, errand, now)
        return range_note(from_part[0], in_digits(f"{day}の{part}" if day else part), last, now)
    # 書き方の例に「夜の7時」と書くと、「日が暮れてから」も 19 時から登録する。「夕方の5時」と書くと、「お風呂に入ってから」が 17 時からになる
    # （2026-12-26 の再生で 2 件中 2 件）。
    if asked and lone and (event := SAID_EVENT_RANGE.search(heard)) and not SAID_EVERY.search(heard):
        return event_note(event[1], event[2], now)
    if asked and lone and (loose := SAID_PART_LOOSE.search(heard)) and not SAID_EVERY.search(heard):
        day, part, last = loose.groups()
        return (range_note(loose[0], in_digits(f"{day}の{part}" if day else part), last, now, f"静かにし始めるのが「{part}」の頼み")
                + f"「{part}から」が、いままでの様子の話なら、いまから、{read(meant(last, now, now), now)} まで。quiet_until には {last} と書き、quiet_from は省く。")
    if asked and ends and not SAID_RANGE.search(heard) and SAID_UNKNOWN_START.search(heard[:ends[-1]]):
        # 「昼休みから 2 時まで」の始まりは、計算できない。「2 時まで」だけに添えると、いまからになる。
        began, last = re.search(rf"([^、。\s]{{1,10}})から[、\s]*({SAID_LAST})まで\Z", heard[:ends[-1]]).groups()
        # 「母から 4 時まで静かにしててって頼まれたの」の「から」は、始まりではない。
        told = re.search("って(?:頼|言|お願)", heard[ends[-1]:])
        return event_note(began, last, now) if lone and not told and not SAID_EVERY.search(heard) else ""
    if not clocks:
        if asked and now.hour < DAY_STARTS_AT and SAID_TOMORROW.search(heard):
            if SAID_WHOLE_TOMORROW.search(heard):
                until = end_of_day(now.replace(hour=12))
                return (f"いまは {now:%H:%M} で、日付が変わったばかり。利用者の言う「明日は一日」は、いまから、明日（{until.day}日）の {until:%H:%M} まで。"
                        "quiet_from には 明日の0時 と書き、quiet_until は省く。")
            # 添えないと、日付のとおりに数えて、約 36 時間あとまで登録することがある。
            return f"いまは {now:%H:%M} で、日付が変わったばかり。利用者の言う「明日」は、寝て起きたあとの、今日（{now.day}日）のこと。quiet_from と quiet_until には、明日の を付けたまま書く。"
        if asked and (found := SAID_RANGE.search(heard)) and not SAID_WHICH.search(heard[:found.start()]) and not SAID_EVERY.search(heard):
            first, last = found.groups()
            note = range_note(f"{first}から{last}まで", first, last, now)
            # 「夜は静かにしてて。8 時から 11 時まで」を午前に聞くと、次に来る 8 時は、夜の 8 時ではない。「今夜は飲み会だから」の夜は、用事のことなので、
            # 夜のある文が、頼みの文のときだけにする。
            evening = any(re.search("夜|晩", part) and (SAID_QUIET.search(part) or re.search("[夜晩]の(?:話|こと)", part)) and not SAID_RANGE.search(part) for part in re.split("(?<=[。！!？?\n])", heard))
            start = meant(f"夜の{first}", now, now) if evening and re.match(r"([5-9]|1[01])\D", first) else None
            if start and start != coming(first, last, now):
                until = meant(last, start, now)
                note += f"夜の頼みなら、{read(start, now)} から {read(until, now)} まで。夜の{first} と {written(until, day=False)} と書く。"
            return note
        if asked and lone and (found := SAID_ANY_RANGE.search(heard)) and not found[1] and re.match(SAID_PART, found[2]) \
                and not re.search("(?:[のは]|曜)\\Z", heard[:found.start()]) and not SAID_EVERY.search(heard) \
                and (errand_day(heard, found) or not SAID_OTHER_DAY.search(heard)):
            # 書き写すだけで決まるが、添えないと、「夜の 8 時から 10 時まで」を毎日の頼みとして登録する（2026-12-26 の再生で 6 件中 6 件）。
            if errand := errand_day(heard, found):
                return errand_note(found[0], found[2], found[3], errand, now)
            return range_note(found[0], found[2], found[3], now)
        if not asked or SAID_EVERY_DAY.search(heard):
            return ""
        if note := times_note(heard, now):
            return note
        if lone and (found := SAID_PART_UNTIL.search(heard)) and not SAID_ANY_RANGE.search(heard) and (day := errand_day(heard, found)):
            # 「朝の」が付けば書き写すだけで決まるが、添えないと、「明日は休みだから、朝の 9 時まで」を、明日の 0 時から登録する（2026-12-26 の
            # 再生で 24 件中 9 件）。
            word = in_digits(found[1])
            return (f"いまは {now:%H:%M}。利用者の言う「{found[0]}」は、いまから、{read(meant(word, now, now), now)} まで。"
                    f"quiet_until には {word} と書き、quiet_from は省く。「{found[1]}」に「{day}」は付いていない。")
        return ""
    word = clocks[-1][0]
    if (asked or SAID_AGAIN.search(heard) and not SAID_TOLD.search(heard)) and (note := revision_note(word, now)):
        return note
    if not asked:
        return ""
    at = meant(word, now, now)
    # 昼に「6 時まで寝る」「6 時に起きるから、それまで」と言うのは、昼寝である。朝の書き方も添えると、次の朝まで登録する。
    nap = DAY_STARTS_AT <= now.hour < 17 and not SAID_OTHER_DAY.search(heard)
    if re.match(r"まで(?:は|、|\s|ゆっくり)*[寝眠]", heard[clocks[-1].end():]) and at.hour >= 12 and word[0].isdigit() and not nap:
        # 「9 時まで寝かせて」の 9 時は、起きる時刻である。昼寝のこともあるので、朝とは決めない。
        return (f"いまは {now:%H:%M}。quiet_until に {word} と書くと、次に来る今日の {at:%H:%M} まで、朝の{word} と書くと、次の朝まで登録される。"
                f"利用者がいまから寝て、朝のその時刻に起きる頼みのときだけ、朝の{word} と書く。quiet_from は省く。")
    other = SAID_OTHER_DAY.search(heard)
    # 曜日の用事では、曜日が付いていないと書くと、曜日のことかを考えて、「おはよう」のあとの話し始めが約 1 秒遅れる（2026-12-27 の再生）。
    weekday = other and "曜" in other[0]
    text = f"いまは {now:%H:%M}。{'' if weekday else '利用者の言う'}「{word}まで」は、いまから、次に来る{'今日' if at.date() == now.date() else '明日'}の {at:%H:%M} まで。quiet_until には {word} と書き、quiet_from は省く。"
    if weekday:
        text += f"「{other[0]}」は用事の日で、時刻の日ではない。迷わず、すぐに登録する。"
    elif other:
        text += f"「{word}」に「{other[0]}」や「朝」は付いていない。"
    if SAID_SLEEP.search(heard) and word[0].isdigit() and not nap:
        text += f"朝まで寝る頼みなら、朝の{word} と書く。"
    return text


def add_quiet(data: dict, args: dict, now: datetime) -> None:
    # Claude は、頼まれていなくても、まれに no_greeting を付ける。
    greeting = not (args.get("no_greeting") and SAID_NO_GREETING.search(said))
    at = now.strftime(FORMAT)
    if args.get("daily"):
        start = meant(args.get("quiet_from", ""), now, now)
        window = {"from": f"{start:%H:%M}", "until": f"{meant(args.get('quiet_until', ''), start, now):%H:%M}", "greeting": greeting, "made": at}
        # 重なる時間帯は、「やっぱり 10 時からに変えて」のような言い直しである。
        data["daily"] = [w for w in data["daily"] if not in_window(w, window["from"]) and not in_window(window, w["from"])] + [window]
        return
    start = None
    if args.get("quiet_from"):
        start = coming(args["quiet_from"], args.get("quiet_until"), now)
    begin = start or now
    if args.get("quiet_minutes"):
        until = begin + timedelta(minutes=int(args["quiet_minutes"]))
    elif args.get("quiet_until"):
        # 「28 日の 2 時」は昼の 2 時だが、23 時から「2026-12-28 02:00」までの終わりは、夜中の 2 時である。
        ends, exact = exactly(args["quiet_until"]), exactly(args.get("quiet_from") or "")
        if exact and ends and exact < ends <= begin == exact + timedelta(hours=12):
            ends += timedelta(hours=12)  # 03:00 から 06:00 までの始まりを昼とみなしたら、終わりも 18:00 である。次に来る 6 時は、翌朝になる。
        until = ends if ends and ends > begin else meant(args["quiet_until"], begin, now)
    else:
        until = open_end(begin) if start else end_of_day(begin)
    start, until = begin.strftime(FORMAT), until.strftime(FORMAT)
    if until <= max(start, at):
        raise ValueError(f"quiet_until が過ぎている。いまは {at}。")
    if said_ranges():
        # 2 つ目の登録は、1 つ目の言い直しではない。
        data["periods"] = [p for p in data["periods"] if p["until"] <= start or p["from"] >= until]
    # いま始める期間は、いま続いている期間の言い直しである。先の日の期間は、始まる日が同じものだけを言い直しとみなす。
    else:
        data["periods"] = [p for p in data["periods"] if (p["from"] > at and not p.get("paused") if start <= at else p["from"][:10] != start[:10] or p["from"] <= at)]
    # 「明日の朝まで」と言われても、Claude は quiet_until を省くことがある。
    data["periods"].append({"from": start, "until": until, "greeting": greeting, "made": at, "open": not (args.get("quiet_until") or args.get("quiet_minutes") or "まで" in said)})
    data["talk_until"] = None


def resume(data: dict, now: datetime, until: datetime | None = None) -> None:
    """いま静かにしている期間を終える。until があれば、その時刻まで中断する。毎日の時間帯は 1 回だけ飛ばす。いま静かにしていなければ、「今夜は話していいよ」のように、次の回のことである。"""
    at = now.strftime(FORMAT)
    quiet = active(data, now)
    if until and until > now:
        back = until.strftime(FORMAT)
        data["periods"] = [{**p, "from": back, "paused": True} if p["from"] < back else p for p in data["periods"] if p["until"] > back]
        data["talk_until"] = max(data["talk_until"] or "", back) if data["daily"] else None
        return
    # 中断した期間は、まだ始まっていなくても、いまの期間の続きである。
    data["periods"] = [p for p in data["periods"] if p["from"] > at and not p.get("paused")]
    for window in data["daily"]:
        if window in quiet or not quiet:
            hour, minute = map(int, window["until"].split(":"))
            end = now.replace(hour=hour, minute=minute)
            data["talk_until"] = max(data["talk_until"] or "", (end if end > now else end + timedelta(days=1)).strftime(FORMAT))


def change(args: dict) -> dict:
    """渡された項目だけを変える。"""
    now = datetime.now(JST)
    with lock:
        data = current(now)
        # Claude は、時刻だけを渡して、quiet を省くことがある。
        quiet = args.get("quiet") or ("on" if args.get("quiet_until") or args.get("quiet_minutes") else None)
        if quiet == "on":
            add_quiet(data, args, now)
        elif quiet == "resume":
            until = args.get("quiet_until")
            resume(data, now, (exactly(until) or meant(until, now, now)) if until else None)
        elif quiet == "cancel_daily":
            # 1 つだけやめるときに、全部を消して残りを登録し直すと、「夜の分も消えてしまったから、入れ直した」と話す。
            at = meant(args["quiet_from"], now, now).strftime(TIME_FORMAT) if args.get("quiet_from") else None
            data["daily"], data["talk_until"] = [w for w in data["daily"] if at and not in_window(w, at)], None
        elif quiet == "cancel_later":
            data["periods"] = [p for p in data["periods"] if p["from"] <= now.strftime(FORMAT) or p.get("paused")]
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
    "「毎週月曜は」のような曜日ごとの繰り返しと、利用者がしていることを条件にした登録はできないので、頼まれたら、できないと伝え、毎日の時間帯か、1 回だけの登録を勧める。「月曜の 9 時から 11 時まで」は、次の月曜の 1 回だけなので、登録する。"
    "変える項目だけを渡す。前の登録は残る。引数を渡さなければ、いまの登録を返す。登録したことは記憶のファイルに書かない。"
    "頼む言い方をされたときだけ使う。「疲れた」「集中が切れた」「静かなほうが好き」のような様子や好みの話や、ほかの人や物のことでは使わない。",
    {"type": "object", "properties": {
        "quiet": {"type": "string", "enum": ["on", "resume", "cancel_daily", "cancel_later"], "description":
                  "on: 静かにする期間か時間帯を足す。resume: 「もう話していいよ」「いまは話していい」。いま静かにしているのをやめる。「今夜だけは話していい」のように、毎日の時間帯を 1 回だけ飛ばすときも使う。毎日の時間帯は、その次の回から戻る。"
                  "cancel_daily: 毎日の時間帯を、これからずっとやめる。いくつかあるうちの 1 つだけなら、その始まりの時刻を quiet_from に渡す（ほかの時間帯は残る）。cancel_later: 明日からの分など、まだ始まっていない期間をやめる。"},
        "quiet_until": {"type": "string", "description": "話すのを再開する時刻。発言に添えた文に、日付と時刻で書くとあれば、YYYY-MM-DD HH:MM で書く。ほかは、発言の「〇時まで」の時刻を、すぐ前に付いた言葉ごと書き写す。「10 時まで」なら 10時、「朝の 7 時半まで」なら 朝の7時半、「明日の昼の 1 時まで」なら 明日の昼の1時。付いていない言葉を足さない。「明日は早起きだから、10 時まで」も、10時。どの日の、午前か午後かは、いまの時刻から登録のときに決まるので、考えず、聞き返さず、すぐに登録する。「明日は休みだから、9 時まで寝かせて」のように、朝に起きる時刻なら 朝の9時。「7 時に起きるから、それまで」なら 7時、「日付が変わるまで」は 0時。「明日の朝まで」「夕方まで」「晩ごはんまで」のように数字が無ければ、明日の朝の7時、夕方の5時、夜の7時 のように、ふつうその言葉が指す時刻にして書く。利用者が終わりの時刻を決めたときだけ渡す。「しばらく」「いまは」「今日は」「明日は一日」のように決めていなければ省く。省くと、その日が終わって朝になるまで。"},
        "quiet_minutes": {"type": "integer", "description": "「3 時間くらい」のように、長さで言われたとき、いまから何分間か。quiet_until の代わりに渡す。「ちょっと」「少し」「もう少し」のように、短い間だと言われたら 60。"},
        "quiet_from": {"type": "string", "description": "いまからでないときの、静かにし始める時刻。quiet_until と同じように、発言の「〇時から」を書き写す。「月曜の 9 時から 11 時まで」なら 月曜の9時。「明日は一日」なら 明日の0時。「3 時に電話があるから、4 時まで」のように、用事の時刻を言われただけなら、いまからなので省く。"},
        "daily": {"type": "boolean", "description": "「夜の 10 時から朝の 7 時までは話しかけないで」のように、毎日同じ時間帯なら true。quiet_from と quiet_until は、日を付けずに、夜の10時、朝の7時のように、言われていなくても、朝、昼、夜のどれかを付けて書く。「毎日」「毎晩」「いつも」と言われたか、理由を言わずに「10 時から 7 時までは」と決まりのように言われたときに使う。「寝るから」「仕事だから」「会議だから」のように、いまの理由を言われた範囲は、1 回だけなので使わない。"},
        "no_greeting": {"type": "boolean", "description": "静かにする間、アプリを開いたときのあいさつもいらない、と言われたら true。言われていなければ省く。"},
        "interval_minutes": {"type": "integer", "description": "自分から話す間隔の下限（分）。ふだんは 3 分ほど。「減らして」「控えめに」なら 60、「たまにでいい」「ときどき」なら 180、時間を言われたらその値。0 で元に戻す。1 つの種類の話だけを減らすときは、less を使う。"},
        "avoid": {"type": "array", "items": {"type": "string"}, "description": "話さない種類に足すもの。「豆知識」（雑学、由来、何の日を含む）「ニュース」「天気」「クイズ」「予定」「あいさつ」（アプリを開いたときのあいさつを、これからずっといらないとき）は、この語で書く。ほかは短い名詞句。"},
        "less": {"type": "array", "items": {"type": "string", "enum": list(LESS_HOURS)}, "description": "「豆知識は、もう少し少なめでいい」のように、やめるのではなく、1 つの種類だけを減らすもの。"},
        "allow": {"type": "array", "items": {"type": "string"}, "description": "話さない種類と減らす種類から外すもの。登録した語で書く。"},
    }},
)
async def self_talk_set(args: dict) -> dict:
    global doubted, at_once
    try:
        # お礼に添える文を変えても、20 件中 18 件を登録し、話し始めも遅れた（2026-12-27 の再生）。登録を断ると、お礼に似た頼みを落とす。1 回目だけ
        # 聞き返し、頼みだと考えた Claude の 2 回目は登録する。
        period = {key: value for key, value in args.items() if key.startswith("quiet") or key in ("daily", "no_greeting")}
        if args.get("quiet") in (None, "on") and (args.get("quiet") or args.get("quiet_until") or args.get("quiet_minutes")) and doubtful():
            if doubted[0] is not said:
                doubted = said, []
            # 2 つの登録を同時に呼ばれたら、どちらも保留する。
            if period not in doubted[1] and len(doubted[1]) < 2:
                doubted[1].append(period)
                if rest := {key: value for key, value in args.items() if key not in period}:
                    change(rest)
                data = current(datetime.now(JST))
                missing = "いまの登録に無い時刻のことを頼まれたと思えるなら、まだ登録していないと伝え、静かにするかを聞く。" if data["periods"] or data["daily"] else "静かにする登録は、いまは無い。利用者が、これから静かにしてもらえると思っているようなら、まだ登録していないと伝え、静かにするかを聞く。"
                return reply("まだ登録していない。この発言は、静かにしていることへのお礼や感想か、ほかの人の話か、前の頼みの確認か、話してよい時間の話で、新しい頼みではないようだ。そうなら、もう登録せず、静かにする約束もせずに、"
                             f"発言に返事をする。これから静かにする新しい頼みだと言えるときだけ、同じ引数で、もう一度使う。{missing}{registered(data)}")
        before = current(datetime.now(JST))
        data = change(args) if args else before
        if period:
            # 1 つの発言で何度か変えたときは、最初に変える前に戻す。
            at_once = said, at_once[1] if at_once and at_once[0] is said else before, data, datetime.now(JST)
        text = describe(data)
        until = None if args.get("daily") or args.get("quiet") == "resume" else args.get("quiet_until")
        if until and spoken(until)[:2] == (None, None) and data["periods"]:
            # 伝えないと、「明日」が用事の日の頼みで、明日の朝のことだったと考えて登録し直す（2026-12-26 の再生で 36 件中 13 件）。
            text = f"「{until}まで」は、次に来る {data['periods'][-1]['until']} までのこととして、正しく登録した。登録し直さず、この時刻を伝える。" + text
        if args.get("quiet_from") and not args.get("daily") and data["periods"] and data["periods"][-1]["from"] <= datetime.now(JST).strftime(FORMAT):
            text = "言われた始まりの時刻は過ぎているので、いまから、終わりの時刻まで、正しく登録した。" + text
        return reply(text)
    except ValueError as e:
        return reply(str(e), error=True)


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[self_talk_set])
