"""日記。会話をした日ごとに、その日の会話をもとに、キャラが短い日記を書く。"""
import asyncio
import json
import logging
import os
import re
import tempfile
import time
from collections.abc import Callable, Iterable
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

from claude_agent_sdk import ClaudeAgentOptions, ClaudeSDKClient, ResultMessage, project_key_for_directory

logger = logging.getLogger("uvicorn.error")

# 日本は夏時間が無いので、tzdata の無いイメージでも使える固定のオフセットにする。
JST = timezone(timedelta(hours=9))
# さかのぼって書く日数。relay が止まっていた日と、書くのに失敗した日を、次の確認で書く。
BACKFILL_DAYS = 7
# 1 日分の会話を Claude に渡す文字数の上限。超えたら、その日の後ろの会話を残す。
TRANSCRIPT_LIMIT = 200_000
TIMEOUT_SEC = 5 * 60
PROMPT = (Path(__file__).parent / "diary.md").read_text().strip()
SCHEMA = {
    "type": "object",
    "properties": {"title": {"type": "string"}, "body": {"type": "string"}},
    "required": ["title", "body"],
    "additionalProperties": False,
}
FILE_NAME = re.compile(r"\d{4}-\d{2}-\d{2}")

# 保存先。日付ごとに <日付>.md を置き、1 行目を題、残りを本文にする。会話が無かった日は空のファイルにする。
# relay.py が、ボリュームの下（/data）に置いた値で差し替える。
directory = Path(tempfile.gettempdir()) / "diary"


def path_of(day: date) -> Path:
    return directory / f"{day.isoformat()}.md"


def entries() -> list[dict]:
    """書いた日記を、新しい順に返す。"""
    found = []
    for file in sorted(directory.glob("*.md"), reverse=True):
        text = file.read_text().strip()
        if text and FILE_NAME.fullmatch(file.stem):
            title, _, body = text.partition("\n")
            found.append({"date": file.stem, "title": title.lstrip("# ").strip(), "body": body.strip()})
    return found


def save(day: date, text: str) -> None:
    # 書き込み中に落ちても、途中までの日記が残らないよう、一時ファイルに書いてから置き換える。
    temporary = path_of(day).with_suffix(".tmp")
    temporary.write_text(text)
    os.replace(temporary, path_of(day))


def pending(today: date) -> list[date]:
    """終わった日のうち、まだ書いていない日を、古い順に返す。"""
    days = [today - timedelta(days=n) for n in range(BACKFILL_DAYS, 0, -1)]
    return [day for day in days if not path_of(day).exists()]


def transcripts(workdir: str, days: Iterable[date], line_of: Callable[[str, object], str]) -> dict[date, str]:
    """日ごとの会話を返す。利用者の発言が無い日は空文字。

    SDK の get_session_messages は使わない。メッセージの時刻を返さないので日ごとに分けられず、compaction より前の発言も返さない。
    """
    lines: dict[date, list[tuple[datetime, str]]] = {day: [] for day in days}
    since = datetime.combine(min(lines), datetime.min.time(), JST).timestamp()
    config = Path(os.environ.get("CLAUDE_CONFIG_DIR") or Path.home() / ".claude")
    for file in (config / "projects" / project_key_for_directory(workdir)).glob("*.jsonl"):
        if file.stat().st_mtime < since:
            continue
        with file.open() as opened:
            for raw in opened:
                try:
                    entry = json.loads(raw)
                except ValueError:
                    continue  # 書き込み中の最後の行。
                if entry.get("type") not in ("user", "assistant") or any(
                        entry.get(key) for key in ("isMeta", "isSidechain", "isCompactSummary", "isApiErrorMessage")):
                    continue
                at = datetime.fromisoformat(entry["timestamp"]).astimezone(JST)
                if at.date() not in lines:
                    continue
                line = line_of(entry["type"], (entry.get("message") or {}).get("content", ""))
                if line:
                    lines[at.date()].append((at, line))
    return {
        day: "\n".join(f"[{at:%H:%M}] {line}" for at, line in sorted(said))[-TRANSCRIPT_LIMIT:]
        if any(line.startswith("user: ") for _, line in said) else ""
        for day, said in lines.items()
    }


async def compose(day: date, transcript: str, model: str) -> dict:
    weekday = "月火水木金土日"[day.weekday()]
    # 会話の本文を別の transcript に複製しないよう、保存しない。
    client = ClaudeSDKClient(ClaudeAgentOptions(
        system_prompt=PROMPT.format(day=f"{day.year}年{day.month}月{day.day}日（{weekday}）"),
        model=model,
        setting_sources=[],
        strict_mcp_config=True,
        thinking={"type": "disabled"},
        tools=[],
        output_format={"type": "json_schema", "schema": SCHEMA},
        verbatim_prompts=True,
        cwd=directory,
        extra_args={"no-session-persistence": None},
    ))
    try:
        async with asyncio.timeout(TIMEOUT_SEC):
            await client.connect()
            await client.query(f"<conversation>\n{transcript}\n</conversation>")
            async for message in client.receive_response():
                if isinstance(message, ResultMessage):
                    if message.is_error or not message.structured_output:
                        # result には会話をもとにした文が入りうるので、エラーに含めない。
                        raise RuntimeError(f"no diary: {message.subtype} {message.api_error_status}")
                    return message.structured_output
        raise RuntimeError("no diary: no result")
    finally:
        await asyncio.shield(client.disconnect())


async def write_pending(workdir: str, model: str, line_of: Callable[[str, object], str], idle: Callable) -> None:
    """まだ書いていない日の日記を書く。失敗した日は残し、次の確認でもう一度書く。"""
    days = pending(datetime.now(JST).date())
    if not days:
        return
    said = await asyncio.to_thread(transcripts, workdir, days, line_of)
    for day in days:
        if not said[day]:
            save(day, "")
            continue
        await idle()
        started = time.monotonic()
        try:
            entry = await compose(day, said[day], model)
        except Exception:
            logger.exception("diary: failed to write %s", day)
            continue
        title = " ".join(entry["title"].split())
        save(day, f"# {title}\n\n{entry['body'].strip()}\n")
        # 日記の文は会話の内容なので、ログには文字数だけを出す。
        logger.info("diary: wrote %s (%d chars from %d chars, %.1fs)", day, len(entry["body"]), len(said[day]), time.monotonic() - started)
