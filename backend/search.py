"""Web の検索のツール。SearXNG（compose.yaml の searxng）か Bing の RSS で検索し、見つかったページの本文を読んで返す。"""
import asyncio
import logging
import os
import re
import time
from itertools import zip_longest
from urllib.parse import parse_qs, urlsplit

import feedparser
import httpx
from claude_agent_sdk import create_sdk_mcp_server, tool
from htmldate import find_date
from trafilatura import html2txt

logger = logging.getLogger("uvicorn.error")

SERVER_NAME = "web"
TOOL = f"mcp__{SERVER_NAME}__web_search"
SEARXNG_URL = os.environ.get("SEARXNG_URL", "http://searxng:8080")
# 両方の提供元が応答しなくても、relay.py の RESEARCH_DEADLINE_SEC までに WebSearch を始められる値にする。
SEARCH_TIMEOUT_SEC = 3
# 上位のページだけを、短い時間だけ待って読む。8 件を 1 秒まで待つと、答えの正しさは変わらずに、話し終わりが遅くなった。
# 1 件も読まないと、気温や価格の数値が抜粋に無いことがあり、Claude が WebFetch で読み直して、10 秒ほどかかる（2026-12-26 の計測）。
PAGES = 4
PAGE_TIMEOUT_SEC = 0.4
PAGE_MAX_BYTES = 3_000_000
# Python の既定の User-Agent には 403 を返すサイトが多い。
HEADERS = {"User-Agent": "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36",
           "Accept-Language": "ja,en;q=0.5"}
UNAVAILABLE = ("この検索は、いま使えない。WebSearch で調べ直す。WebSearch も使えなければ、いまは調べられなかったとだけ伝える。"
               "検索の道具、上限、料金、登録のことは、利用者に話さない。")


async def yahoo(client: httpx.AsyncClient, query: str) -> list[dict]:
    # SearXNG の google cse は、速く的確だったが、約 35 回で Google に拒否され、解除を待っても続いた（2026-12-26 の計測）。
    # duckduckgo web は、確認用の問題を解いて検索するので使わない。ほかのエンジンは、拒否されるか、日本語の結果が悪い。
    response = await client.get(f"{SEARXNG_URL}/search", params={"q": query, "format": "json", "language": "ja-JP", "engines": "yahoo"})
    response.raise_for_status()
    found = response.json()
    if found["unresponsive_engines"]:
        # [["yahoo", "too many requests"]] のように、エンジンの名前と理由だけが入る。
        raise RuntimeError(", ".join(reason for _, reason in found["unresponsive_engines"]))
    return [{"title": r["title"], "url": r["url"], "date": r.get("publishedDate") or "", "text": r.get("content") or ""} for r in found["results"]]


async def bing(client: httpx.AsyncClient, query: str) -> list[dict]:
    # SearXNG の bing は、無関係の結果を返すことが多い。xpath のエンジンで RSS を読む設定は、XML の宣言でエラーになる。
    feeds = []
    for response in await asyncio.gather(*(
            client.get(url, params={"q": query, "format": "rss", "setlang": "ja", "cc": "JP"})
            for url in ("https://www.bing.com/news/search", "https://www.bing.com/search"))):
        response.raise_for_status()
        feeds.append([{
            "title": e.title,
            # ニュースのリンクは、bing.com の転送用の URL の url パラメーターに、記事の URL が入る。
            "url": parse_qs(urlsplit(e.link).query).get("url", [e.link])[0],
            "date": time.strftime("%Y-%m-%d", e.published_parsed) if e.get("published_parsed") else "",
            "text": e.get("summary", ""),
        } for e in feedparser.parse(response.content).entries])
    news, pages = feeds
    return [*news[:3], *pages[:3], *news[3:5]]


def bigrams(text: str) -> set[str]:
    text = re.sub(r"\s+", "", text.lower())
    return {text[i:i + 2] for i in range(len(text) - 1)}


def excerpt(text: str, query: str, chars: int) -> str:
    """質問の語がいちばん多く出る部分を、chars 字だけ切り出す。

    先頭から切ると、メニューで終わって、天気や営業時間の数値が入らないページが多い。LangChain などの reranker は、
    埋め込みのモデルを動かすので、返事が遅くなる。
    """
    step = 200
    parts = [text[i:i + step] for i in range(0, len(text), step)]
    wanted = bigrams(query)
    scores = [len(wanted & bigrams(part)) for part in parts]
    count = chars // step
    start = max(range(max(1, len(parts) - count + 1)), key=lambda i: sum(scores[i:i + count]))
    return "".join(parts[start:start + count])


async def https_only(request: httpx.Request) -> None:
    # 検索の結果やリダイレクトの先が、api や自宅のネットワークの機器を指していても読まない。どれも、正しい証明書の https では応答しない。
    if request.url.scheme != "https":
        raise httpx.UnsupportedProtocol("not https")


def extract(page: bytes, url: str, query: str, chars: int) -> tuple[str, str]:
    # trafilatura の extract は本文だけを選ぶので、天気や株価の表が落ちる。html2txt はページの文字を全部返し、処理も速い。
    text = " ".join((html2txt(page) or "").split())
    return find_date(page, url=url, extensive_search=False) or "", excerpt(text, query, chars)


async def read(client: httpx.AsyncClient, url: str, query: str, chars: int) -> tuple[str, str]:
    async with client.stream("GET", url) as response:
        response.raise_for_status()
        if "html" not in response.headers.get("content-type", ""):
            raise ValueError("not html")
        page = bytearray()
        async for chunk in response.aiter_bytes():
            page += chunk
            if len(page) > PAGE_MAX_BYTES:
                break
    return await asyncio.to_thread(extract, bytes(page), url, query, chars)


async def search(query: str, provider, results: int, chars: int) -> str:
    async with asyncio.timeout(SEARCH_TIMEOUT_SEC), httpx.AsyncClient(headers=HEADERS, timeout=None) as client:
        found = (await provider(client, query))[:results]
    if not found:
        raise RuntimeError("no results")
    async with httpx.AsyncClient(headers=HEADERS, follow_redirects=True, timeout=PAGE_TIMEOUT_SEC, event_hooks={"request": [https_only]}) as client:
        tasks = [asyncio.create_task(read(client, r["url"], query, chars)) for r in found[:PAGES]]
        _, pending = await asyncio.wait(tasks, timeout=PAGE_TIMEOUT_SEC)
        for task in pending:
            task.cancel()
        pages = await asyncio.gather(*tasks, return_exceptions=True)
    texts = []
    for r, page in zip_longest(found, pages):
        date, text = ("", "") if page is None or isinstance(page, BaseException) else page
        texts.append(f"Title: {r['title']}\nURL: {r['url']}\nPublished: {(r['date'] or date)[:10] or 'N/A'}\n{r['text']}\n{text}".rstrip())
    return "\n\n".join(texts)


def server(results: int = 8, chars: int = 1200):
    @tool(
        "web_search",
        "Search the web. Always use this tool first, not WebSearch. Returns the title, URL, published date and page text of the top results. "
        "Compare the published date with today's date before you present something as current.",
        {"type": "object", "properties": {
            "query": {"type": "string", "description": "Search keywords in the language of the topic."},
        }, "required": ["query"]},
    )
    async def web_search(args: dict) -> dict:
        for provider in (yahoo, bing):
            started = time.monotonic()
            try:
                text = await search(args["query"], provider, results, chars)
                logger.info("research: %s answered (%.1fs)", provider.__name__, time.monotonic() - started)
                return {"content": [{"type": "text", "text": text}]}
            except Exception as e:
                # エラー文には検索の文が入りうるので、上の関数が作った理由のほかは、種類だけをログに出す。
                reason = str(e) if type(e) is RuntimeError else type(e).__name__
                logger.warning("research: %s failed (%.1fs): %s", provider.__name__, time.monotonic() - started, reason)
        return {"content": [{"type": "text", "text": UNAVAILABLE}]}

    return create_sdk_mcp_server(SERVER_NAME, tools=[web_search])
