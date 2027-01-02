import asyncio
from collections.abc import AsyncGenerator
from contextlib import asynccontextmanager
from datetime import datetime, timedelta
import json
import logging
import os
import re
from pathlib import Path
import tempfile
import time
from typing import NamedTuple
import uuid

from claude_agent_sdk import (
    ClaudeAgentOptions, ClaudeSDKClient, HookMatcher, RateLimitEvent, ResultMessage, StreamEvent, SystemMessage, get_session_info, get_session_messages,
    list_sessions, project_key_for_directory, tag_session,
)
from fastapi import FastAPI, HTTPException
from fastapi.responses import StreamingResponse
from pydantic import BaseModel

import claude_api
import diary
import limits
import reminders
import search
import wishes
import work
from sentry_setup import init_sentry

logger = logging.getLogger("uvicorn.error")
health = {"claude": "checking", "sentry": init_sentry("relay", propagate_to=[])}

# Claude Code はプロジェクトの CLAUDE.md や設定を cwd から拾うので、何もない場所で動かす。
# 会話の transcript は CLAUDE_CONFIG_DIR の下に、cwd から決まる名前で保存されるので、resume できるよう、
# 再起動しても同じ場所（RELAY_WORKDIR）にする。
workdir = os.environ.get("RELAY_WORKDIR") or tempfile.mkdtemp(prefix="relay-")
os.makedirs(workdir, exist_ok=True)

# Web を調べる方式（Item 63）。空なら調べない（ツールを渡さない）。
RESEARCH_MODES = {
    "": {"tools": [], "max_turns": 1},
    # Claude Code の組み込みのツール。検索は Anthropic の web search で、サブスクリプションの範囲で動く。
    "websearch": {"tools": ["WebSearch", "WebFetch"], "allowed_tools": ["WebSearch", "WebFetch"]},
    # search.py のツール。Claude Code の WebSearch は、結果のタイトルと URL だけを Claude に返し、本文と公開日を返さない。
    # search.py が使う提供元は、結果ごとに本文と公開日を返す。WebSearch は、提供元がどちらも使えないときのために渡す。
    # WebFetch は、limit_research が止めて、search.py がページを読む。
    "free": {"tools": ["WebSearch", "WebFetch"], "allowed_tools": ["WebSearch", "WebFetch", search.TOOL]},
}
research_mode = os.environ.get("RELAY_RESEARCH", "")
if research_mode not in RESEARCH_MODES:
    # 起動を止めると会話もできなくなるので、調べない設定で起動する。
    logger.error("RELAY_RESEARCH=%r is not in RESEARCH_MODES; does not research", research_mode)
    research_mode = ""
RESEARCH_OPTIONS = RESEARCH_MODES[research_mode]
# 会話をまたぐ記憶（Item 78）。OpenCode の home-memory（sst/opencode の packages/core/src/plugin/home-memory.ts、5ea46b1）と
# 同じ方式で、記憶は Markdown のファイルとして置く。DB や埋め込みは使わず、読み込みも自動ではしない。システムプロンプトに
# ディレクトリと使い方を書き、Claude が必要なときに自分で読み書きする。ボリューム（/data）の下に置いて再起動をまたぐ。
FILES_DIR = os.environ.get("RELAY_FILES") or str(Path(workdir).parent / "files")
MEMORY_DIR = os.path.join(FILES_DIR, "memory")
os.makedirs(MEMORY_DIR, exist_ok=True)
MEMORY_STATE = Path(FILES_DIR).parent / "memory-state.json"
# リマインダー（Item 85）の保存先も、再起動をまたぐボリュームの下に置く。
reminders.path = Path(FILES_DIR).parent / "reminders.json"
work.path = Path(FILES_DIR).parent / "work.json"
wishes.path = Path(FILES_DIR).parent / "wishes.json"
# 日記の保存先。記憶の整理が書き換えないよう、FILES_DIR の外に置く。
diary.directory = Path(FILES_DIR).parent / "diary"
diary.directory.mkdir(exist_ok=True)
# 自分から話した発話（Asides）の保存先も、同じ場所に置く。
ASIDES_STATE = Path(FILES_DIR).parent / "asides.json"
MEMORY_TOOLS = ["Read", "Write", "Edit", "Glob", "Grep", "Bash"]
LOCAL_TOOLS = [*MEMORY_TOOLS, *reminders.TOOL_NAMES, *work.TOOL_NAMES, *wishes.TOOL_NAMES]
# allowed_tools の path は、// で始めると絶対パスになる（Claude Code の Permissions）。Write は Edit の rule に、Glob と Grep は
# Read の rule に従う。許可の無いツールは、承認を求める相手がいないので拒否される。
MEMORY_ALLOWED = [f"Read(/{FILES_DIR}/**)", f"Edit(/{FILES_DIR}/**)", f"Bash(rm {FILES_DIR}/*)"]
# 会話で日記のことを聞かれたら読み、誤りを指摘されたら直せるようにする。
DIARY_ALLOWED = [f"Read(/{diary.directory}/**)", f"Edit(/{diary.directory}/**)"]
# セッションの最初に渡す記憶の上限。2026-12-25 の記憶は、全部で約 1,100 文字である。
MEMORY_CHARS = 4_000
# 記憶を消すための Bash。OpenCode は shell の rm で消す（home-memory は専用のツールを持たない）。allowed_tools の Bash の rule は、
# * が空白にも一致するので、rm /data/files/memory/a /data/workdir/b のように、後ろの引数を /data/files の外にできた
# （2026-12-19 に、コンテナで /data/workdir のファイルが消えるのを確認した）。引数の範囲は rule で限れないので、
# PreToolUse フック（guard_memory_bash）で、rm と、memory/ の直下のファイルだけに限る。フラグは、-r（ディレクトリごと消す）を
# 含めて一律に拒否する。'-' で始まる引数を除いて検査すると、rm /data/files/memory -r が通った。
MEMORY_RM = re.compile(r"rm +[\w./*?-]+(?: +[\w./*?-]+)*")
MAINTENANCE_INTERVAL_SEC = 60 * 60
MAINTENANCE_DAY_MS = 24 * 60 * 60 * 1000
MAINTENANCE_TIMEOUT_SEC = 15 * 60
MESSAGE_LIMIT, MESSAGE_HEAD_LIMIT, MESSAGE_TAIL_LIMIT = 4_000, 1_500, 2_500
DAY_LIMIT, TOTAL_LIMIT = 40_000, 200_000
# 会話の文脈がこのトークン数を超えたら、答え終えたあとに圧縮しておく。会話は 1 本がずっと続き、1 時間空くとキャッシュが切れて、
# 次の返答で文脈の全部を 2 倍の重みで書き直す。Claude Code の自動圧縮は、文脈が上限（2026-12-25 の計測で 367,000）に近づくまで
# 始まらず、それまで 1 回の返答で数十万トークンを使う。始まったときも、話し始めまで 33 秒かかり、アプリが要求を打ち切る
# 30 秒を超えた。圧縮した直後の文脈は約 15,000 トークンである。
COMPACT_TOKENS = 40_000
# 答え終えてから、この秒数だけ次の要求が無いときに圧縮を始める。会話が続いている間に始めると、次の返答のたびに圧縮をやめて
# 接続し直すことになり、話し始めが約 1 秒遅くなる。アプリが自分から話す間隔（約 3 分）より、圧縮の約 30 秒を引いても短くする。
COMPACT_IDLE_SEC = 60

# OpenCode の reference/instructions.ts の render() と home-memory.ts の description() の英文から、docs、scripts、skills、
# projects の行を除いたもの。relay の Claude Code には Bash と skills が無く、プロジェクトも 1 つしかない。
MEMORY_INSTRUCTIONS = f"""Project references provide additional directories that can be accessed when relevant.
<available_references>
  <reference>
    <name>files</name>
    <path>{FILES_DIR}</path>
    <description>Your personal workspace for helping this user across all sessions. It persists between conversations. The memory files are loaded into the conversation when it starts, so you already know what they say. Look here only when that text says it was cut off, or when you change a file. Use what you know only when it bears on what the user just said; don't bring up unrelated facts.
- {MEMORY_DIR}: what you know about the user and want to remember: preferences, people, accounts, decisions, corrections they gave you.
Read, write, reorganize and delete anything in it whenever it helps. Keep files small and well named so grep finds them. Don't use it for throwaway scratch work.</description>
  </reference>
  <reference>
    <name>diary</name>
    <path>{diary.directory}</path>
    <description>Your own diary, one file per day named YYYY-MM-DD.md: "# title", a blank line, then the body. After each day ends, the app has you write that day's entry from its conversations; the user reads it in the app. Don't write new entries during a conversation. Read it when the user talks about your diary. If the user says an entry is wrong, fix that entry. If they want it gone, overwrite the file with empty content.</description>
  </reference>
</available_references>"""

# 要求を受けてからこの秒数を過ぎたら、新しいツールの使用を PreToolUse フックで拒否し、それまでに分かったことで答えさせる。
# アプリ（ChatdollKit の AIAvatarKitService.responseTimeoutSec）は、/chat の要求を全体で 30 秒で打ち切る。
# 2026-12-18 の計測で、ツール 1 回と答えの文は合わせて最大 14.4 秒かかったので、30 秒から引いて余裕を見た値にした。
# max_turns で止めると、Claude Code は答えの文を書かずに終わる（error_max_turns）ので使わない。
RESEARCH_DEADLINE_SEC = 14
# 調べ始めたことを api に知らせる OpenAI の function の名前。api（server.py）が同じ名前のツールを AIAvatarKit に登録する。
RESEARCH_FUNCTION = "web_research"
# 調べ物の身振りのタグ。backend/character.md は前置きに付けるよう指示しているが、Claude が付けないことがある。
RESEARCH_TAG = "[anim:research]"
# 調べ終えたツールの結果に足す文。調べる前の一言は、Claude が書くか、書かなければ api の web_research が話す（server.py）。
# api が話した文は Claude の会話に残らないので、知らせないと、Claude は調べたあとに自分で一言を書くことがある。
# character.md と proactive_news.md の指示だけでは、調べる前に書かなかった回をこれで防げない。
PREAMBLE_SPOKEN = ("調べる前の一言は、利用者にもう聞こえている（あなたが書かなかった場合は、アプリが代わりに話した）。"
                   "調べる前の一言を繰り返したり言い換えたりせず、分かった内容から話し始める。"
                   "すべて読み上げられるので、出典の一覧（Sources）は書かず、省いたことも書かない。")
RESEARCH_TOOL_MATCHER = f"WebSearch|WebFetch|{search.TOOL}"
# answer が、調べ始めたときに文字列の代わりに返す値。
RESEARCHING = object()
# 自発的な発話で調べた記事に、「今月中旬に始まる予定」のように、もう過ぎた時期の予定が書いてあると、これからのことのように話す（2026-12-26 の
# レビューで 177 件中 2 件）。
PAST_PLANS = "記事に「〜する予定」とあっても、その時期がいまより前なら、「〜する予定だと伝えられていた」と話す。"
# character.md が返答に入れさせる表情と身振りのタグ。読み上げられないので、前置きを書いたかの判定では文に数えない。
# aiavatar の remove_control_tags は LLMService のインスタンスメソッドで、関数として公開されていない。relay は LLMService を
# 作らないので、それを使わない。
CONTROL_TAG = re.compile(r"\[(?:face|anim):[^\]]*\]")


def spoken(text: str) -> bool:
    """タグと空白を除いて、読み上げる文字が残るか。"""
    return bool(CONTROL_TAG.sub("", text).strip())


class ChatRequest(BaseModel):
    model: str
    messages: list[dict]
    stream: bool = False
    # api（server.py）が、aiavatar の会話の context_id を {"context_id": ...} で、自発的な発話の要求なら "aside": "1" も、話さない合図なら
    # "silent": "1" も入れる。合図の要求には、Claude が答えられないときに代わりに話す文を "fallback"（敬語なら "fallback_polite"）で、利用上限を伝える合図なら
    # "limit_notice": "1" を入れる。
    metadata: dict | None = None


def text_of(content) -> str:
    if isinstance(content, str):
        return content
    return "".join(part.get("text", "") for part in content if part.get("type") == "text")


def continuation_of(messages: list[dict]) -> str | None:
    """最後のメッセージが tool の結果なら、その tool_call_id を返す。

    AIAvatarKit は、relay が返した tool_calls のツールを実行し、結果を足した messages で要求し直す。
    この要求は、調べ始めたところで止めておいた返答の続きを求めている。
    """
    last = messages[-1] if messages else {}
    return (last.get("tool_call_id") or "") if last.get("role") == "tool" else None


def to_prompt(messages: list[dict]) -> tuple[str, str]:
    """OpenAI の messages から、Claude Code に渡すシステムプロンプトと、最後のユーザー発言を取り出す。

    それまでのやり取りは渡さない。Claude Code のセッション（context_id と同じ ID）が持っている。
    """
    system = "\n\n".join(text_of(m["content"]) for m in messages if m["role"] == "system")
    turns = [m for m in messages if m["role"] in ("user", "assistant")]
    if not turns or turns[-1]["role"] != "user":
        raise HTTPException(400, "the last message must be from the user")
    return system, text_of(turns[-1]["content"])


def conversation_of(request: "ChatRequest") -> str | None:
    """要求の context_id（会話）を返す。無いか UUID でなければ None。"""
    context_id = (request.metadata or {}).get("context_id")
    try:
        return str(uuid.UUID(context_id)) if context_id else None
    except ValueError:
        logger.warning("context_id is not a UUID; the conversation is not kept")
        return None


def find_session(conversation: str) -> str | None:
    """会話の transcript（Claude Code のセッション）の ID を返す。無ければ None。

    会話を新しく始めるときは、起動しておいた予備のプロセスで答えるので、セッション ID は context_id と違う。
    対応は、SDK の tag_session でセッションに付けた context_id のタグだけで持つ（自前の表は作らない）。
    ID が context_id と同じセッションは、セッション ID を context_id にして始めていたとき（b63b3b2〜b4339e6）のもの。
    """
    if get_session_info(conversation, directory=workdir):
        return conversation
    for info in list_sessions(directory=workdir):
        if info.tag == conversation:
            return info.session_id
    return None


def unanswered_signals(session: str) -> tuple[bool, str | None]:
    """会話の最後に、Claude が答えなかった合図が残っているか。残っていれば、その前のメッセージの ID（無ければ None）も返す。

    利用上限や障害の間の合図には、relay が代わりの文で答える。合図を会話に残すと、Claude は次の発言より合図に答え、リマインダーを
    もう一度話す（2027-01-01 に、「応じ終えた」と添えても 12 件中 10 件）。resume するときに、この ID までの会話にする。
    """
    messages = get_session_messages(session, directory=workdir)
    end = len(messages)
    for index in range(len(messages) - 1, -1, -1):
        message = messages[index].message
        text = text_blocks(message.get("content")).strip()
        if messages[index].type == "assistant":
            # 失敗を知らせる文は、Claude Code が <synthetic> というモデル名で残す。
            if text and message.get("model") != "<synthetic>":
                break
        elif text.startswith(SIGNAL_PREFIX):
            end = index
        elif text and not text.startswith("[Request interrupted"):
            break
    return end < len(messages), messages[end - 1].uuid if end else None


class Unanswered(NamedTuple):
    """文もツールも出ないうちか、Claude に送る前に取り消され、会話に無い利用者の発言。"""
    prompt: str
    asides: list[dict]  # その発言に添えた、自発的な発話の写し
    memory: bool  # その発言に、記憶を添えたか。添えていなければ、記憶は前の発言に添えてあり、会話に残る。
    unsent: str = ""  # prompt のうち、Claude に送っていない発言。transcript に無いので、外す前の会話にも戻らない。


def before_unanswered(session: str, prompt: str) -> tuple[bool, str | None]:
    """会話の最後が、Claude が何も答えていない prompt か。そうなら、その前のメッセージの ID（無ければ None）も返す。"""
    messages = get_session_messages(session, directory=workdir)
    for index in range(len(messages) - 1, -1, -1):
        content = messages[index].message.get("content")
        blocks = [{"type": "text", "text": content}] if isinstance(content, str) else content or []
        if messages[index].type == "assistant":
            if any(block.get("type") not in ("thinking", "redacted_thinking") for block in blocks):
                break
            continue
        text = text_blocks(content).strip()
        if text == prompt.strip():
            return True, messages[index - 1].uuid if index else None
        if not text.startswith("[Request interrupted"):
            break
    return False, None


def with_unanswered(before: str, prompt: str) -> str:
    """会話から外した発言 before を含む、次の要求の文を返す。

    AIAvatarKit か server.py が、前の発言を改行でつないでいれば、重ねない。つながっていない行だけを前に足す。取り消した要求はもう会話に無いので、
    AIAvatarKit の merge_request_prefix（前の要求と応答を取り消したという知らせ）は除く。
    """
    heads = [wishes.NOT_SAID.match(text).group().split("$Previous", 1)[0] for text in (before, prompt)]
    first, second = ([line.strip() for line in wishes.NOT_SAID.sub("", text).splitlines() if line.strip()] for text in (before, prompt))
    joined = next(count for count in range(min(len(first), len(second)), -1, -1) if first[len(first) - count:] == second[:count])
    return (heads[1] or heads[0]) + "\n".join([*first[:len(first) - joined], wishes.NOT_SAID.sub("", prompt)])


def mark(session: str | None, conversation: str) -> None:
    """セッションに、会話の context_id をタグとして付ける。

    list_sessions はタグを transcript の末尾 64KB（SDK の LITE_READ_BUF_SIZE）からしか読まないので、答え終えるたびに
    付け直し、会話が長くなってもタグが末尾に残るようにする。
    """
    if not session:
        return
    try:
        tag_session(session, conversation, directory=workdir)
    except Exception:
        logger.exception("failed to tag a session")


def memory_rm_allowed(command: str) -> bool:
    """コマンドが、フラグの無い rm だけで、引数のパスを realpath で解決すると、すべて MEMORY_DIR の直下にあるか。"""
    if not MEMORY_RM.fullmatch(command.strip()):
        return False
    paths = command.split()[1:]
    memory = os.path.realpath(MEMORY_DIR)
    return all(not p.startswith("-") and os.path.dirname(os.path.realpath(p)) == memory
               and not os.path.isdir(os.path.realpath(p)) for p in paths)


async def guard_memory_bash(hook_input, tool_use_id, context) -> dict:
    if memory_rm_allowed(hook_input["tool_input"].get("command", "")):
        return {}
    logger.info("memory: denied a Bash command")
    return {"hookSpecificOutput": {
        "hookEventName": "PreToolUse",
        "permissionDecision": "deny",
        "permissionDecisionReason": f"Bash は、{MEMORY_DIR} の直下のファイルを、フラグ無しの rm で消すときだけ使える。",
    }}


def conversation_options(aside: bool) -> dict:
    """RESEARCH_OPTIONS に、記憶のツールを足したもの。aside（自発的な発話）には、調べるツールだけを渡す。

    調べない設定の max_turns: 1 は、ツールを呼ばせないためのものだった。記憶を読むには 2 ターン以上が要るので外す。
    """
    options = {k: v for k, v in RESEARCH_OPTIONS.items() if k != "max_turns"}
    if search.TOOL in options.get("allowed_tools", []):
        options["mcp_servers"] = {search.SERVER_NAME: search.server(ASIDE_SEARCH_RESULTS, ASIDE_RESULT_CHARS) if aside else search.server()}
    options["env"] = dict(options.get("env", {}))
    if aside:
        # Sonnet 5.5 以降は thinking を無効にできず（Claude Code の文書の「Where you can't turn thinking off」）、話し始めが
        # 1 秒ほど遅れる。減らすには effort を下げる。
        options["effort"] = "low"
        # サブスクリプションで使う Claude Code は、キャッシュを 1 時間保持し、書き込みの重みが 2 倍になる。1 回で終わるセッションは
        # 読み直さないので、重みが 1.25 倍の 5 分にする。
        options["env"]["CLAUDE_CODE_PROMPT_CACHE_TTL"] = "5m"
        return options
    options["tools"] = [*options.get("tools", []), *MEMORY_TOOLS]
    options["allowed_tools"] = [*options.get("allowed_tools", []), *MEMORY_ALLOWED, *DIARY_ALLOWED, *reminders.TOOL_NAMES, *work.TOOL_NAMES, *wishes.TOOL_NAMES]
    # リマインダー（Item 85）とやること、自分から話すことへの頼みのツールは、Web を調べるかと無関係に、どのモードでも渡す。
    options["mcp_servers"] = {**options.get("mcp_servers", {}), reminders.SERVER_NAME: reminders.server(), work.SERVER_NAME: work.server(), wishes.SERVER_NAME: wishes.server()}
    return options


# 以前に保存した自発的な発話のセッションのタグ。いまは保存しない。続きに使わないうえ、合図のたびに渡す記憶と発言の写しが、記憶を消した
# あとも残るためである。
ASIDE_TAG = "aside"
# 自発的な発話の検索で受け取る結果の数と、1 件の文字数。話すのは 1 つの事実だけなので、会話の検索より減らす。
ASIDE_SEARCH_RESULTS, ASIDE_RESULT_CHARS = 3, 900


class Asides:
    """自分から話した発話のうち、利用者の会話にまだ伝えていないもの。

    自発的な発話は、利用者の会話とは別のセッションで作る。同じセッションで続けると、合図ごとの材料と検索の結果（1 件で約 1 万
    トークン）が会話に残り、1 時間空いてキャッシュが切れるたびに全部を書き直す（2026-12-25 の再生で、使うトークンが約 6 倍に
    なった）。話した文だけを、次に利用者が話したときに会話へ伝える。デプロイで忘れないよう、ファイルに残す。
    """
    LIMIT = 10

    def __init__(self, path: Path) -> None:
        self.path = path
        try:
            self.spoken: dict[str, list[dict]] = json.loads(path.read_text())
        except (OSError, ValueError):
            self.spoken = {}

    def start(self, conversation: str) -> dict:
        """これから話す発話を登録する。話している途中で利用者が話しても伝えられるよう、text は、話すたびに書き足す。"""
        entry = {"at": datetime.now(diary.JST).strftime("%m/%d %H:%M"), "text": ""}
        self.spoken[conversation] = [*self.spoken.get(conversation, []), entry][-self.LIMIT:]
        return entry

    def save(self) -> None:
        temporary = self.path.with_suffix(".tmp")
        temporary.write_text(json.dumps(self.spoken, ensure_ascii=False))
        temporary.replace(self.path)

    def put_back(self, conversation: str, entries: list[dict]) -> None:
        """伝えた発言を会話から外したので、もう一度伝える。"""
        if entries:
            self.spoken[conversation] = [*entries, *self.spoken.get(conversation, [])][-self.LIMIT:]

    def take(self, conversation: str) -> str:
        """会話に伝える文を返し、伝えたものとして消す。"""
        lines = [f"- {e['at']} {text}" for e in self.spoken.pop(conversation, [])
                 if (text := " ".join(CONTROL_TAG.sub("", e["text"]).split()))]
        if not lines:
            return ""
        self.save()
        return ("利用者が前に話してから今までに、あなたは自分から次のことを話した（古い順）。利用者には聞こえている。"
                "利用者が直前に聞いたのは、いちばん下の発話である。途中で切れているものは、利用者がそこで遮った。"
                "利用者の発言がこれへの返事か、「いまの」「さっきの」のように指しているときは、いちばん下の発話の続きとして答える。"
                "関係が無ければ、触れない。あなたがしていたと話した行動は、本当のことなので、取り消したり謝ったりしない。\n" + "\n".join(lines))


asides = Asides(ASIDES_STATE)
# character.md に書くと、ポモドーロ、やること、リマインダーの合図でも「利用者が知らなかったことを、必ず 1 つ入れる」に従い、関係の無い
# 豆知識を話す（2026-12-25 の再生で、項目の無い合図 10 件中 7 件）。自発的な発話を作るセッションにだけ渡す。
ASIDE_INSTRUCTIONS = (Path(__file__).parent / "character_aside.md").read_text().strip()


# 話さない文を取り除く規則。どれも、質問への返事に同じ文字が出るので（コメントの書き方の「//」、HTML の <br>、パスの \ など）、Claude が
# 実際に書いた形にだけ一致させる。位置や形を問わずに除くと、返事が途中で切れる。迷う形は、除かずに残す。
#
# Claude は、返答の最後に、ツールの呼び出しの閉じタグ（</parameter>）や </br> を書くことがある（2026-12-25 の計測では、transcript の
# 文そのものに入っていた。ポモドーロの開始の質問に答えて todo_start を使ったあとの返答で 25 件中 2 件、本番の返答で約 640 件中 1 件）。
# 混ざるのは、文の終わりか行の先頭だけである。「改行には </br> タグを使うよ」のように、文の途中にあるものは、そのタグについての返事なので残す。
# ツールのタグのほかにも、</result> や </assistant> のような閉じタグだけを最後に書くことがある（本番の返答 842 件中 3 件。2027-01-02 の
# </result> は、アプリが 1 つの区切りとして /synthesize に送信し、Aniwaffle が「Waffle のタグではない」と 400 で断った）。名前は決まって
# いないので、文の終わりか行の先頭にある閉じタグは、名前が小文字と「:」「_」の 24 文字以内なら、どの名前でも除く（PARTIAL が保留する範囲と
# 同じ）。ほかの位置や名前のタグは残り、声にするときに server.py の UNSPEAKABLE_TAG が除く。
TOOL_TAG = r"(?:antml:)?(?:parameter|invoke|function_calls|function_results?)"
MARKUP = re.compile(rf"""(?:(?<=[。！？!?\n\]>…♪〜])|(?<=[。！？!?\]][ \t]))(?:</?{TOOL_TAG}(?:\s[^<>]{{0,200}})?>|</[a-z][a-z:_]{{0,23}}>)(?![ \t]*(?:[はがをもとのにでっ、，」』`"']|じゃな))""")
UNCLOSED_MARKUP = re.compile(rf"""(?<![「『`"'])</?{TOOL_TAG}(?:\s[^<>]*)?\Z""")
# WebSearch の結果には、最後に「Sources:」で出典を並べる指示が付く。character.md で断っても、「Sources: 出典は省くね」のように書くことが
# ある（2026-12-25 の再生で、約 200 件に 1 件）。調べたあとか、自発的な発話の、行の先頭にあるものだけを、返事の終わりまで除く。
SOURCES = re.compile(r"(?<=\n)[ \t]*\**Sources?\**[:：]")
# 文末の指示を守れなかったときに、「//直します。//」と書いて言い直すことがある（同じく 1 件）。言い直しは同じ内容なので、終わりまで除く。
REDONE = re.compile(r"//[^/\n「」]{0,12}直します。?//")
# 自発的な発話では、話し終えたあとに「//週末の旅行の話は、日が合わないので触れない」のようなメモを書く（同じ合図を続けた再生で 30 件に 2 件）。
# 会話の返事では、改行のあとに「// 合計を計算する」とコードの例を書くので、除かない。
ASIDE_MEMO = re.compile(r"(?<=[。！？!?\n])[ \t]*//")
# 身振りのタグの括弧に \ を付けることや、括弧を全角で書くことがある（2026-12-25 の再生で 1 件）。アプリはタグとみなさず、声に出す。
MISWRITTEN_TAG = re.compile(r"\\?[\[［]((?:face|anim):[^\[\]［］\\\n]{1,60})\\?[\]］]")
# 「踊ってみせようか？」と誘う文に、踊りのタグを付けることがある（2026-12-26 の再生で、「なにか曲かけて」と「暇だなあ」の 40 件に 4 件）。アプリは、
# 答えを待たずに踊り始める。character.md で断っても残る。
OFFERED_DANCE = re.compile(r"\[anim:dance(?:_full)?\](?![^。！!？?\n]*(?:いいよ|見て))(?=[^。！!？?\n]*[？?])")
PARTIAL_DANCE = re.compile(r"\[anim:dance(?:_full)?\][^。！!？?\n]*\Z")
# ここまでの規則に一致する途中かもしれない末尾。続きが届くまで残す。
PARTIAL = re.compile(rf"""</?(?:{TOOL_TAG}(?:\s[^<>]{{0,200}})?|[a-z:_]{{0,24}})(?:>[ \t]*(?:じゃ?)?|[ \t]*)\Z|/(?:/[^/\n「」]{{0,20}}/?)?\Z"""
                     r"""|\\\Z|\\?[\[［](?:[a-z]{0,4}|(?:face|anim):[^\[\]［］\n]{0,60})\Z""")
# 閉じタグを書きかけて、「2度だよ。/」のように終わることがある（2026-12-25 の再生で 30 件に 2 件）。
STRAY_END = re.compile(r"(?<=[。！？!?\n])(?:</?|/)\Z")
# 自発的な発話で、「…だそうで。ただし「そうで」は避けるべきなので、修正します。」と書いて、同じ話を最初から話し直すことがある（2026-12-26 のレビューで
# 24 件に 1 件）。「はい、直します。」と書いて話し直すこともある（同じ日の再生で 44 件に 1 件）。
MENDED = re.compile(r"(?<=[。！？!?\n])[ \t]*(?:ただし「[^」\n]{1,20}」[^。！？!?\n]*(?:修正|訂正|書き直|言い直)(?:します|する)|はい、(?:直|修正し|書き直|言い直)し?ます)。")
PARTIAL_MENDED = re.compile(r"(?<=[。！？!?\n])[ \t]*(?:た(?:だ(?:し(?:「[^。！？!?\n]{0,60})?)?)?|は(?:い(?:、[^。！？!?\n]{0,8})?)?)\Z")
PARTIAL_SOURCES = re.compile(r"(?<=\n)[ \t]*\**(?:S(?:o(?:u(?:r(?:c(?:es?)?)?)?)?)?)?\**\Z")
# 自発的な発話の最初に、これから話すことの予告や選んだ理由を「〇〇の天気を伝える。」「この話が合いそう。」と書くことがある（2026-12-25 の再生で、約 100 件に 1 件）。
# 「予告を書かない」と指示しても残る。キャラの話す文は、この形で終わらない（同じ再生の全件で確認した）。
PLAN = re.compile(r"^((?:\s*\[[^\]]*\])*)\s*[^。！？!?\n\]]*(?:伝える|話す|選ぶ|選ぶね|(?:話|話題|ニュース)にする[よね]?|添える|触れる|合いそう)。\s*")
# 予告かを見分けるために、最初の文を残しておく長さ。api は 50 文字を超えると読点でも区切って音声にするので、それより短くする。
PLAN_CHARS = 40
# 話の前の段落にある考えは、「電気料金のニュースを選びます。」「一覧では今日が最後の縁日とある。」のように、キャラの口調でない文で終わる。
# 「おやすみなさい。」「いただきます。」のようなあいさつと、「寒い。」「雪だ。」のような短い文も、同じ終わり方をする。実際に書いた考えは、短くても 14 文字ある。
THOUGHT = re.compile(r"\s*(?:\[[^\]]*\]\s*)*(?=[^。\n]{10})[^。！？!?\n\]]*(?:[るぶぐつぬむ]|(?<!まし)た|(?<=[たなよ])い|(?<![よとろどほ])う|(?<!ろし)く|(?<!ございま)(?<!いただきま)(?<!きま)(?<!で)す|(?<!ん)だ)。\s*")
# 会話でも、ツールを使う前に、手順を「まず現在の登録を確認せず、解除するために登録します。」と書くことがある（2026-12-25 の再生で、頼みへの
# 返事約 250 件に 1 件）。「self_talk_set を先に使って登録する。」と書くこともある（2026-12-26 の再生で 3 件）。踊りの話では、「聞かれただけ
# なので、タグは付けずに答える。」と書くことがある（同じ日の再生で 76 件に 1 件）。「〜を確認します。」だけで一致させると、敬語の言い方を聞かれたときの返事が欠ける。
STEPS = re.compile(r"^((?:\s*\[[^\]]*\])*)\s*[^。！？!?\n\]「]*(?:現在の登録[^。！？!?\n\]「]*します|self_talk_set[^。！？!?\n\]「]*(?:する|します)|タグは付けず[^。！？!?\n\]「]*(?:答える|返す))。\s*")
# relay が「わかった。」と話したあとの文の、同じ返事。「もう聞こえている」と伝えても、23 件に 10 件ほど残る（2026-12-25 の再生）。
ACCEPTED_AGAIN = re.compile(r"^((?:\s*\[[^\]]*\])*)\s*(?:(?:わかった|わかりました|承知しました|かしこまりました|了解しました|了解|うん|はい|オッケー|OK)(?:よ|ね|だよ)?[、。！]\s*)+")
# ツールの使用を待たずに「わかった。」と話したときは、登録の前に書く手順の文も、最初の文ではなくなる。
LEADING_TAGS = r"^((?:\s*\[[^\]]*\])*)\s*"
ACCEPTED_STEPS = re.compile(rf"{LEADING_TAGS}(?:{ACCEPTED_AGAIN.pattern.removeprefix(LEADING_TAGS)}|{STEPS.pattern.removeprefix(LEADING_TAGS)})+")

# 敬語で終わる文と、敬語でない口調で終わる文。「お疲れさま」「1、2、3」のように、どちらでもない文もある。引用した敬語は数えない。
POLITE = re.compile(r"(?:です|ます|ました|ません|ませ|でした|でしょう|ましょう|ください)(?:か|ね|よ)*\Z")
POLITE_WORD = re.compile(r"です|ます|ました|ませ|でした|でしょう|ましょう|ください")
PLAIN = re.compile(r"(?:だ|よ|ね|な|の|さ|かな|っけ|うん|わかった|了解|りょうかい|オッケー|おっけー)\Z")
QUOTED = re.compile(r"「[^」]*」")
# 敬語で話すよう頼む発言。「敬語でメールを書いて」「『行く』を敬語で言うと」は、話し方の頼みではない。
ASKS_POLITE = re.compile(r"\A(?!.*(?:(?<!秘)書|文面|文章|メール|返信|言うと|言ったら|言い方|言い換え|直して|何て|まね|って(?:言わ|頼ま)|(?:話し|しゃべっ|喋っ)て(?:る|い[るた]|た|くれ(?:た(?!ら)|て(?:た|る|い|うれ|あり)))|(?:話|しゃべら|喋ら|お願い|話しかけ|答え)[さら]れ)).*"
                         r"(?:敬語モードを?(?:オン|ON)|(?:敬語(?:モード)?|丁寧語|(?:です.?ます|デス.?マス)(?:調|口調)?|(?:丁寧|ていねい|かしこまった|改まった|礼儀正し(?:い|く))な?(?:言葉づかい|言葉|口調|話し方|感じ))"
                         r"(?:で(?:、|これから|ずっと|も)*(?:お?話|おはな|はな|しゃべ|喋|お願|おねが|よろしく|頼|答え|接し|いて|くれ|[。！!]|\Z)|に(?:して|変え|切り替え|戻|なって(?!た|いた|る|いる))|を?(?:使|つか)って(?!た|いた|る|いる|くれて)|がいい)"
                         r"|(?:丁寧|ていねい|礼儀正し)め?[にくで](?:(?:話して|しゃべって|喋って)(?!くれて|た|いた|る|いる)|お願|おねが))", re.S)
ASKS_PLAIN = re.compile(r"(?:敬語(?:モード)?|丁寧語|(?:です.?ます|デス.?マス)調?).{0,8}(?:やめ|なし|無し|いいよ|いらない|要らない|じゃな|でなくて|使わな|禁止|もう(?:いい|大丈夫)|解除|終わり|終了|オフ|外して|切って)|もう(?:敬語|丁寧語).{0,2}(?:いい|大丈夫)"
                        r"|[タた]メ口|ため口|くだけた|(?:くずし|崩し|砕け)た(?:話し方|口調|感じ|言葉)|(?:フランク|砕けた感じ|カジュアル|気楽|気軽|ラフ)(?:に(?:\Z|[。！!]|(?!(?:話し|しゃべっ|喋っ|し)(?:て(?:た|る|い[たるて]|きた|くれ(?:た(?!ら)|て(?:る|た|い|うれ|あり)))|た))(?:話(?!せる(?!感じ|よう|[。！!よ]|\Z))|しゃべ|喋|して|お願))|な(?:話し方|口調|感じ(?!の(?!話|口調|しゃべ|喋))))|友(?:だち|達)(?:みたいに|っぽく|のように|感覚で)(?:話し|しゃべっ|喋っ)て|かしこまらな(?:いで|くて(?:も)?(?:いい|大丈夫))|(?:気楽|気軽)に(?:話し|しゃべっ|喋っ)てくれて(?:も)?(?:いい|大丈夫|かまわ)|(?:普通|ふつう|いつも).{0,6}(?:話して(?!くれ[てた])|しゃべって|喋って|話し方|口調)")


class Manner:
    """返事の口調。頼まれて敬語で話している間に、relay が「わかった。」と話すと、口調が合わない。

    敬語の返事が 1 つあるだけで敬語の会話とみなすと、駅のアナウンスのまねをした直後の頼みに「わかりました。」と話す（2026-12-25 の
    レビューで 6 件中 4 件）。敬語の返事が続くことだけを見ると、敬語を頼まれた会話でも、「おかえりなさいませ。」のような返事の
    あとの頼みに「わかった。」と話す（同じく 16 件中 5 件）。そのため、敬語を頼まれたことを、やめる頼みがあるまで覚えておく。
    """

    def __init__(self) -> None:
        self.conversation: str | None = None
        self.asked = False
        self.replies = 0  # 敬語の返事が続いている数。ほかの言い方で頼まれたときに使う。
        self.plain = False  # いまの発言が、敬語をやめる頼みに見えるか。

    @property
    def polite(self) -> bool:
        return not self.plain and (self.asked or self.replies >= 2)

    def heard(self, conversation: str, prompt: str) -> None:
        if conversation != self.conversation:
            # 前の会話の口調は、新しい会話の Claude には伝わらない。伝わるのは、記憶に残した頼みだけである。
            self.conversation, self.replies = conversation, 0
            self.asked = any(ASKS_POLITE.search(line) and not ASKS_PLAIN.search(line) for line in loaded_memory().splitlines())
        # 「後輩が敬語をやめてくれなくてさ」は、頼みではない。言葉では見分けきれないので、次の返事が敬語でなくなったときに、頼みだったとみなす。
        self.plain = bool(ASKS_PLAIN.search(prompt))
        if not self.plain and ASKS_POLITE.search(prompt):
            self.asked = True

    def spoke(self, said: str) -> None:
        sentences = [text.strip() for text in re.split(r"[。！？!?\n]+", CONTROL_TAG.sub("", QUOTED.sub("", said))) if text.strip()]
        polite = [bool(POLITE.search(text)) for text in sentences]
        self.replies = self.replies + 1 if polite and polite[0] and polite[-1] else 0
        # 敬語の文が無く、敬語でない口調で話したなら、Claude は、もう敬語で話していない。
        if not any(POLITE_WORD.search(text) for text in sentences) and any(PLAIN.search(text) for text in sentences):
            self.asked = False


# PLAN_CHARS では、「12月25日が納め天神の年もあるが、…とある。」の途中で話し始める。api が読点で区切る 50 文字までは、待っても話し始めは変わらない。
THOUGHT_CHARS = 50


class WithoutThoughts:
    """自発的な発話から、選ぶ途中の考えを書いた段落を除く。

    「ただ、この話題はもう話したばかりだね。」のように、考えの言い方は決まっていないので、言葉の規則では除けない。考えは、空行で分けた別の段落に書く
    （2026-12-27 の再生で 324 件に 3 件。空行のある発話は、この 3 件だけ）。
    """

    def __init__(self):
        self.held, self.said, self.ended = "", 0, False

    def feed(self, text: str) -> str:
        if self.ended:
            return ""
        text, self.held = self.held + text, ""
        if not self.said:
            thought = THOUGHT.match(text)
            # 最初の文の終わりと、次の段落があるかを見てから決める。
            if thought and thought.end() == len(text) or not re.search(r"[。！？!?\n]", text) and len(CONTROL_TAG.sub("", text)) < THOUGHT_CHARS:
                self.held = text
                return ""
            if thought and "\n" in thought[0].rstrip(" \t").partition("。")[2]:
                text = "".join(CONTROL_TAG.findall(thought[0])) + text[thought.end():]
        for gap in re.finditer(r"\n[ \t]*\n", text):
            # 「おはよう。」のようなあいさつだけの段落のあとには、話が続く。
            if self.said + len(CONTROL_TAG.sub("", text[:gap.start()])) > PLAN_CHARS:
                self.ended = True
                text = text[:gap.start()]
                break
        kept = text.rstrip() if "\n" in text[len(text.rstrip()):] else text
        if not self.ended:
            self.held = text[len(kept):]
        self.said += len(CONTROL_TAG.sub("", kept).strip())
        return kept

    def flush(self) -> str:
        held = self.held
        self.__init__()
        return held


class WithoutMarkup:
    """流れてくる文からタグを除く。タグの途中かもしれない末尾だけを次まで残し、ほかの文は待たせない。最初の文からは、opening_rule に合う部分も除く。"""

    def __init__(self, aside: bool = False):
        self.aside = aside
        self.before, self.held = "\n", ""  # before は、最後に渡した 2 文字。文の終わりか、行の先頭かを見分ける。
        self.ended = False  # 話さない部分に入ったか
        self.searched = False  # この返答で調べたか
        self.thoughts = WithoutThoughts() if aside else None
        self.watch_opening(PLAN if aside else STEPS)

    def watch_opening(self, pattern: re.Pattern) -> None:
        self.opening, self.opening_rule = "", pattern

    def feed(self, text: str) -> str:
        if self.ended:
            return ""
        text = MISWRITTEN_TAG.sub(r"[\1]", self.before + self.held + text)
        if tail := REDONE.search(text) or ((self.searched or self.aside) and SOURCES.search(text)) or (self.aside and (ASIDE_MEMO.search(text) or MENDED.search(text))):
            self.ended, self.held, text = True, "", text[:tail.start()]
        else:
            partial = ((self.searched or self.aside) and PARTIAL_SOURCES.search(text)) or (self.aside and PARTIAL_MENDED.search(text)) or PARTIAL_DANCE.search(text, len(self.before)) or PARTIAL.search(text, len(self.before))
            self.held = partial.group() if partial else ""
            text = text[:len(text) - len(self.held)]
        text = OFFERED_DANCE.sub("", MARKUP.sub("", text))[len(self.before):]
        self.before = (self.before + text)[-2:]
        text = self.without_opening(text)
        return self.thoughts.feed(text) if self.thoughts else text

    def flush(self) -> str:
        # 閉じないまま終わったタグ（"</parameter" など）も出さない。
        held = STRAY_END.sub("", UNCLOSED_MARKUP.sub("", MARKUP.sub("", self.before + self.held)))[len(self.before):]
        self.before, self.held, self.ended = "\n", "", False
        if self.opening:
            held, self.opening = self.opening + held, None
        return self.thoughts.feed(held) + self.thoughts.flush() if self.thoughts else held

    def without_opening(self, text: str) -> str:
        if self.opening is None:
            return text
        self.opening += text
        if len(CONTROL_TAG.sub("", self.opening)) < PLAN_CHARS and not re.search(r"[。！？!?\n]", self.opening):
            return ""
        text, self.opening = self.opening_rule.sub(r"\1", self.opening), None
        if self.opening_rule is ACCEPTED_STEPS and not CONTROL_TAG.sub("", text).strip():
            # 手順の文と「わかった。」が続くことがあるので、除いた文の次の文も見る。
            self.opening = text.rstrip()
            return ""
        return text


# 記憶を始めから渡すと、「ちょっと眠い」に好きな飲み物を勧めるように、関係の無い返事に持ち出す（2026-12-25 のレビューで、記憶が多いとき 92 件中
# 約 20 件）。記憶の説明（MEMORY_INSTRUCTIONS）の「関係があるときだけ使う」では足りず、本文のすぐあとに書くと減る。
MEMORY_USE = "（覚えていることは、ここまで。利用者がそれについて話したか、聞いたか、おすすめを求めたときと、答えるのに要るとき（天気を聞かれたときの、住んでいる場所など）だけ使う。「眠い」「暗いな」のようなひとことには、その言葉だけに答え、覚えている好きな物を勧めたり、趣味、予定、仕事、家族の話を持ち出したりしない。相手の言葉を言い換えるだけで終わらせず、だれにでも言える感想か、すぐできることを 1 つ足す。）"


def loaded_memory(use: str = "") -> str:
    """記憶のファイルの本文。

    自発的な発話では、読むツールを渡しても、Claude は読まずに、住んでいる場所などを推測で話す。会話では、OpenCode の home-memory のように
    読むかどうかを Claude に決めさせると、「おすすめの映画ある？」のような発言でも先に検索して、返事が約 3 秒遅れることがある。その頻度は、
    関係の無いツールの説明を 1 文変えるだけで、24 回中 0 回から 23 回まで変わった（2026-12-25 の計測）。
    """
    text = "\n\n".join(path.read_text().strip() for path in sorted(Path(MEMORY_DIR).rglob("*.md")))
    if not text:
        return ""
    cut = f"\n（長いので、ここで切った。残りは {MEMORY_DIR} にある）" if len(text) > MEMORY_CHARS else ""
    return f"あなたが利用者について覚えていること:\n{text[:MEMORY_CHARS]}{cut}" + (f"\n{use}" if use else "")


async def connect(system: str, model: str, resume: str | None = None, persist: bool = False,
                  commands: bool = False, aside: bool = False, unanswered: Unanswered | None = None) -> ClaudeSDKClient:
    asked_at = [time.monotonic()]
    notes: list[str] = []
    load_memory = [not commands]
    search_unavailable = [False]  # 直前の web_search が、どの提供元も使えずに終わったか

    async def limit_research(hook_input, tool_use_id, context) -> dict:
        elapsed = time.monotonic() - asked_at[0]
        if hook_input["tool_name"] in (*reminders.TOOL_NAMES, *work.TOOL_NAMES, *wishes.TOOL_NAMES):
            # 頼まれた登録は調べ物ではない。上限のあとに断ると、頼みを登録できない。
            return {}
        if elapsed < RESEARCH_DEADLINE_SEC:
            if hook_input["tool_name"] == "WebSearch" and research_mode == "free" and not search_unavailable[0]:
                # WebSearch を渡しておくと、Claude は web_search が使えるときにも選ぶ（2026-12-25 の計測で、自発的な発話 4 件中 3 件）。
                return {"hookSpecificOutput": {
                    "hookEventName": "PreToolUse",
                    "permissionDecision": "deny",
                    "permissionDecisionReason": f"WebSearch ではなく、{search.TOOL} で調べる。",
                }}
            if hook_input["tool_name"] == "WebFetch" and research_mode == "free":
                # WebFetch は、ページを別のモデルに要約させるので遅い。使った回の返答は 7.6〜35.9 秒かかり、アプリが /chat を
                # 打ち切る 30 秒を超えることがある（2026-12-26 の計測）。WebFetch を渡さずに、ページを読むツールを search.py に足すと、
                # Claude が調べる前の一言を書く割合が変わり、話し始めの中央値が 0.8 秒から 1.1 秒に遅れた。
                page = hook_input["tool_input"]
                return {"hookSpecificOutput": {
                    "hookEventName": "PreToolUse",
                    "permissionDecision": "deny",
                    "permissionDecisionReason": await search.read_page(page.get("url", ""), page.get("prompt", "")),
                }}
            return {}
        logger.info("research: denied %s at %.1fs", hook_input["tool_name"], elapsed)
        return {"hookSpecificOutput": {
            "hookEventName": "PreToolUse",
            "permissionDecision": "deny",
            "permissionDecisionReason": "調べる時間の上限を過ぎた。これ以上は調べずに、ここまでに分かったことで答えて。",
        }}

    async def log_failure(hook_input, tool_use_id, context) -> dict:
        # 失敗の原因を後から追えるよう、ツールの名前と HTTP のステータスだけを出す。引数の誤りのエラー文には、検索の文が入る。
        # 記憶、リマインダー、やることのツールのエラー文には、項目の内容やファイルの名前が入るので、ツールの名前だけにする。
        if hook_input.get("tool_name") in LOCAL_TOOLS:
            logger.info("memory: failed %s", hook_input["tool_name"])
            return {}
        status = re.search(r"\bstatus code (\d{3})\b", str(hook_input.get("error", "")))
        logger.info("research: failed %s (status %s)", hook_input.get("tool_name"), status.group(1) if status else "none")
        return {}

    async def note_preamble(hook_input, tool_use_id, context) -> dict:
        unavailable = ""
        if hook_input["tool_name"] == search.TOOL:
            response = json.dumps(hook_input.get("tool_response"), ensure_ascii=False)
            if search.ONLY_WEATHER in response:
                unavailable = f"\n気象庁の値だけで、質問の全部に答えられるなら、調べ直さずに答える。答えられないなら、次のとおりにする。{search.UNAVAILABLE}"
            search_unavailable[0] = bool(unavailable) or search.UNAVAILABLE in response
        # Claude Code が Claude に渡すのは今日の日付だけで、時刻が無いと、取引中の株価を終値として話す（2026-12-25 に、記録した検索の
        # 結果で再生すると、15 問中 7 問）。取引が終わったあとも、今日の行の「終値」の列に途中の値を載せる株価の一覧表があり、
        # 表のとおりに終値として話す（同じく 12 問中 8 問）。
        now = f"{datetime.now(diary.JST):いまは %Y年%m月%d日 %H時%M分（日本時間）。}まだ続いている取引や試合の途中の値を、終わったものとして話さない。終わったあとは、値の時刻か記事の公開の時刻が、終わった時刻以降なら、最終の値として話す。どちらも無ければ、一覧表の今日の行の「終値」も途中の値かもしれないので、何時ごろの値かを添え、最終の値は確認できていないと伝える。"
        return {"hookSpecificOutput": {"hookEventName": hook_input["hook_event_name"], "additionalContext": f"{PREAMBLE_SPOKEN}\n{now}{unavailable}{PAST_PLANS if aside else ''}"}}

    async def attach_notes(hook_input, tool_use_id, context) -> dict:
        # 要求の文に足すと、日記と記憶の整理が、利用者の発言として読む。
        # 記憶をシステムプロンプトに入れると、Claude Code の起動の引数になり、プロセスの一覧に本文が出る。
        text = "\n".join([*notes, *([loaded_memory("" if aside else MEMORY_USE)] if load_memory[0] else [])])
        load_memory[0] = False
        notes.clear()
        return {"hookSpecificOutput": {"hookEventName": "UserPromptSubmit", "additionalContext": text}} if text else {}

    # resume があれば、そのセッションの続きにする。persist なら、保存する新しいセッション（ID は Claude Code が付ける）、
    # どちらも無ければ保存しない（起動時の確認）。
    # unanswered があれば、その発言の前までの続きにする。
    dropped, last = await asyncio.to_thread(before_unanswered, resume, unanswered.prompt) if resume and unanswered else (False, None)
    taken_out = unanswered if dropped else None
    if resume and not dropped:
        dropped, last = await asyncio.to_thread(unanswered_signals, resume)
    if taken_out:
        load_memory[0] = taken_out.memory
    if dropped and last:
        persistence = {"resume": resume, "resume_session_at": last}
    elif resume and not dropped:
        persistence = {"resume": resume}
    elif persist or dropped:
        persistence = {}
    else:
        persistence = {"extra_args": {"no-session-persistence": None}}
    options = conversation_options(aside)
    options["env"] |= claude_api.ENV
    if commands:
        options["env"]["ANTHROPIC_BASE_URL"] = options["env"]["ANTHROPIC_BASE_URL"].replace(claude_api.PREFIX, claude_api.WHOLE)
    client = ClaudeSDKClient(ClaudeAgentOptions(
        # 既定の snapshot（CLI の --system-prompt-snapshot on）では、セッションの最初の要求で送ったシステムプロンプトを
        # transcript に保存し、resume しても保存したものを送るので、character.md を変更しても、変更前に始めた会話では
        # Claude に渡らない（Item 64 の research）。
        # 記憶の説明は、要求の system（Conversations と Pool が、プロセスを使い回すかの比較に使う）を変えずに、ここで足す。
        system_prompt={"type": "custom", "prompt": "\n\n".join([system, ASIDE_INSTRUCTIONS if aside else MEMORY_INSTRUCTIONS]), "snapshot": False},
        model=model,
        setting_sources=[],
        strict_mcp_config=True,
        thinking={"type": "disabled"},
        add_dirs=[] if aside else [FILES_DIR, str(diary.directory)],
        **options,
        hooks={
            "UserPromptSubmit": [HookMatcher(hooks=[attach_notes])],
            "PreToolUse": [HookMatcher(matcher="Bash", hooks=[guard_memory_bash]),
                           *([HookMatcher(hooks=[limit_research])] if research_mode else [])],
            **({"PostToolUse": [HookMatcher(matcher=RESEARCH_TOOL_MATCHER, hooks=[note_preamble])],
                "PostToolUseFailure": [HookMatcher(hooks=[log_failure]),
                                       HookMatcher(matcher=RESEARCH_TOOL_MATCHER, hooks=[note_preamble])]} if research_mode else {}),
        },
        include_partial_messages=True,
        # 利用者の発言が / で始まっても、Claude Code のコマンドとして実行させない。コマンドを送る接続（compact）だけ外す。
        verbatim_prompts=not commands,
        cwd=workdir,
        **persistence,
    ))
    # フックは Claude Code のプロセスごとに呼ばれるので、そのプロセスへの要求を受けた時刻を、answer がここに書く。
    client.asked_at = asked_at
    client.notes = notes
    client.last = last if dropped else None
    client.unanswered = taken_out
    client.load_memory = load_memory
    await client.connect()
    return client


async def wait_for_tools(client: ClaudeSDKClient) -> None:
    """MCP サーバーがつながるまで待つ。

    connect は、MCP サーバーにつながる前に戻る。その間に要求を送ると、Claude は検索のツールが無いまま「調べものの道具が
    つながらない」と答える。つながらなくても会話は続けられるよう、2 秒で待つのをやめる。
    """
    try:
        async with asyncio.timeout(2):
            while any(server["status"] == "pending" for server in (await client.get_mcp_status())["mcpServers"]):
                await asyncio.sleep(0.1)
    except TimeoutError:
        logger.warning("research: MCP servers are still pending")


class Pool:
    """起動済みの Claude Code を 1 つ控えに置き、リクエストが来たら渡して次を起こしておく。

    Claude Code の 1 プロセスは会話を 1 本しか持てず、起動にも時間がかかる。
    リクエストごとに起こすと最初の 1 文が遅れ、1 本を再利用すると会話が混ざるので、
    1 回ごとに新しいプロセスを使い、起動を応答の外へ追い出す。
    """

    def __init__(self, aside: bool = False) -> None:
        self.aside = aside
        self.key: tuple[str, str] | None = None
        self.spare: asyncio.Task[ClaudeSDKClient] | None = None

    def prepare(self, system: str, model: str) -> None:
        self.key = (system, model)
        self.spare = asyncio.create_task(connect(system, model, persist=not self.aside, aside=self.aside))

    async def take(self, system: str, model: str) -> ClaudeSDKClient:
        if self.key == (system, model) and self.spare:
            spare = self.spare
        else:
            discard(self.spare)
            spare = asyncio.create_task(connect(system, model, persist=not self.aside, aside=self.aside))
        self.prepare(system, model)
        return await spare


def discard(task: asyncio.Future[ClaudeSDKClient] | None) -> None:
    async def close() -> None:
        try:
            await (await task).disconnect()
        except Exception:
            logger.exception("failed to close a spare or kept Claude Code")
    if task:
        asyncio.create_task(close())


def pass_on(client: ClaudeSDKClient, prompt: str) -> None:
    """Claude に送らないまま終わる発言を、次の要求に渡す。"""
    if client.unanswered:
        client.unanswered = client.unanswered._replace(prompt=with_unanswered(client.unanswered.prompt, prompt),
                                                       unsent=with_unanswered(client.unanswered.unsent, prompt))
    else:
        client.unanswered = Unanswered(prompt, [], client.load_memory[0], prompt)


async def passing_on(task: asyncio.Future[ClaudeSDKClient], prompt: str) -> ClaudeSDKClient:
    client = await task
    pass_on(client, prompt)
    return client


class Running:
    """生成中の要求。同じ会話の後の要求が、この要求の Claude Code を引き継ぐのに使う。"""

    def __init__(self, conversation: str) -> None:
        self.conversation = conversation
        self.client: ClaudeSDKClient | None = None  # take が返すまでと、答え直しで替える間は None
        self.querying = False  # query を送り、ResultMessage をまだ受け取っていない
        self.handed = False  # 後の要求に引き継いだ
        self.interrupted = False  # 後の要求が interrupt を送った
        self.done = asyncio.Event()


class Conversations:
    """会話の Claude Code を、接続したまま 1 つ残し、同じ会話の次の要求で使う。

    resume は接続するときにしか指定できないので、Pool の控え（会話を決めずに起こしておく）は、新しい会話にしか使えない。
    同じプロセスに続けて query すれば、Claude Code は同じセッションの続きとして答える。残すのは直近の 1 つだけにする
    （アプリの利用者は 1 人で、会話を並行して進めない）。残すのは、答え終えたプロセスか、次の要求の前に resume で
    接続しておくプロセス（relay の起動時と、途中で切れた要求のあと）である。
    """

    def __init__(self) -> None:
        # (会話の鍵, プロセス, まだこの relay で答えていない resume のプロセスか)
        self.kept: tuple[tuple[str, str, str], asyncio.Future[ClaudeSDKClient], bool] | None = None
        self.running: Running | None = None
        # 圧縮を待つ間と、圧縮している間だけ入る。やめさせるときに立てる。
        self.compacting: asyncio.Event | None = None
        self.manner = Manner()
        # (会話の鍵, 合図の次の、利用者の発言まで残す発言)。合図に答える間に、プロセスが圧縮や失敗で替わっても残るよう、プロセスには付けない。
        self.held: tuple[str, Unanswered] | None = None

    def start(self, conversation: str) -> tuple[Running, Running | None]:
        """要求を生成中として登録し、同じ会話でまだ終わっていない前の要求を返す。"""
        previous, self.running = self.running, Running(conversation)
        if previous and (previous.conversation != conversation or previous.done.is_set()):
            previous = None
        return self.running, previous

    def finish(self, running: Running) -> None:
        running.done.set()
        if self.running is running:
            self.running = None

    async def take(self, conversation: str, system: str, model: str,
                   previous: Running | None = None, prompt: str = "") -> tuple[ClaudeSDKClient, bool]:
        """会話の Claude Code と、それがまだこの relay で答えていない resume のプロセスかを返す。

        同じ会話の前の要求が生成中なら、その生成を interrupt で止め、前の要求が keep したプロセスを引き継ぐ。
        前の要求のプロセスが書いている間に、同じセッションを resume した 2 つ目のプロセスが書かないようにする。
        前の要求の終わりは、自前の秒数で打ち切らずに待つ。打ち切ると、2 つのプロセスが書く経路に戻るため。
        resume の接続が失敗したら、予備のプロセスで新しく始める。同じセッションを探して同じ失敗を繰り返さないため
        （アプリは、起動してから最初の返事を受け取るまで、保存した context_id を毎回付ける）。
        prompt は、この要求の文。合図なら、外した発言（Unanswered）をつなげないので、外す前の会話で接続し直す。利用者の発言なら、接続を待つ間に
        取り消されたときに、次の要求に渡す。
        """
        if previous:
            logger.info("conversation: a request for the same conversation is still running; interrupts it")
            previous.handed = True
            try:
                # query を送る前のプロセスには interrupt を送らない。前の要求は、handed を見て query せずに keep する。
                if previous.client and previous.querying:
                    # 送っている間に前の要求が取り消されても、前の要求の prepare が 2 回目を送らないよう、先に立てる。
                    previous.interrupted = True
                    await previous.client.interrupt()
                await previous.done.wait()
            except Exception:
                logger.exception("conversation: failed to interrupt the running request; does not wait for it")
        if self.kept and self.kept[0] == (conversation, system, model):
            key, task, resumed = self.kept
            signal = prompt.lstrip().startswith(SIGNAL_PREFIX)
            self.kept = None
            self.stop_compacting()
            logger.info("conversation: uses the kept Claude Code (ready: %s)", task.done())
            try:
                try:
                    client = await asyncio.shield(task)
                except asyncio.CancelledError:
                    # 用意しているプロセスは止めずに、次の要求で使う。
                    if self.kept:
                        discard(task)
                    else:
                        self.kept = key, task if signal else asyncio.create_task(passing_on(task, prompt)), resumed
                    raise
                if not signal or not client.unanswered or client.unanswered.prompt == client.unanswered.unsent:
                    return client, resumed
                if unsent := client.unanswered.unsent:
                    self.held = conversation, Unanswered(unsent, [], False, unsent)
                await client.disconnect()
                session = await asyncio.to_thread(find_session, conversation)
                return await connect(system, model, resume=session, persist=True), True
            except Exception:
                logger.exception("conversation: the prepared Claude Code failed; starts a new session")
                return await pool.take(system, model), False
        # context_id は会話の鍵なので、ログには出さない（アプリの ConversationContextStore と同じ）。
        started = time.monotonic()
        session = find_session(conversation)
        found = time.monotonic() - started
        if session:
            logger.info("conversation: resumes a session (search %.3fs)", found)
            try:
                return await connect(system, model, resume=session), True
            except Exception:
                logger.exception("conversation: failed to resume; starts a new session")
                return await pool.take(system, model), False
        logger.info("conversation: starts with the spare Claude Code (search %.3fs)", found)
        return await pool.take(system, model), False

    def keep(self, conversation: str, system: str, model: str, client: ClaudeSDKClient) -> None:
        done = asyncio.get_running_loop().create_future()
        done.set_result(client)
        self.hold((conversation, system, model), done, False)

    def stop_compacting(self) -> None:
        if self.compacting:
            self.compacting.set()
            self.compacting = None

    def compact(self, conversation: str, system: str, model: str, client: ClaudeSDKClient, session: str) -> None:
        """次の要求を待つ間に会話を圧縮し、この会話の Claude Code を接続し直しておく。

        圧縮の途中で次の要求が来たら、圧縮をやめて、圧縮していない会話の続きで答える。圧縮は、次に答え終えたときにやり直す。
        """
        requested = asyncio.Event()

        async def run() -> ClaudeSDKClient:
            try:
                await asyncio.wait_for(requested.wait(), COMPACT_IDLE_SEC)
                return client
            except TimeoutError:
                pass
            started = time.monotonic()
            await client.disconnect()
            result = "failed"
            try:
                compactor = await connect(system, model, resume=session, commands=True)
                try:
                    if requested.is_set():
                        result = "canceled"
                    else:
                        await compactor.query("/compact")

                        async def cancel() -> None:
                            await requested.wait()
                            await compactor.interrupt()
                        canceling = asyncio.create_task(cancel())
                        try:
                            async for message in compactor.receive_response():
                                if isinstance(message, SystemMessage) and message.subtype == "compact_boundary":
                                    result = "done"
                        finally:
                            canceling.cancel()
                        if requested.is_set() and result != "done":
                            result = "canceled"
                finally:
                    await compactor.disconnect()
            except Exception:
                logger.exception("conversation: failed to compact")
            finally:
                if self.compacting is requested:
                    self.compacting = None
            mark(session, conversation)
            prepared = await connect(system, model, resume=session)
            await wait_for_tools(prepared)
            logger.info("conversation: compaction %s (%.1fs)", result, time.monotonic() - started)
            return prepared
        self.hold((conversation, system, model), asyncio.create_task(run()), True)
        self.compacting = requested

    def prepare(self, conversation: str, system: str, model: str, resume: str | None = None,
                after: ClaudeSDKClient | None = None, interrupted: bool = False, sent: bool = False,
                again: bool = False, unanswered: Unanswered | None = None) -> None:
        """次の要求の前に、この会話の Claude Code を用意しておく。

        interrupted なら、after の生成を interrupt で止め、そのまま使う。sent なら、後の要求が interrupt を送ったので、
        ResultMessage まで読むだけにする。止めずに閉じると、SDK の disconnect は、
        プロセスが応答を書き終えて終了するのを最長 5 秒待つ（ローカルで 4.4〜4.6 秒かかった）。
        そうでなければ、after を閉じてから resume で接続する（同じセッションに 2 つのプロセスが書かない）。again なら、止めたあとも接続し
        直す。答えなかった合図は、resume するときにしか会話から外せない（unanswered_signals）。unanswered も、同じ理由で接続し直して外す。
        """
        async def run() -> ClaudeSDKClient:
            started = time.monotonic()
            session = resume
            if after and interrupted:
                try:
                    if not sent:
                        await after.interrupt()
                    # Claude Code が要求を読む前に interrupt すると、ResultMessage が届かない。待ち続けると、次の要求も答えられない。本番の
                    # interrupt は最長 0.40 秒で終わっている（2026-12-16〜2027-01-02 の 30 件）。
                    async with asyncio.timeout(3):
                        async for message in after.receive_response():
                            if isinstance(message, ResultMessage):
                                session = message.session_id or session
                                mark(session, conversation)
                    if not again and not unanswered:
                        logger.info("conversation: interrupted and kept the Claude Code (%.2fs)", time.monotonic() - started)
                        return after
                except Exception:
                    logger.exception("failed to interrupt a Claude Code; connects again")
            if after:
                try:
                    await after.disconnect()
                except Exception:
                    logger.exception("failed to close a Claude Code")
            closed = time.monotonic()
            session = session or find_session(conversation)
            try:
                client = await (connect(system, model, resume=session, unanswered=unanswered) if session else pool.take(system, model))
            except Exception:
                if not unanswered:
                    raise
                logger.exception("conversation: failed to take out an unanswered request; keeps it")
                client = await connect(system, model, resume=session)
            if client.unanswered:
                # 次の要求がすぐ届いても、中断しなかったプロセスと同じツールで答えられるようにする。
                await wait_for_tools(client)
                logger.info("conversation: took out an unanswered request (%d chars)", len(client.unanswered.prompt))
            logger.info("conversation: prepared a Claude Code (close %.2fs, connect %.2fs)",
                        closed - started, time.monotonic() - closed)
            return client
        self.hold((conversation, system, model), asyncio.create_task(run()), True)

    def hold(self, key: tuple[str, str, str], task, resumed: bool) -> None:
        self.stop_compacting()
        previous, self.kept = self.kept, (key, task, resumed)
        if previous:
            discard(previous[1])


pool = Pool()
aside_pool = Pool(aside=True)
conversations = Conversations()


def chunk(completion_id: str, model: str, delta: dict, finish: str | None = None) -> str:
    body = {
        "id": completion_id,
        "object": "chat.completion.chunk",
        "created": int(time.time()),
        "model": model,
        "choices": [{"index": 0, "delta": delta, "finish_reason": finish}],
    }
    return f"data: {json.dumps(body, ensure_ascii=False)}\n\n"


def transcript_of(session: str | None) -> Path | None:
    config = Path(os.environ.get("CLAUDE_CONFIG_DIR") or Path.home() / ".claude")
    return config / "projects" / project_key_for_directory(workdir) / f"{session}.jsonl" if session else None


def instead_of_claude(prompt: str, limited: bool, metadata: dict) -> str | None:
    """Claude の API が失敗したときに、代わりに話す文。None なら、失敗として返す。"""
    if not prompt.lstrip().startswith(SIGNAL_PREFIX):
        return limits.sentence(conversations.manner.polite) if limited else None
    polite = conversations.manner.polite
    if fallback := metadata.get("fallback_polite" if polite else "fallback"):
        return fallback
    if not limited:
        return None
    return limits.sentence(polite, asked=False) if metadata.get("limit_notice") else SILENCE


def remember_instead(conversation: str, text: str) -> None:
    """合図に代わりの文で答えたことを、次に会話へ伝える。合図は会話から外す（unanswered_signals）ので、伝えないと、利用者が「ありがとう」と答えたときに、何のことか分からない。"""
    asides.start(conversation)["text"] = text
    asides.save()


# 合図の要求で、話し始めないままこの秒数が過ぎたら、Claude を待たずに代わりの文を話す。Claude Code は、API の障害のときに約 3 分リトライするが、
# アプリは 30 秒で打ち切るので、待つとリマインダーが届かない。
FALLBACK_SEC = 15


async def with_deadline(messages: AsyncGenerator, seconds: float | None):
    """messages を流す。seconds が過ぎても終わっていなければ、None を 1 回だけ挟む。"""
    limit = time.monotonic() + seconds if seconds else None
    following = None
    try:
        while True:
            following = asyncio.ensure_future(anext(messages))
            if limit:
                done, _ = await asyncio.wait([following], timeout=max(0, limit - time.monotonic()))
                if not done:
                    limit = None
                    yield None
            try:
                message = await following
            except StopAsyncIteration:
                return
            yield message
    finally:
        if following and not following.done():
            following.cancel()


async def answer(system: str, prompt: str, model: str, conversation: str | None = None, aside: bool = False, metadata: dict | None = None):
    """aside は、自発的な発話の要求か。利用者の会話とは別のセッションで作り、話した文だけを Asides に残す。"""
    # take も try の中に置く。take の途中で取り消されても、finally で done を知らせ、後の要求の待ちを終わらせる。
    running, previous = conversations.start(conversation) if conversation and not aside else (None, None)
    spoken_aside = asides.start(conversation) if aside else None
    client = None
    session = None
    began = time.monotonic()
    asked = None  # Claude に要求を送った時刻
    responded = False  # Claude の応答が始まったか
    accepted = False  # ツールの使用を待たずに「わかった。」と話したか。最初の文の前に失敗して答え直しても、2 回は話さない。
    # 先に「わかった。」と話したあと、ツールを使う前の文。「撮影は用事だから、明日の 15 時からで登録するね。」のように、登録したあとの返事と
    # 重なる（2027-01-02 の再生で 6 件中 2 件）ので、登録のツールを使ったら話さない。None は、ためない。
    withheld = None
    dropped = ""  # 登録のツールを使ったので、話さなかった文
    registered = ""  # Claude に渡す前に登録した、静かにする頼みの結果
    completed = False
    finished = False  # ResultMessage を受け取ったか（受け取っていなければ、まだ生成している）
    note = ""  # 会話に伝える、自分から話した発話。答え直すときも伝える。
    context = 0  # 最後に Claude に送った文脈のトークン数
    markup = WithoutMarkup(aside)
    said = ""
    replaced = False  # Claude が話し始めないので、代わりの文を話したか
    # 取り消されたら会話から外す発言。文かツールが出るか、発言と一緒に外すと失われる知らせを添えたら、None に戻す。
    unanswered = None
    fallback = bool(conversation and (metadata or {}).get("fallback"))
    try:
        # 会話の無い要求（relay の起動時の確認）は、保存しない Claude Code で答える。予備を使うと、確認のセッションが
        # 保存され、find_session と prepare_latest が探すセッションに混ざる。
        if aside:
            client, retry = await aside_pool.take(system, model), False
        elif conversation:
            conversations.manner.heard(conversation, prompt)
            signal = prompt.lstrip().startswith(SIGNAL_PREFIX)
            client, retry = await conversations.take(conversation, system, model, previous, prompt)
            if signal and client.unanswered:
                conversations.held, client.unanswered = (conversation, client.unanswered), None
            elif not signal:
                held = conversations.held[1] if conversations.held and conversations.held[0] == conversation else None
                for unanswered_before in filter(None, (client.unanswered, held)):  # held のほうが古い。
                    prompt = with_unanswered(unanswered_before.prompt, prompt)
                    asides.put_back(conversation, unanswered_before.asides)
                conversations.held = client.unanswered = None
            wishes.said = prompt  # 前の要求を止め終わるまでは、前の要求のツールが、前の発言を読む。
        else:
            client, retry = await connect(system, model), False
        while True:
            answered = accepting = greeted = False  # greeted は、この接続で最初の message_start を処理したか
            researching = researched = False
            memory_started = None  # 記憶のツールを使い始めた時刻。次の文までの遅れをログに出す。
            if running:
                running.client = client
                if running.handed:
                    # 後の要求が、このプロセスをそのまま使う。
                    if not signal:
                        pass_on(client, prompt)
                    completed = True
                    break
                running.querying = True
            try:
                client.asked_at[0] = asked = time.monotonic()
                if running and not note:
                    told = asides.spoken.get(conversation, [])
                    returned = wishes.take_back()
                    registered = wishes.register_at_once()
                    # 答えられなかった発言が残るのは、失敗したあとか起動のあとに、resume で接続したプロセスだけである。
                    limit_note = limits.note(transcript_of(client.options.resume), client.last) if retry else ""
                    note = "\n".join(filter(None, [asides.take(conversation), registered or (returned if returned and wishes.doubtful() else returned + wishes.clock_note()),
                                                   limit_note]))
                    if not (signal or registered or returned or limit_note):
                        unanswered = Unanswered(prompt, told, client.load_memory[0])
                if note:
                    client.notes.append(note)
                await client.query(prompt)
                async for message in with_deadline(client.receive_response(), FALLBACK_SEC if fallback else None):
                    if message is None:
                        if said or answered or withheld:
                            continue
                        logger.warning("conversation: Claude does not respond; speaks without it")
                        # finally が、リトライしている Claude Code を interrupt し、この合図を会話から外して接続し直す。
                        replaced = True
                        if registered:
                            wishes.undo()  # 代わりの返事は、頼まれたことはできないと話す。
                        remember_instead(conversation, instead_of_claude(prompt, False, metadata))
                        yield instead_of_claude(prompt, False, metadata)
                        return
                    session = getattr(message, "session_id", None) or session
                    # 起動時の確認（会話の無い要求）は、接続の直後に送るので、接続中の pending を数えない。
                    if conversation and isinstance(message, SystemMessage) and message.subtype == "init":
                        # Claude Code は MCP サーバーに接続できなくてもエラーにせず、そのツールなしで答える。
                        for server in (message.data or {}).get("mcp_servers") or []:
                            if server.get("status") != "connected":
                                logger.warning("research: MCP server %s is %s", server.get("name"), server.get("status"))
                    if isinstance(message, SystemMessage) and message.subtype == "api_retry":
                        logger.warning("conversation: Claude API retry %s (status %s, %s) %.1fs after the request",
                                       message.data.get("attempt"), message.data.get("error_status"),
                                       message.data.get("error"), time.monotonic() - asked)
                    if isinstance(message, RateLimitEvent):
                        limits.learn(message.rate_limit_info)
                    if isinstance(message, StreamEvent):
                        event = message.event
                        if event.get("type") == "message_start":
                            if not responded:
                                responded = True
                                logger.info("conversation: Claude responded in %.2fs (Claude Code ready in %.2fs)",
                                            time.monotonic() - asked, asked - began)
                            # 後の要求に引き継いだあとは、wishes.said が後の発言になっている。
                            if not greeted and running and not running.handed and (accepted or wishes.accepts_at_once()):
                                markup.watch_opening(ACCEPTED_STEPS)
                                withheld = None if registered else ""
                                if not accepted:
                                    accepted, unanswered = True, None
                                    yield wishes.opening(conversations.manner.polite)
                            greeted = True
                            usage = event["message"].get("usage") or {}
                            context = sum(usage.get(key) or 0 for key in (
                                "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens"))
                        if event.get("type") == "content_block_start" and event["content_block"].get("type") not in ("thinking", "redacted_thinking"):
                            unanswered = None
                        tool = event["content_block"].get("name") if event.get("type") == "content_block_start" and event["content_block"].get("type") in ("tool_use", "server_tool_use") else None
                        if withheld is not None and (tool or event.get("type") == "message_stop"):
                            text, withheld = withheld, None
                            if tool in wishes.TOOL_NAMES:
                                dropped = text
                            elif text:
                                answered = True
                                said += text
                                yield text
                        if event.get("type") == "content_block_delta" and event["delta"].get("type") == "text_delta":
                            answered = answered or withheld is None  # ためた文は、まだ聞こえていないので、失敗したら答え直せる。
                            researching = False
                            if memory_started:
                                logger.info("memory: the next text came %.1fs after the tool started",
                                            time.monotonic() - memory_started)
                                memory_started = None
                            if text := markup.feed(event["delta"]["text"]):
                                said += text if withheld is None else ""
                                if spoken_aside:
                                    spoken_aside["text"] += text
                                if withheld is None:
                                    yield text
                                else:
                                    withheld += text
                        elif event.get("type") == "content_block_stop":
                            if text := markup.flush():
                                said += text if withheld is None else ""
                                if spoken_aside:
                                    spoken_aside["text"] += text
                                if withheld is None:
                                    yield text
                                else:
                                    withheld += text
                        elif (event.get("type") == "content_block_start" and event["content_block"].get("type") == "tool_use"
                              and event["content_block"].get("name") in LOCAL_TOOLS):
                            # 記憶とリマインダーのツールは、調べ物ではないので、身振りと前置きを出さない。
                            memory_started = time.monotonic()
                            logger.info("memory: started (%s)", event["content_block"].get("name"))
                            accepting = event["content_block"]["name"] in wishes.TOOL_NAMES and (accepted or not answered)
                        elif (event.get("type") == "content_block_delta" and accepting
                              and '"' in event["delta"].get("partial_json", "")):
                            # 引数の無い呼び出しは、いまの登録を聞かれたときの確認なので、「わかった」とは答えない。
                            accepting, answered = False, True
                            markup.watch_opening(ACCEPTED_AGAIN)
                            if not accepted:
                                yield wishes.opening(conversations.manner.polite)
                        elif (event.get("type") == "content_block_start" and not researching
                              and event["content_block"].get("type") in ("tool_use", "server_tool_use")):
                            # 文を挟まずに続けて使うツールは、1 回の調査として 1 回だけ知らせる。
                            logger.info("research: started (%s)", event["content_block"].get("name"))
                            answered = researching = researched = markup.searched = True
                            if aside:
                                markup.watch_opening(PLAN)  # 調べたあとの最初の文にも、予告を書くことがある。
                            # 会話の無い要求（起動時の確認）には、続きを求める api がいないので、知らせずに続ける。
                            if conversation:
                                yield RESEARCHING
                    elif isinstance(message, ResultMessage):
                        finished = True
                        # ツールを使ったあとに何も書かなければ、ツールの前の文が返事である。
                        if not message.is_error and (text := withheld or ("" if said else dropped)):
                            withheld, dropped = None, ""
                            said += text
                            yield text
                        if researched:
                            logger.info("research: finished (%s, %d turns, %.1fs)",
                                        message.subtype, message.num_turns, message.duration_ms / 1000)
                        if running:
                            running.querying = False
                        # 後の要求の interrupt で止めた結果は、is_error でも失敗にせず、後の要求に引き継ぐ。
                        if message.is_error and not (running and running.handed):
                            if message.subtype == "success" and message.api_error_status not in (400, 413):
                                # API のエラーは、Claude Code がリトライしたあとに届く。新しいセッションで答え直しても
                                # 同じ API に送るだけで、成功したときに会話の記憶だけが消える。セッションの内容が原因に
                                # なりうる 400 と 413 だけは答え直す。
                                retry = False
                                logger.warning("conversation: Claude API failed (status %s); keeps the session",
                                               message.api_error_status)
                                limited = limits.hit(message)
                                if limited:
                                    health["claude"] = f"usage limit until {limits.until:%Y-%m-%d %H:%M} JST"
                                instead = instead_of_claude(prompt, limited, metadata or {}) if conversation else None
                                if instead and (limited or not said):
                                    if registered:
                                        wishes.undo()
                                    logger.warning("conversation: speaks without Claude (usage limit: %s)", limited)
                                    # 返答は終わるが、completed にはしない。finally が、同じセッションを接続し直す。
                                    if running:
                                        mark(session, conversation)
                                    if spoken_aside:
                                        spoken_aside["text"] += instead
                                    elif prompt.lstrip().startswith(SIGNAL_PREFIX):
                                        remember_instead(conversation, instead)
                                    yield instead
                                    return
                            raise RuntimeError(
                                f"Claude Code failed: {message.subtype} {message.api_error_status} {message.result}")
                completed = True
                if conversation:
                    limits.clear()
                    health["claude"] = "ok"
                break
            except Exception:
                # resume したセッションが、最初の文の前に失敗したら、予備のプロセスで新しいセッションとして 1 回だけ
                # 答え直す。答え直したセッションにタグを付けるので、list_sessions（新しい順）で次から先に見つかる。
                if not retry or answered or (running and running.handed):
                    if registered and not said and not running.handed:
                        wishes.undo()  # 返事をしないまま、登録だけを残さない。
                    raise
                logger.exception("conversation: the resumed session failed; answers with a new session")
                retry, session, finished = False, None, False
                if running:
                    running.client, running.querying = None, False
                await asyncio.shield(client.disconnect())
                client = await pool.take(system, model)
                # 新しい会話には、記憶も、この発言に添える。
                unanswered = unanswered and unanswered._replace(memory=True)
    finally:
        if not responded:
            logger.info("conversation: ended without a response, %.1fs after %s", time.monotonic() - (asked or began),
                        "the request to Claude" if asked else "starting to wait for Claude Code")
        # 途中で切れた（アプリが取り消した、失敗した）プロセスは、続きの応答が残りうるので、そのままは使い回さない。
        # 取り消されたときは、ここでの await も取り消されるので、閉じることと接続しておくことはタスクに任せる。
        if aside:
            asides.save()
            if client:
                closing = asyncio.get_running_loop().create_future()
                closing.set_result(client)
                discard(closing)
        elif conversation and completed and unanswered and finished and running.handed:
            # 後の要求が、何も答えないうちに interrupt した。後の要求は、ここで用意するプロセスを待って使う。
            mark(session, conversation)
            conversations.prepare(conversation, system, model, resume=session, after=client, unanswered=unanswered)
        elif conversation and completed:
            mark(session, conversation)
            conversations.manner.spoke(said)
            # 後の要求に引き継いだプロセスは、すぐに使われるので圧縮しない。
            if context > COMPACT_TOKENS and session and not running.handed:
                logger.info("conversation: compacts the context (%d tokens)", context)
                conversations.compact(conversation, system, model, client, session)
            else:
                conversations.keep(conversation, system, model, client)
        elif conversation and client:
            conversations.prepare(conversation, system, model, resume=session, after=client, interrupted=not finished,
                                  sent=running.interrupted, again=replaced, unanswered=None if finished or replaced else unanswered)
        elif client:
            await asyncio.shield(client.disconnect())
        if running:
            conversations.finish(running)


def cut(text: str) -> str:
    if len(text) <= MESSAGE_LIMIT:
        return text
    return f"{text[:MESSAGE_HEAD_LIMIT]}\n[cut]\n{text[-MESSAGE_TAIL_LIMIT:]}"


def text_blocks(content) -> str:
    if isinstance(content, str):
        return content
    return "".join(b.get("text", "") for b in content if isinstance(b, dict) and b.get("type") == "text")


# server.py が合図の本文に置き換えるテンプレートは、すべてこの文で始まる。置き換えた本文は、transcript では user の
# メッセージになるので、そのまま渡すと、利用者が言ったこととして記憶に残りうる。
SIGNAL_PREFIX = "（これは利用者の発言ではない。"
# Claude Code は、relay が送った /compact とその結果も、user のメッセージとして transcript に残す。
COMMAND_PREFIXES = ("<command-name>", "<local-command-stdout>", "<local-command-stderr>")


def line_of(speaker: str, content) -> str:
    """メッセージ 1 つの text を、整理と日記に渡す形にする。text が無ければ空文字。"""
    text = text_blocks(content)
    if speaker == "user" and text.lstrip().startswith(COMMAND_PREFIXES):
        return ""
    if speaker == "user" and text.lstrip().startswith(SIGNAL_PREFIX):
        return "app: (the app prompted the assistant to speak first; the user said nothing)"
    return f"{speaker}: {cut(text)}" if text else ""


def collect_transcripts(since_ms: int) -> tuple[int, str]:
    """since_ms の日から今日までの、利用者が話した日の会話（新しい順）と、その日数を返す。

    SDK の get_session_messages は、圧縮より前の発言を返さず、圧縮の要約を利用者の発言として返すので、日記と同じ読み方をする。
    """
    today = datetime.now(diary.JST).date()
    first = datetime.fromtimestamp(since_ms / 1000, diary.JST).date()
    days = [today - timedelta(days=n) for n in range((today - first).days + 1)]
    said = diary.transcripts(workdir, days, line_of)
    sections = [f'<conversation title="{day}">\n{said[day][-DAY_LIMIT:]}\n</conversation>' for day in days if said[day]]
    total = ""
    for section in sections:
        if len(total) + len(section) <= TOTAL_LIMIT:
            total += f"{section}\n\n"
    return len(sections), total.strip()


def maintenance_prompt(transcripts: str) -> str:
    """OpenCode の home-memory.ts の maintenance() の英文から、docs、scripts、skills、projects の記述を除いたもの。"""
    return f"""Daily maintenance of your personal workspace. Nobody is watching; don't ask questions.

Your personal workspace is {FILES_DIR}, with a memory/ folder. Below are the conversations the user had since the last run (user and assistant text only, long messages cut).

1. Pick up anything worth remembering that isn't saved yet: preferences, facts about the user and the people and things in their life, decisions, corrections, recurring tasks. Skip one-off details and anything already saved. Don't save requests about the assistant speaking first (when to stay quiet, how often, which topics to avoid): the app keeps those with their expiry, and a copy here would outlive it.
2. Update what changed and delete what's stale or wrong.
3. Reorganize: merge duplicates, split files that grew too big, rename unclear files, keep the layout easy to grep.

Work only inside {FILES_DIR}. Finish with a short summary of what you added, changed and removed.

<conversations>
{transcripts}
</conversations>"""


def memory_last() -> int | None:
    try:
        return int(json.loads(MEMORY_STATE.read_text())["last"])
    except (OSError, ValueError, KeyError, TypeError):
        return None


def set_memory_last(last: int) -> None:
    temporary = MEMORY_STATE.with_suffix(".tmp")
    temporary.write_text(json.dumps({"last": last}))
    temporary.replace(MEMORY_STATE)


async def run_maintenance() -> None:
    """記憶の整理を 1 回確認する。OpenCode の runMaintenance() と同じ手順。

    OpenCode は整理のセッションにプロンプトを渡した時点で last を進めるが、relay にはキューが無く、完了を待てるので、
    成功してから進める。失敗したら進めず、次の確認で再実行する。
    """
    now = int(time.time() * 1000)
    last = memory_last()
    if last is None:
        set_memory_last(now)  # 初回は、どこから整理するかの印だけを付ける。
        return
    if now - last < MAINTENANCE_DAY_MS:
        return
    days, transcripts = await asyncio.to_thread(collect_transcripts, last)
    if not transcripts:
        set_memory_last(now)
        return
    logger.info("memory: maintenance started (%d days, %d chars)", days, len(transcripts))
    started = time.monotonic()
    model = os.environ.get("LLM_MODEL") or os.environ["RELAY_CHECK_MODEL"]
    # 整理の会話は保存せず（本文を別の transcript に複製しない）、cwd を workdir と別にする。find_session と prepare_latest が
    # 整理のセッションを拾わないため。
    client = ClaudeSDKClient(ClaudeAgentOptions(
        model=model,
        setting_sources=[],
        strict_mcp_config=True,
        thinking={"type": "disabled"},
        tools=MEMORY_TOOLS,
        allowed_tools=MEMORY_ALLOWED,
        add_dirs=[FILES_DIR],
        hooks={"PreToolUse": [HookMatcher(matcher="Bash", hooks=[guard_memory_bash])]},
        verbatim_prompts=True,
        cwd=FILES_DIR,
        extra_args={"no-session-persistence": None},
    ))
    subtype = "no result"
    try:
        async with asyncio.timeout(MAINTENANCE_TIMEOUT_SEC):
            await client.connect()
            await client.query(maintenance_prompt(transcripts))
            async for message in client.receive_response():
                if isinstance(message, ResultMessage):
                    subtype = message.subtype if not message.is_error else f"error {message.subtype}"
                    if not message.is_error:
                        set_memory_last(now)
    finally:
        logger.info("memory: maintenance finished (%s, %.1fs)", subtype, time.monotonic() - started)
        await asyncio.shield(client.disconnect())


async def maintain() -> None:
    while True:
        try:
            # 返答の終わりは待たない。調べ物の途中で止めた返答（parked）は、続きの要求が来なければ終わらず、待つと日記と整理が止まる。
            await diary.write_pending(workdir, os.environ["DIARY_MODEL"], line_of)
        except Exception:
            logger.exception("diary: failed")
        try:
            await run_maintenance()
        except Exception:
            logger.exception("memory: maintenance failed")
        await asyncio.sleep(MAINTENANCE_INTERVAL_SEC)


async def check_claude() -> None:
    try:
        reply = "".join([t async for t in answer("", "OK とだけ答えて。", os.environ["RELAY_CHECK_MODEL"])])
        health["claude"] = "ok" if reply else "empty reply"
    except Exception as e:
        if limits.reached():
            return  # answer が、上限が解ける時刻を health に書いている。
        health["claude"] = f"failed: {e}"
        logger.exception("Claude check failed")


def prepare_latest() -> None:
    """予備のプロセスと、直近のセッションの Claude Code を、api が送るのと同じシステムプロンプトとモデルで用意しておく。

    アプリは context_id を保存して同じ会話を続けるので、再起動の直後の要求は、たいてい直近のセッションの続きになる。
    api は character.md をそのままシステムプロンプトにし（aiavatar の ChatGPTService は、パラメーターが無ければ
    system_prompt を変えない）、モデルは LLM_MODEL にする。要求の値と違えば、用意したプロセスは使わずに閉じる。
    """
    model = os.environ.get("LLM_MODEL")
    if not model:
        return
    system = (Path(__file__).parent / "character.md").read_text()
    pool.prepare(system, model)
    aside_pool.prepare(system, model)
    latest = next((info for info in list_sessions(directory=workdir) if info.tag != ASIDE_TAG), None)
    if latest:
        conversations.prepare(latest.tag or latest.session_id, system, model, resume=latest.session_id)


@asynccontextmanager
async def lifespan(app: FastAPI):
    prepare_latest()
    check = asyncio.create_task(check_claude())
    maintenance = asyncio.create_task(maintain())
    yield
    check.cancel()
    maintenance.cancel()


app = FastAPI(lifespan=lifespan)
app.include_router(claude_api.router)


SILENCE = "[face:Neutral]"  # 話す文の無い応答
# 調べ始めたところで止めた返答。会話の context_id → (tool_call_id, answer の generator)。
parked: dict[str, tuple[str, AsyncGenerator]] = {}


async def silence():
    """話さない合図への応答。AIAvatarKit には、フックから要求を取り消す手段が無く、必ず LLM を呼ぶので、話す文の無い応答を返す。"""
    yield SILENCE


@app.post("/v1/chat/completions")
async def chat_completions(request: ChatRequest):
    if not request.stream:
        raise HTTPException(400, "only stream=true is supported")
    conversation = conversation_of(request)
    continuation = continuation_of(request.messages)
    # 止めた返答の続きでない要求が来たら、止めた返答を閉じる（割り込まれた返答と同じく、answer の finally が
    # Claude Code を interrupt して残す）。閉じないと、answer が同じ会話の前の要求の終わりを待ち続ける。
    held = parked.pop(conversation, None) if conversation else None
    if held and held[0] != continuation:
        await held[1].aclose()
        held = None
    if continuation is not None:
        if not held:
            logger.warning("research: no parked answer for the tool result; ends the answer")
        texts = held[1] if held else None
    else:
        system, prompt = to_prompt(request.messages)
        metadata = request.metadata or {}
        texts = silence() if metadata.get("silent") else answer(system, prompt, request.model, conversation, bool(conversation and metadata.get("aside")), metadata)
    completion_id = f"chatcmpl-{uuid.uuid4().hex}"

    async def stream():
        yield chunk(completion_id, request.model, {"role": "assistant"})
        kept = False
        # この応答で tool_calls の前に流した文。前置きを書いたかを、web_research の arguments の announced で api に知らせる。
        streamed = ""
        if not texts:
            yield chunk(completion_id, request.model, {}, "stop")
            yield "data: [DONE]\n\n"
            return
        try:
            async for text in texts:
                if text is RESEARCHING:
                    # OpenAI の function calling と同じく tool_calls で応答を終える。AIAvatarKit は、これを tool_call の
                    # イベントとしてアプリに送り、登録したツールを実行して、続きを要求する。
                    call_id = f"call_{uuid.uuid4().hex}"
                    parked[conversation] = (call_id, texts)
                    kept = True
                    announced = spoken(streamed)
                    gestured = RESEARCH_TAG in streamed
                    logger.info("research: announced %s, gestured %s", announced, gestured)
                    yield chunk(completion_id, request.model, {"tool_calls": [{
                        "index": 0, "id": call_id, "type": "function",
                        "function": {"name": RESEARCH_FUNCTION, "arguments": json.dumps({"announced": announced, "gestured": gestured})},
                    }]})
                    yield chunk(completion_id, request.model, {}, "tool_calls")
                    yield "data: [DONE]\n\n"
                    return
                streamed += text
                yield chunk(completion_id, request.model, {"content": text})
            yield chunk(completion_id, request.model, {}, "stop")
            yield "data: [DONE]\n\n"
        finally:
            # 要求が取り消されたとき、answer の finally をすぐに走らせる（閉じないと、ガベージコレクションまで遅れる）。
            if not kept:
                await texts.aclose()

    return StreamingResponse(stream(), media_type="text/event-stream")


@app.get("/reminders")
def get_reminders() -> list[dict]:
    return [reminders.view(i) for i in reminders.active(reminders.load())]


@app.get("/reminders/{reminder_id}")
def get_reminder(reminder_id: str) -> dict:
    # 話し終えた 1 回きりの登録も返す。人が戻ったときの再通知（repeat=1）が、話す内容を引く。
    item = reminders.find(reminder_id)
    if item is None:
        raise HTTPException(404, "no such reminder")
    return item


class Fired(BaseModel):
    due: int


@app.post("/reminders/{reminder_id}/fired")
def post_reminder_fired(reminder_id: str, body: Fired) -> dict:
    return {"recorded": reminders.fired(reminder_id, body.due)}


@app.post("/reminders/{reminder_id}/untold")
def post_reminder_untold(reminder_id: str, body: Fired) -> dict:
    if not reminders.untold(reminder_id, body.due):
        raise HTTPException(404, "no such reminder")
    return {"ok": True}


@app.get("/wishes")
def get_wishes() -> dict:
    return {**wishes.view(), "limited": limits.reached()}


@app.get("/work")
def get_work() -> dict:
    return work.view()


@app.get("/work/todos/{todo_id}")
def get_todo(todo_id: str) -> dict:
    # 終えた項目も返す。終えた直後の合図が、話す内容を引く。
    item = work.get(todo_id)
    if item is None:
        raise HTTPException(404, "no such todo")
    return item


@app.post("/work/todos/{todo_id}/done")
def post_todo_done(todo_id: str) -> dict:
    if not work.finish_by_id(todo_id):
        raise HTTPException(404, "no such todo")
    return work.view()


@app.post("/work/todos/{todo_id}/reopen")
def post_todo_reopen(todo_id: str) -> dict:
    if not work.reopen(todo_id):
        raise HTTPException(404, "no such todo")
    return work.view()


@app.delete("/work/todos/{todo_id}")
def delete_todo(todo_id: str) -> dict:
    work.remove_by_id(todo_id)
    return work.view()


class Current(BaseModel):
    todo: str | None


@app.post("/work/current")
def post_current(body: Current) -> dict:
    try:
        work.start(body.todo)
    except ValueError:
        # 例外の文には項目の内容が入るので、応答に含めない。
        raise HTTPException(404, "no such todo") from None
    return work.view()


class Focus(BaseModel):
    started_at: int
    seconds: int
    todo: str | None = None
    part: bool = False


@app.post("/work/focus")
def post_focus(body: Focus) -> dict:
    try:
        work.record_focus(body.started_at, body.seconds, body.todo, body.part)
    except ValueError as e:
        raise HTTPException(422, str(e)) from None
    return work.view()


@app.get("/diary")
def get_diary() -> list[dict]:
    return diary.entries()


@app.get("/health")
def get_health() -> dict:
    return health
