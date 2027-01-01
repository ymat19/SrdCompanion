"""サブスクリプションの利用上限（5 時間と週）に達している間の、状態と、Claude の代わりに話す文。

2026-12-27 に週の上限に達し、2027-01-01 の 0 時に解除されるまで、話しかけても返答できなかった（39 回）。アプリは「通信の状態を確認して、
もう一度話しかけてください」と表示し、待てば戻ることも、いつ戻るかも、利用者に伝わらなかった。
"""
from datetime import datetime, timedelta
import json
from pathlib import Path
import re

from claude_agent_sdk import RateLimitInfo, ResultMessage

from diary import JST

# 解除の時刻が分からないときに、自分から話すのを控える時間。
UNKNOWN = timedelta(minutes=10)
# Claude Code が返す文。「You've hit your weekly limit · resets Jan 1, 2027, 12am (Asia/Tokyo)」など。
MESSAGE = re.compile(r"\bhit your\b.*\blimit\b|\blimit\b.*\bresets\b|\bout of\b.*\busage\b", re.IGNORECASE)

until: datetime | None = None  # 上限が解ける時刻
known = False  # until が、Claude Code から受け取った時刻か


def learn(info: RateLimitInfo) -> None:
    """Claude Code は、上限に達したことと解ける時刻を、ResultMessage の前に RateLimitEvent で知らせる。"""
    global until, known
    if info.status == "rejected" and info.resets_at:
        until, known = datetime.fromtimestamp(info.resets_at, JST), True


def hit(result: ResultMessage) -> bool:
    """失敗の理由が利用上限か。429 には、少し待てば通る、要求の速さの制限もある。"""
    global until, known
    if result.api_error_status != 429 or not MESSAGE.search(result.result or ""):
        return False
    if not reached():
        until, known = datetime.now(JST) + UNKNOWN, False
    return True


def clear() -> None:
    global until, known
    until, known = None, False


def reached() -> bool:
    return until is not None and datetime.now(JST) < until


def describe(at: datetime, now: datetime) -> str:
    at = (at + timedelta(seconds=59)).replace(second=0, microsecond=0)
    days = (at.date() - now.date()).days
    day = ("今日", "明日")[days] if 0 <= days <= 1 else f"{at.month}月{at.day}日"
    return f"{day}の{'午前' if at.hour < 12 else '午後'}{at.hour % 12}時{f'{at.minute}分' if at.minute else ''}"


def sentence(polite: bool = False, asked: bool = True) -> str:
    """asked は、利用者の発言への返事か。アプリを開いたときの合図では、利用者はまだ何も言っていない。"""
    when = f"{describe(until, datetime.now(JST))}ごろ" if until and known else "しばらくしたら"
    if polite:
        again = "またお話しできるようになるので、そのときに、もう一度お願いします。" if asked else "またお話しできるようになります。"
        return f"[face:Sorrow]ごめんなさい。クロードの利用上限に達していて、いまは、お返事も、頼まれたこともできません。{when}、{again}"
    again = "また話せるようになるから、そのときに、もう一度言ってね。" if asked else "また話せるようになるよ。"
    return f"[face:Sorrow]ごめんね、クロードの利用上限に達していて、いまは返事も、頼まれたこともできないんだ。{when}、{again}"


NOTE = ("最後に届いた発言か合図より前に、Claude の利用上限に達していて答えられなかった発言や合図が残っている。もう過ぎた話なので、それらには答えず、"
        "最後に届いたものにだけ答える。答えられなかった発言の中に、登録などの頼みごとがあれば、まだ何もしていないので、答えたあとに、いまも必要かを短く尋ねる。")


def note(transcript: Path | None, last: str | None = None) -> str:
    """答えられなかった発言は、transcript に残り、次の発言と 1 つのメッセージになって Claude に届く。伝えないと、全部に答え始める。

    last があれば、その ID のメッセージより後は、会話から外してある。"""
    limited = False  # transcript の最後の返答が、利用上限の失敗か
    told = False  # 最後に答えられたあとに、NOTE を伝えたか。失敗した要求に添えた NOTE も会話に残る。
    if transcript and transcript.exists():
        with transcript.open() as opened:
            for raw in opened:
                try:
                    entry = json.loads(raw)
                except ValueError:
                    continue
                if entry.get("type") == "assistant" and not entry.get("isSidechain"):
                    limited = bool(entry.get("isApiErrorMessage") and entry.get("apiErrorStatus") == 429)
                    told = told and limited
                elif NOTE in json.dumps(entry, ensure_ascii=False):
                    told = True
                if last and entry.get("uuid") == last:
                    break
    # 上限の間の要求は、ほとんどが失敗する。毎回添えると、話しかけた数だけ会話にたまる。解ける時刻を過ぎたら、答える発言のすぐそばに添える。
    return NOTE if limited and not (told and reached()) else ""
