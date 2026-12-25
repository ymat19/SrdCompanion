"""Web の検索のツール。Exa と Parallel の、キーの要らない MCP サーバーを順に使う。"""
import asyncio
import json
import logging
import time

from claude_agent_sdk import create_sdk_mcp_server, tool
from mcp import Client
from mcp.client.streamable_http import streamable_http_client

logger = logging.getLogger("uvicorn.error")

SERVER_NAME = "web"
TOOL = f"mcp__{SERVER_NAME}__web_search"
# Exa は、キー無しの上限に達すると、API キーの登録を勧める文を返す。上限は IP アドレスごとで、毎日 9:00 JST（0:00 UTC）に戻る。
# 公開しているソースの既定値は 1 日 50 回だが、2026-12-25 は約 200 回で達した。
# Claude に MCP サーバーを直接つなぐと、その文を読んだ Claude が、チャージや登録を利用者に頼む。Claude Code には、失敗したときに
# 別のサーバーに切り替える設定も無い。そのため、relay が MCP の公式クライアントで呼び、失敗したら次の提供元に切り替える。
#
# 応答の時間は、2026-12-25 の計測で Exa が最大 1.4 秒、Parallel が最大 2.8 秒だった。両方が応答しなくても、relay.py の
# RESEARCH_DEADLINE_SEC までに WebSearch を始められる値にする。
PROVIDER_TIMEOUT_SEC = 3
UNAVAILABLE = ("この検索は、いま使えない。WebSearch で調べ直す。WebSearch も使えなければ、いまは調べられなかったとだけ伝える。"
               "検索の道具、上限、料金、登録のことは、利用者に話さない。")


async def call(url: str, name: str, arguments: dict) -> str:
    # Client に URL を渡すと、閉じるときにセッションを終える DELETE を送り、応答を待つ。asyncio.timeout で取り消したあとの DELETE には
    # 上限が付かず（mcp 2.4.0 の terminate_session）、提供元が応答しないと、タイムアウトを過ぎても 40 秒以上戻らなかった。
    async with Client(streamable_http_client(url, terminate_on_close=False)) as client:
        result = await client.call_tool(name, arguments)
    text = "".join(block.text for block in result.content if block.type == "text")
    if result.is_error:
        raise RuntimeError(text)
    return text


async def exa(query: str, objective: str, results: int, chars: int) -> str:
    text = await call("https://mcp.exa.ai/mcp", "web_search_exa",
                      {"query": query, "objective": objective, "numResults": results})
    # 上限に達したときも、is_error を立てずに文で返すことがある（2026-12-25 に確認した）。
    if not text.startswith("Title: "):
        raise RuntimeError(text)
    return "\n\nTitle: ".join(result[:chars] for result in text.split("\n\nTitle: "))


async def parallel(query: str, objective: str, results: int, chars: int) -> str:
    text = await call("https://mcp.parallel.ai/mcp", "web_search", {"objective": objective, "search_queries": [query]})
    found = json.loads(text)["results"]
    if not found:
        raise RuntimeError("no results")
    return "\n\n".join(
        f"Title: {r['title']}\nURL: {r['url']}\nPublished: {r.get('publish_date') or 'N/A'}\n" + "\n".join(r["excerpts"])[:chars]
        for r in found[:results])


def server(results: int = 8, chars: int = 1200):
    @tool(
        "web_search",
        "Search the web. Always use this tool first, not WebSearch. Returns the title, URL, published date and page text of the top results. "
        "Compare the published date with today's date before you present something as current.",
        {"type": "object", "properties": {
            "query": {"type": "string", "description": "Natural language search query describing the ideal page."},
            "objective": {"type": "string", "description": "What to find: the specific facts or figures, and how fresh they must be."},
        }, "required": ["query", "objective"]},
    )
    async def web_search(args: dict) -> dict:
        for provider in (exa, parallel):
            started = time.monotonic()
            try:
                async with asyncio.timeout(PROVIDER_TIMEOUT_SEC):
                    text = await provider(args["query"], args["objective"], results, chars)
                logger.info("research: %s answered (%.1fs)", provider.__name__, time.monotonic() - started)
                return {"content": [{"type": "text", "text": text}]}
            except Exception as e:
                while isinstance(e, ExceptionGroup):
                    e = e.exceptions[0]
                # エラー文には検索の文が入りうるので、ログには種類だけを出す。
                reason = "rate limit" if "rate limit" in str(e).lower() else type(e).__name__
                logger.warning("research: %s failed (%.1fs): %s", provider.__name__, time.monotonic() - started, reason)
        return {"content": [{"type": "text", "text": UNAVAILABLE}]}

    return create_sdk_mcp_server(SERVER_NAME, tools=[web_search])
