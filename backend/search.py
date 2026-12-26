"""Web の検索のツール。SearXNG（compose.yaml の searxng）か Bing の RSS で検索し、見つかったページの本文を読んで返す。"""
import asyncio
import logging
import os
import re
import threading
import time
from urllib.parse import parse_qs, urlsplit

import feedparser
import httpx
import pypdfium2
from claude_agent_sdk import create_sdk_mcp_server, tool
from htmldate import find_date
from rank_bm25 import BM25Plus
from trafilatura import html2txt

import jma

logger = logging.getLogger("uvicorn.error")

SERVER_NAME = "web"
TOOL = f"mcp__{SERVER_NAME}__web_search"
SEARXNG_URL = os.environ.get("SEARXNG_URL", "http://searxng:8080")
# 両方の提供元が応答しなくても、relay.py の RESEARCH_DEADLINE_SEC までに WebSearch を始められる値にする。
SEARCH_TIMEOUT_SEC = 3
# 気象庁の値は、検索と並行して読む。検索より遅くても、この秒数で諦める。
OFFICIAL_TIMEOUT_SEC = 1.5
# 接続の要求が落ちると、OS は 1 秒後に送り直す。待たずに、つなぎ直す。並行してつなぐと落ちやすいので、1 本を使い回す。
OFFICIAL_CONNECT_SEC = 0.2
# 応答しなかった提供元は、この秒数だけ飛ばす。飛ばさないと、同じ返答で検索し直すたびに SEARCH_TIMEOUT_SEC を待つ。
SKIP_SEC = 60
# 上位のページだけを、短い時間だけ待って読む。8 件を 1 秒まで待つと、答えの正しさは変わらずに、話し終わりが遅くなった。
# 1 件も読まないと、気温や価格の数値が抜粋に無いことがあり、Claude がページを読み直して遅くなる（2026-12-26 の計測）。
PAGES = 4
PAGE_TIMEOUT_SEC = 0.4
# 計測した 41 回とも PAGE_TIMEOUT_SEC に間に合わなかったサイト。読まずに、次の順位のページを読む。
SLOW_SITES = ("wikipedia.org", "kakaku.com", "asahi.com", "kantei.go.jp")
READ_TIMEOUT_SEC = 3
READ_CHARS = 5000
# リリースの一覧のように、似た行が長く続くページでは、質問に合う部分が古い行になる。最新の行がある先頭も、必ず渡す。
READ_HEAD_CHARS = 3000
# 3 MB の一覧のページでは、文字と日付を取り出すだけで 2 秒かかる。HTML は途中まででも読めるが、PDF は全部が要る。
HTML_MAX_BYTES = 1_000_000
PDF_MAX_BYTES = 10_000_000
# PDFium は、複数のスレッドから同時に使えない。スレッドは外から止められないので、時間の上限を付けないと、待つのをやめた PDF を
# 最後まで読み続けて、次の PDF が待たされる。上限までに読んだページは使う。
PDF_TIMEOUT_SEC = 1
pdf_lock = threading.Lock()
# ブラウザーは名乗らない。名乗らなくても、読めるページは減らなかった（2026-12-26 の計測で 97 サイト中 96。残りの 1 つは接続のタイムアウト）。
HEADERS = {"User-Agent": "Mozilla/5.0 (compatible; SearchPageReader/1.0)", "Accept-Language": "ja,en;q=0.5"}
# 電車や飛行機のいまの状況は、WebSearch で調べ直しても見つからず、返事が 6 秒遅れるだけだった（2026-12-26 の計測）。
# 調べ直すほうの例も書かないと、終夜運転の予定のように、調べ直せば見つかることまで調べなくなる。
# 今日の欠航の数のように、今日すでに起きたことは例に書かない。書くと調べ直すが、45 回とも見つからず、返事が 5 秒遅れた（同じ日の計測）。
UNAVAILABLE = ("この検索は、いま使えない。電車や飛行機がいま動いているか、遅れているか、いまの渋滞、いまの停電や断水は、調べ直しても見つからないので、調べ直さず、"
               "いまは確認できないと伝える。終電などの時刻、料金、これからの予定、昨日までのできごとを含めて、ほかのことは、WebSearch で調べ直す。"
               "WebSearch も使えなければ、いまは調べられなかったとだけ伝える。"
               "検索の道具、上限、料金、登録のことは、利用者に話さない。")
# 検索が使えず、気象庁の値だけを返すときに、結果に付ける文。どうするかは relay.py が、フックで Claude に伝える。結果の中に指示を
# 書くと、Claude は、読んだページに混ざった不正な指示とみなして従わず、そのことを利用者に話すことがある。
ONLY_WEATHER = "（検索サイトは応答しなかった。この結果は、気象庁の値だけである。）"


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


def bigrams(text: str) -> list[str]:
    # 分かち書きの辞書を読み込むと、relay のメモリーと起動の時間が増えるので、2 文字ずつに分ける。
    text = re.sub(r"\s+", "", text.lower())
    return [text[i:i + 2] for i in range(len(text) - 1)]


def excerpt(text: str, query: str, chars: int) -> str:
    """質問に最も合う部分を、chars 字だけ切り出す。

    先頭から切ると、メニューで終わって、天気や営業時間の数値が入らないページが多い。語の一致を同じ重みで数えると、メニューや
    ほかの地点が並ぶ部分を選び、全国の気温の表から聞かれた地点の行が落ちる。BM25 は、ページの中で少ない語（地名など）を
    重くする。埋め込みのモデルを使う reranker は、返事が遅くなる。
    """
    step = 200
    parts = [text[i:i + step] for i in range(0, len(text), step)]
    count = chars // step
    if len(parts) <= count:
        return text
    scores = BM25Plus([bigrams(part) for part in parts]).get_scores(list(set(bigrams(query))))
    start = max(range(len(parts) - count + 1), key=lambda i: sum(scores[i:i + count]))
    return "".join(parts[start:start + count])


async def https_only(request: httpx.Request) -> None:
    # 検索の結果やリダイレクトの先が、api や自宅のネットワークの機器を指していても読まない。どれも、正しい証明書の https では応答しない。
    # http の URL も、同じサイトの https で読む。Claude Code の WebFetch も同じである。
    request.url = request.url.copy_with(scheme="https")


def pdf_text(page: bytes) -> str:
    # pypdf は、日本語の 3 MB の PDF に 3 秒かかり、読めない字もあった。pdfminer.six は 8 秒かかった（2026-12-26 の計測）。
    if not pdf_lock.acquire(timeout=PDF_TIMEOUT_SEC):
        raise TimeoutError
    try:
        until, texts = time.monotonic() + PDF_TIMEOUT_SEC, []
        with pypdfium2.PdfDocument(page) as document:
            for p in document:
                if time.monotonic() > until:
                    break
                texts.append(p.get_textpage().get_text_range())
        return " ".join(" ".join(texts).split())
    finally:
        pdf_lock.release()


def extract(page: bytes, url: str, query: str, chars: int, head: int) -> tuple[str, str]:
    if page.startswith(b"%PDF"):
        text, date = pdf_text(page), ""
    else:
        # trafilatura の extract は本文だけを選ぶので、天気や株価の表が落ちる。html2txt はページの文字を全部返し、処理も速い。
        text = " ".join((html2txt(page) or "").split())
        date = find_date(page, url=url, extensive_search=False) or ""
    if not text:
        raise ValueError("no text")
    if len(text) <= head + chars:
        return date, text
    return date, "\n[…]\n".join(filter(None, [text[:head], excerpt(text[head:], query, chars)]))


def page_client(timeout: float) -> httpx.AsyncClient:
    return httpx.AsyncClient(headers=HEADERS, follow_redirects=True, timeout=timeout, event_hooks={"request": [https_only]})


async def read(client: httpx.AsyncClient, url: str, query: str, chars: int, head: int = 0) -> tuple[str, str]:
    async with client.stream("GET", url) as response:
        response.raise_for_status()
        kind = re.search("html|pdf", response.headers.get("content-type", ""))
        if not kind:
            raise ValueError("not html or pdf")
        limit = PDF_MAX_BYTES if kind[0] == "pdf" else HTML_MAX_BYTES
        page = bytearray()
        async for chunk in response.aiter_bytes():
            page += chunk
            if len(page) > limit:
                break
    return await asyncio.to_thread(extract, bytes(page), url, query, chars, head)


async def search(query: str, provider, results: int, chars: int) -> str:
    async with asyncio.timeout(SEARCH_TIMEOUT_SEC), httpx.AsyncClient(headers=HEADERS, timeout=None) as client:
        found = (await provider(client, query))[:results]
    if not found:
        raise RuntimeError("no results")
    urls = [r["url"] for r in found if not (urlsplit(r["url"]).hostname or "").endswith(SLOW_SITES)][:PAGES]
    async with page_client(PAGE_TIMEOUT_SEC) as client:
        tasks = [asyncio.create_task(read(client, url, query, chars)) for url in urls]
        if tasks:
            _, late = await asyncio.wait(tasks, timeout=PAGE_TIMEOUT_SEC)
            for task in late:
                task.cancel()
        pages = dict(zip(urls, await asyncio.gather(*tasks, return_exceptions=True)))
    texts = []
    for r in found:
        page = pages.get(r["url"])
        date, text = ("", "") if page is None or isinstance(page, BaseException) else page
        texts.append(f"Title: {r['title']}\nURL: {r['url']}\nPublished: {(r['date'] or date)[:10] or 'N/A'}\n{r['text']}\n{text}".rstrip())
    return "\n\n".join(texts)


async def official(query: str) -> str:
    try:
        async with (asyncio.timeout(OFFICIAL_TIMEOUT_SEC),
                    httpx.AsyncClient(headers=HEADERS, timeout=httpx.Timeout(OFFICIAL_TIMEOUT_SEC, connect=OFFICIAL_CONNECT_SEC),
                                      transport=httpx.AsyncHTTPTransport(retries=2, limits=httpx.Limits(max_connections=1))) as client):
            return await jma.weather(client, query)
    except Exception as e:
        logger.warning("research: jma failed: %s", type(e).__name__)
        return ""


async def read_page(url: str, question: str) -> str:
    """Claude が WebFetch で読もうとしたページから、質問に合う部分を返す。"""
    started = time.monotonic()
    try:
        async with asyncio.timeout(READ_TIMEOUT_SEC), page_client(READ_TIMEOUT_SEC) as client:
            date, text = await read(client, url, question, READ_CHARS, READ_HEAD_CHARS)
        logger.info("research: page read (%.1fs)", time.monotonic() - started)
        return f"ページは、WebFetch の代わりに relay が読んだ。同じページを読み直さず、次の本文で答える。\nPublished: {date or 'N/A'}\n{text}"
    except Exception as e:
        # エラー文にはページの URL が入るので、種類だけをログに出す。
        logger.info("research: page failed (%.1fs): %s", time.monotonic() - started, type(e).__name__)
        return "このページは読めなかった。ほかの結果で答える。"


skip_until: dict[str, float] = {}


def server(results: int = 8, chars: int = 1800):
    @tool(
        "web_search",
        "Search the web. Always use this tool first, not WebSearch. Returns the title, URL, published date and page text of the top results. "
        "Compare the published date with today's date before you present something as current.",
        {"type": "object", "properties": {
            "query": {"type": "string", "description": "Search keywords in the language of the topic."},
        }, "required": ["query"]},
    )
    async def web_search(args: dict) -> dict:
        weather = asyncio.create_task(official(args["query"]))
        for provider in (yahoo, bing):
            started = time.monotonic()
            if started < skip_until.get(provider.__name__, 0):
                continue
            try:
                text = await search(args["query"], provider, results, chars)
                logger.info("research: %s answered (%.1fs)", provider.__name__, time.monotonic() - started)
                return {"content": [{"type": "text", "text": "\n\n".join(filter(None, [await weather, text]))}]}
            except Exception as e:
                if isinstance(e, (TimeoutError, httpx.TransportError)):
                    skip_until[provider.__name__] = time.monotonic() + SKIP_SEC
                # エラー文には検索の文が入りうるので、上の関数が作った理由のほかは、種類だけをログに出す。
                reason = str(e) if type(e) is RuntimeError else type(e).__name__
                logger.warning("research: %s failed (%.1fs): %s", provider.__name__, time.monotonic() - started, reason)
        text = UNAVAILABLE
        if found := await weather:
            text = f"{found}\n\n{ONLY_WEATHER}"
        return {"content": [{"type": "text", "text": text}]}

    return create_sdk_mcp_server(SERVER_NAME, tools=[web_search])
