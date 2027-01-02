"""リマインダーとタイマー（Item 85）。登録と取り消しは Claude のツール、時刻の計算と保存はここで行う。"""
import json
import logging
import os
import secrets
import tempfile
import threading
from datetime import datetime, timedelta, timezone
from pathlib import Path

from claude_agent_sdk import create_sdk_mcp_server, tool
from dateutil.rrule import rrulestr

logger = logging.getLogger("uvicorn.error")

# 日本は夏時間が無いので、tzdata の無いイメージでも使える固定のオフセットにする。
JST = timezone(timedelta(hours=9))
# 有効な登録の上限。ChatGPT Tasks は有効なタスクを 3〜15 件に限り、iOS は保留できるローカル通知を 64 件に限る。
LIMIT = 10
# RRULE のうち受け付ける部分。DAILY と WEEKLY を、時刻と曜日で絞るものだけにする。
RRULE_KEYS = {"FREQ", "BYDAY", "BYHOUR", "BYMINUTE"}
RRULE_FREQS = {"DAILY", "WEEKLY"}
SERVER_NAME = "reminders"
TOOL_NAMES = [f"mcp__{SERVER_NAME}__reminder_{name}" for name in ("add", "list", "cancel")]

# 話し終えた 1 回きりの登録を残す秒数。人が戻ってきたときの再通知（repeat=1）が、話す内容を引くのに使う。
FIRED_KEEP_SECONDS = 24 * 60 * 60

# 保存先。relay.py が、記憶の MEMORY_STATE と同じく、ボリュームの下（/data）に置いた値で差し替える。
path = Path(os.environ.get("RELAY_REMINDERS") or Path(tempfile.gettempdir()) / "reminders.json")


# relay.py の fired のエンドポイントは FastAPI のスレッドプール、add と cancel はイベントループで動き、どちらも load から save まで
# を続けて行う。ファイルをロックしても、読んでから書くまでの間に別の変更が挟まるので、その区間全体を 1 つのロックで囲む。
lock = threading.Lock()


def load() -> list[dict]:
    try:
        return json.loads(path.read_text())
    except FileNotFoundError:
        return []


def active(items: list[dict]) -> list[dict]:
    """取り消されず、まだ話していない登録。話した 1 回きりの登録は、再通知のために残すだけで、一覧に含めない。"""
    return [i for i in items if i["rrule"] or i["last_fired_at"] is None]


def kept(items: list[dict], now: datetime) -> list[dict]:
    """active に、話してから FIRED_KEEP_SECONDS 以内の 1 回きりの登録を足したもの。保存するときに、古いものを落とす。"""
    return [i for i in items if i["rrule"] or i["last_fired_at"] is None or now.timestamp() - i["last_fired_at"] < FIRED_KEEP_SECONDS]


# アプリがローカル通知を予約するために、繰り返しの登録について返す、これから先の回の数。
UPCOMING = 6


def view(item: dict, now: datetime | None = None) -> dict:
    """アプリに返す形。due_at は、next_at を過ぎているときの、直近の予定の時刻（何回も過ぎていれば最後の回）。upcoming は、今より後の予定の時刻。"""
    now = now or datetime.now(JST)
    first = datetime.fromtimestamp(item["next_at"], JST)
    rule = parse_rrule(item["rrule"], first) if item["rrule"] else None
    due = (rule.before(now, inc=True) if rule else first) if first <= now else None
    coming = list(rule.xafter(now, count=UPCOMING)) if rule else [first] if first > now else []
    return {**item, "due_at": int(due.timestamp()) if due else None, "upcoming": [int(t.timestamp()) for t in coming]}


def find(reminder_id: str) -> dict | None:
    return next((i for i in load() if i["id"] == reminder_id), None)


def save(items: list[dict]) -> None:
    # 書き込み中に落ちても、前の内容が残るよう、一時ファイルに書いてから置き換える。
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(items, ensure_ascii=False))
    os.replace(temporary, path)


def parse_rrule(rule: str, start: datetime):
    """RRULE の部分集合を検証して、dateutil の rrule にする。"""
    parts = dict(p.split("=", 1) for p in rule.strip().removeprefix("RRULE:").split(";") if "=" in p)
    if not parts or set(parts) - RRULE_KEYS or parts.get("FREQ") not in RRULE_FREQS:
        raise ValueError("rrule は FREQ=DAILY か FREQ=WEEKLY に、BYDAY、BYHOUR、BYMINUTE だけを付けた形にする。")
    return rrulestr(";".join(f"{k}={v}" for k, v in parts.items()), dtstart=start.replace(second=0, microsecond=0))


def next_after(rule: str, moment: datetime) -> datetime:
    return parse_rrule(rule, moment).after(moment)


def describe(item: dict, now: datetime | None = None) -> str:
    """Claude に返す、登録の時刻の文。予定を過ぎてまだ話していないことを書かないと、Claude は過ぎた時刻を、これからの予定として答える。"""
    seen = view(item, now)
    times = [f"{datetime.fromtimestamp(seen['due_at'], JST):%Y-%m-%d %H:%M} の予定を過ぎたが、まだ知らせていない"] if seen["due_at"] else []
    if seen["upcoming"]:
        times.append(f"次は {datetime.fromtimestamp(seen['upcoming'][0], JST):%Y-%m-%d %H:%M}")
    return f"id={item['id']} {'。'.join(times)}" + (f" 繰り返し {item['rrule']}" if item.get("rrule") else "")


def add(text: str, in_minutes: int | None, at: str | None, rrule: str | None, now: datetime | None = None) -> dict:
    with lock:
        return _add(text, in_minutes, at, rrule, now)


def with_minute(rule: str, at: datetime | None) -> str:
    """BYHOUR だけの RRULE に、BYMINUTE を足す。足さないと、dateutil は登録した時点の分で補い、「毎朝 8 時」を 7:37 に登録すると 8:37 になる。"""
    parts = dict(p.split("=", 1) for p in rule.strip().removeprefix("RRULE:").split(";") if "=" in p)
    if "BYHOUR" not in parts or "BYMINUTE" in parts:
        return rule
    minute = at.minute if at and str(at.hour) in [h.strip().lstrip("0") or "0" for h in parts["BYHOUR"].split(",")] else 0
    return f"{rule.strip().rstrip(';')};BYMINUTE={minute}"


def _add(text: str, in_minutes: int | None, at: str | None, rrule: str | None, now: datetime | None) -> dict:
    now = now or datetime.now(JST)
    if not text.strip():
        raise ValueError("text が空。")
    everything = load()
    if len(active(everything)) >= LIMIT:
        raise ValueError(f"登録は {LIMIT} 件まで。reminder_cancel で減らす。")
    if in_minutes is not None:
        if at or rrule:
            raise ValueError("in_minutes は、at と rrule と同時に指定できない。")
        due = now + timedelta(minutes=in_minutes)
    elif at:
        due = datetime.fromisoformat(at)
        due = due.replace(tzinfo=JST) if due.tzinfo is None else due.astimezone(JST)
        if rrule:
            rrule = with_minute(rrule, due)
            # at が rrule に合うなら at 自身が初回。at がすでに過ぎていれば、今より後の最初の回にする。
            rule = parse_rrule(rrule, due)
            due = rule.after(due, inc=True)
            if due <= now:
                due = rule.after(now)
    elif rrule:
        rrule = with_minute(rrule, None)
        due = next_after(rrule, now)
    else:
        raise ValueError("in_minutes か at か rrule のどれかを指定する。")
    if due <= now:
        raise ValueError("過去の時刻は登録できない。")
    item = {
        "id": str(secrets.randbelow(900000) + 100000),
        "text": text.strip(),
        "created_at": int(now.timestamp()),
        "rrule": rrule.strip().removeprefix("RRULE:") if rrule else None,
        "next_at": int(due.timestamp()),
        "last_fired_at": None,
    }
    save([*kept(everything, now), item])
    # 会話の文である text は出さない。
    logger.info("reminder: added %s next_at=%s rrule=%s", item["id"], item["next_at"], item["rrule"])
    return item


def cancel(reminder_id: str) -> None:
    with lock:
        items = load()
        if all(i["id"] != reminder_id for i in active(items)):
            raise ValueError(f"id={reminder_id} の登録は無い。")
        save([i for i in items if i["id"] != reminder_id])
    logger.info("reminder: cancelled %s", reminder_id)


def fired(reminder_id: str, due: int, now: datetime | None = None) -> bool:
    """due の回を話したと保存する。同じ回がすでに保存済みなら何もせず False を返す。"""
    now = now or datetime.now(JST)
    with lock:
        items = load()
        item = next((i for i in items if i["id"] == reminder_id), None)
        if item is None or item["last_fired_at"] == due:
            return False
        if item["rrule"]:
            # 何回も過ぎていても、まとめて 1 回として扱い、今より後の次の回へ進める。
            item["last_fired_at"] = due
            # RRULE に無い時、分、曜日は、起点の値で補われる。今を起点にすると、遅れて話した時刻や曜日に、次の回からずれる。
            rule = parse_rrule(item["rrule"], datetime.fromtimestamp(item["next_at"], JST))
            item["next_at"] = int(rule.after(max(now, datetime.fromtimestamp(due, JST))).timestamp())
            save(items)
        else:
            item["last_fired_at"] = due
            save(kept(items, now))
    logger.info("reminder: fired %s due=%s", reminder_id, due)
    return True


def untold(reminder_id: str, due: int) -> bool:
    """話したと保存した due の回を、まだ話していない回に戻す。合図を受けた時点で保存するので、声が鳴る前に止まったときにアプリが知らせる。
    登録が無ければ False を返す。"""
    with lock:
        items = load()
        item = next((i for i in items if i["id"] == reminder_id), None)
        if item is None:
            return False
        if item["last_fired_at"] == due:
            item["last_fired_at"], item["next_at"] = None, due
            save(items)
    logger.info("reminder: untold %s due=%s", reminder_id, due)
    return True


def reply(text: str, error: bool = False) -> dict:
    return {"content": [{"type": "text", "text": text}], **({"is_error": True} if error else {})}


@tool(
    "reminder_add",
    "リマインダーやタイマーを登録する。時刻の計算はこのツールが日本時間で行う。in_minutes（今から何分後）、"
    "at（日本時間の ISO 8601。例 2026-12-21T08:00）、rrule（繰り返し。例 FREQ=DAILY;BYHOUR=8;BYMINUTE=0）のどれかで時刻を決める。"
    "at と rrule は一緒に指定してもよい（at から数えて最初の回が初回になる）。",
    {
        "type": "object",
        "properties": {
            "text": {"type": "string", "description": "時刻になったときに、何を知らせるか（例: 薬を飲む）"},
            "in_minutes": {"type": "integer", "minimum": 1},
            "at": {"type": "string"},
            "rrule": {"type": "string"},
        },
        "required": ["text"],
    },
)
async def reminder_add(args: dict) -> dict:
    try:
        item = add(args["text"], args.get("in_minutes"), args.get("at"), args.get("rrule"))
    except ValueError as e:
        return reply(str(e), error=True)
    return reply(f"登録した。{describe(item)}")


@tool("reminder_list", "有効なリマインダーとタイマーの一覧を返す。", {"type": "object", "properties": {}})
async def reminder_list(args: dict) -> dict:
    items = active(load())
    if not items:
        return reply("登録は無い。")
    return reply("\n".join(f"{describe(i)} 内容: {i['text']}" for i in items))


@tool(
    "reminder_cancel",
    "リマインダーかタイマーを取り消す。id は reminder_list で調べる。",
    {"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]},
)
async def reminder_cancel(args: dict) -> dict:
    try:
        cancel(args["id"])
    except ValueError as e:
        return reply(str(e), error=True)
    return reply("取り消した。")


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[reminder_add, reminder_list, reminder_cancel])
