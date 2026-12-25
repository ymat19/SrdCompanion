"""やることリストと、集中した時間の記録。項目の追加と完了は Claude のツールとアプリ、集中の時間はアプリが送る。

既製のタスク管理（Todoist、CalDAV サーバーなど）を使わないのは、項目と集中の時間を 1 つの場所で結び付けられず、アカウントか
サーバーがもう 1 つ要るためである。保存と排他の方式は reminders.py と同じにする。
"""
import json
import logging
import os
import secrets
import tempfile
import threading
import time
from datetime import datetime
from pathlib import Path

from claude_agent_sdk import create_sdk_mcp_server, tool

from reminders import JST, reply

logger = logging.getLogger("uvicorn.error")

# 終えていない項目の上限。1 つの返答で読み上げられ、iPad の一覧でも見渡せる数にする。
LIMIT = 30
# ELF-MN1 の 2 行に収まる長さではなく、保存する上限。長い項目は、画面が末尾を省く。
TITLE_LIMIT = 60
# 1 回の集中の上限（アプリの設定の最大は 60 分）。壊れた値で、集計を崩さない。
FOCUS_LIMIT_SECONDS = 2 * 60 * 60
SERVER_NAME = "todos"
TOOL_NAMES = [f"mcp__{SERVER_NAME}__todo_{name}" for name in ("add", "list", "start", "done", "remove")]

# 保存先。relay.py が、ボリュームの下（/data）に置いた値で差し替える。
path = Path(os.environ.get("RELAY_WORK") or Path(tempfile.gettempdir()) / "work.json")
lock = threading.Lock()


def load() -> dict:
    try:
        return json.loads(path.read_text())
    except FileNotFoundError:
        return {"todos": [], "current": None, "focus": []}
    except json.JSONDecodeError:
        # ValueError のままだと、受け付けられない値として 422 を返し、アプリが集中の記録を破棄する。項目の内容を含む元の例外は残さない。
        raise RuntimeError("work.json を読めない") from None


def save(data: dict) -> None:
    # 書き込み中に落ちても、前の内容が残るよう、一時ファイルに書いてから置き換える。
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(data, ensure_ascii=False))
    os.replace(temporary, path)


def is_open(todo: dict) -> bool:
    return todo["done_at"] is None


def find(data: dict, key: str) -> dict:
    """id か内容で、終えていない項目を 1 つに決める。声で頼まれた内容は言い回しが揺れるので、部分一致も 1 件だけなら認める。"""
    key = key.strip()
    todos = [t for t in data["todos"] if is_open(t)]
    if not key:
        raise ValueError("項目が空。")
    for matches in (
        [t for t in todos if t["id"] == key],
        [t for t in todos if t["title"] == key],
        [t for t in todos if key in t["title"] or t["title"] in key],
    ):
        if len(matches) == 1:
            return matches[0]
        if matches:
            break
    raise ValueError(f"「{key}」に当たる項目が 1 つに決まらない。いまの項目: {titles(data)}")


def titles(data: dict) -> str:
    return "、".join(f"{t['title']}（id={t['id']}）" for t in data["todos"] if is_open(t)) or "無し"


def _add(data: dict, title: str) -> dict:
    title = " ".join(title.split())[:TITLE_LIMIT]
    if not title:
        raise ValueError("title が空。")
    todos = [t for t in data["todos"] if is_open(t)]
    if same := next((t for t in todos if t["title"] == title), None):
        return same
    if len(todos) >= LIMIT:
        raise ValueError(f"やることは {LIMIT} 件まで。終えた項目を todo_done にするか、todo_remove で減らす。")
    todo = {"id": str(secrets.randbelow(900000) + 100000), "title": title, "created_at": int(time.time()), "done_at": None}
    data["todos"].append(todo)
    return todo


def add(title: str) -> dict:
    with lock:
        data = load()
        todo = _add(data, title)
        save(data)
    # 会話の文である title は出さない。
    logger.info("todo: added %s", todo["id"])
    return todo


def start(key: str | None) -> dict | None:
    """集中で取り組む項目を決める。None なら、決めていない状態に戻す。"""
    with lock:
        data = load()
        todo = find(data, key) if key else None
        data["current"] = todo["id"] if todo else None
        save(data)
    logger.info("todo: current %s", todo["id"] if todo else None)
    return todo


def start_or_add(title: str) -> dict:
    """声で答えた作業を、いまの項目にする。リストに無ければ足す。"""
    with lock:
        data = load()
        try:
            todo = find(data, title)
        except ValueError:
            todo = _add(data, title)
        data["current"] = todo["id"]
        save(data)
    logger.info("todo: current %s", todo["id"])
    return todo


def _finish(data: dict, todo: dict) -> None:
    todo["done_at"] = int(time.time())
    # 間違えて終えた項目を戻したとき（reopen）に、残りの集中もこの項目に付ける。
    todo["was_current"] = data["current"] == todo["id"]
    _leave(data, todo)


def _leave(data: dict, todo: dict) -> None:
    if data["current"] == todo["id"]:
        data["current"] = None


def _remove(data: dict, todo: dict) -> None:
    data["todos"].remove(todo)
    _leave(data, todo)


def _settle(todo_id: str, change) -> bool:
    """アプリの一覧からの操作。声で先に終えた項目への操作と、2 回目の要求は、何も変えずに成功にする。項目が無ければ False。"""
    with lock:
        data = load()
        todo = next((t for t in data["todos"] if t["id"] == todo_id), None)
        if todo and is_open(todo):
            change(data, todo)
            save(data)
            logger.info("todo: settled %s", todo_id)
    return todo is not None


def finish_by_id(todo_id: str) -> bool:
    return _settle(todo_id, _finish)


def reopen(todo_id: str) -> bool:
    """間違えて終えた項目を、一覧に戻す。項目が無ければ False。"""
    with lock:
        data = load()
        todo = next((t for t in data["todos"] if t["id"] == todo_id), None)
        if todo and not is_open(todo):
            todo["done_at"] = None
            # 終えたあとに別の項目を選んでいたら、そちらを続ける。
            if todo.pop("was_current", False) and data["current"] is None:
                data["current"] = todo_id
            save(data)
            logger.info("todo: reopened %s", todo_id)
    return todo is not None


def remove_by_id(todo_id: str) -> bool:
    return _settle(todo_id, _remove)


def done(key: str | None) -> dict:
    """項目を終える。key が無ければ、いま取り組んでいる項目。"""
    with lock:
        data = load()
        if not key and not data["current"]:
            raise ValueError(f"いま取り組んでいる項目が決まっていない。どれを終えたかを title で指定する。いまの項目: {titles(data)}")
        todo = find(data, key or data["current"])
        _finish(data, todo)
        save(data)
    logger.info("todo: done %s", todo["id"])
    return todo


def remove(key: str) -> dict:
    with lock:
        data = load()
        todo = find(data, key)
        _remove(data, todo)
        save(data)
    logger.info("todo: removed %s", todo["id"])
    return todo


def record_focus(started_at: int, seconds: int, todo: str | None, part: bool = False) -> bool:
    """集中した時間を保存する。始めた時刻が同じ記録は、届いた値に書き換える。アプリは、集中の途中でも 1 分ごとに送り、届くまで送り直す。
    part は、途中で項目を替えたあとの記録。回数に数えない。"""
    if not 0 < seconds <= FOCUS_LIMIT_SECONDS:
        raise ValueError("seconds が範囲の外。")
    # 日付に変換できない時刻を 1 件でも保存すると、以後の view がすべて失敗する。端末の時計のずれは 1 日まで認める。
    if not 0 < started_at <= time.time() + 24 * 60 * 60:
        raise ValueError("started_at が範囲の外。")
    with lock:
        data = load()
        record = {"started_at": started_at, "seconds": seconds, "todo": todo, "part": part}
        same = next((f for f in data["focus"] if f["started_at"] == started_at), None)
        if same == record:
            return False
        if same is None:
            data["focus"].append(record)
        else:
            same.update(record)
        save(data)
    logger.info("focus: recorded %ds", seconds)
    return True


def focus_seconds(data: dict, todo_id: str) -> int:
    return sum(f["seconds"] for f in data["focus"] if f["todo"] == todo_id)


def spent_on(data: dict, todo_id: str) -> str:
    """声で読む形の、集中した時間の合計。1 分より短ければ空。"""
    hours, minutes = divmod(focus_seconds(data, todo_id) // 60, 60)
    return " ".join([*([f"{hours} 時間"] if hours else []), *([f"{minutes} 分"] if minutes else [])])


def view() -> dict:
    """アプリに返す形。days は、日本時間の日付ごとの、集中の秒数と回数と、終えた項目の数。"""
    data = load()
    days: dict[str, dict] = {}

    def day(at: int) -> dict:
        date = datetime.fromtimestamp(at, JST).strftime("%Y-%m-%d")
        return days.setdefault(date, {"date": date, "seconds": 0, "sessions": 0, "done": 0})

    for f in data["focus"]:
        entry = day(f["started_at"])
        entry["seconds"] += f["seconds"]
        entry["sessions"] += not f.get("part")
    for t in data["todos"]:
        if not is_open(t):
            day(t["done_at"])["done"] += 1
    return {
        "todos": [{"id": t["id"], "title": t["title"], "seconds": focus_seconds(data, t["id"])} for t in data["todos"] if is_open(t)],
        "current": data["current"],
        "days": [days[d] for d in sorted(days)],
    }


def get(todo_id: str) -> dict | None:
    """終えた項目も含めて返す。合図の文に、項目の内容を入れるのに使う。"""
    data = load()
    todo = next((t for t in data["todos"] if t["id"] == todo_id), None)
    return {**todo, "spent": spent_on(data, todo_id)} if todo else None


def praise(todo: dict) -> str:
    spent = spent_on(load(), todo["id"])
    spent = f"この項目に集中した時間は、合わせて {spent}。" if spent else ""
    return f"「{todo['title']}」を終えた。{spent}終えた内容を挙げて褒める。"


def by_title(description: str, required: bool = True) -> dict:
    return {"type": "object", "properties": {"title": {"type": "string", "description": description}}, "required": ["title"] if required else []}


def _tool(name: str, description: str, schema: dict, run):
    @tool(name, description, schema)
    async def handler(args: dict) -> dict:
        try:
            return reply(run(args))
        except ValueError as e:
            return reply(str(e), error=True)
    return handler


def _list(args: dict) -> str:
    data = load()
    current = next((t["title"] for t in data["todos"] if t["id"] == data["current"]), "決めていない")
    return f"やること: {titles(data)}。いま取り組んでいる項目: {current}"


def server():
    return create_sdk_mcp_server(SERVER_NAME, tools=[
        _tool("todo_add", "やることリストに項目を足す。", by_title("短い名詞句（例: 資料作り）"),
              lambda args: f"「{add(args['title'])['title']}」を足した。"),
        _tool("todo_list", "やることリストの、終えていない項目を返す。", {"type": "object", "properties": {}}, _list),
        _tool("todo_start", "これから（またはいま）の集中で取り組む項目を決める。リストに無ければ足す。", by_title("項目の内容か id"),
              lambda args: f"いまの項目を「{start_or_add(args['title'])['title']}」にした。"),
        _tool("todo_done", "項目を終えたことにする。title を省くと、いま取り組んでいる項目を終える。", by_title("項目の内容か id", required=False),
              lambda args: praise(done(args.get("title")))),
        _tool("todo_remove", "終えていない項目を、終えずにリストから消す。", by_title("項目の内容か id"),
              lambda args: f"「{remove(args['title'])['title']}」を消した。"),
    ])
