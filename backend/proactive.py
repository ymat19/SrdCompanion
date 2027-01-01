"""自発的な発話（Item 79）の話題を選び、話す材料を集めて、LLM に渡すプロンプトを作る。"""
import asyncio
import html
import json
import logging
import random
import re
import sqlite3
import xml.etree.ElementTree as ElementTree
from datetime import datetime, timedelta, timezone
from email.utils import parsedate_to_datetime
from pathlib import Path

import httpx

logger = logging.getLogger("server")

# 日本は夏時間が無いので、tzdata の無いイメージでも使える固定のオフセットにする。
JST = timezone(timedelta(hours=9))
# 材料を取得するときの User-Agent。Wikimedia は、httpx の既定の User-Agent を 403 で断る。
USER_AGENT = "companion-backend/1.0"
WIKIPEDIA_API = "https://ja.wikipedia.org/w/api.php"
# 1 回に渡す材料の上限。話すのは 1 つの事実だけなので、多くは渡さず、毎回違う部分を渡す。
DAY_MAX_CHARS = 1000
ARTICLE_MAX_CHARS = 1000
# 人が来てからこの秒以内なら、「いま来たところ」として LLM に伝える。
ARRIVED_WITHIN_SECONDS = 60
# 一度「おかえり」と言ったら、この間は、席を外して戻るたびに迎えない（2026-12-24 に、22 分間で 4 回迎えていた）。
WELCOME_INTERVAL = timedelta(hours=1)
# 同じ話を避けるために LLM に渡す、過去の自発的な発話の範囲。
PAST_DAYS, PAST_LIMIT = 7, 25
# 全部の種類を全文で渡すと 1 万文字になり、使うトークンの半分を占める（2026-12-25）。同じ種類のものだけを、何の話だったかが
# 分かる長さで渡す。
PAST_HEAD_CHARS = 45
# 感想はいつも最後の文にあり、先頭だけを渡すと、同じ感想を繰り返す。直近のものだけ、終わりの部分も渡す。
PAST_TAIL_COUNT, PAST_TAIL_CHARS = 8, 25
# 同じ話題になりうる種類。クリスマスは今日が何の日かとニュースの両方に、技術の話は会話の話題とニュースの両方に出る。
PAST_GROUPS = [{"proactive_news", "proactive_talk", "proactive_day", "summaries"}]
# どの話にも付く決まった文。話題が分からなくなるので、先頭を取る前に除く。
PAST_BOILERPLATE = re.compile(r"おかえり。|さっきまで[^。]*。|(?:今日|きのう|おととい|この前)、?(?=[^。]*話)|、?(?:ちょっと)?(?:調べて|見て|探して|読んで)みるね。?")
# 利用者の発言のうち、すべての合図に付ける範囲。自発的な発話は会話と別のセッションで作るので、渡さないと、頼まれた呼び方や話し方に
# ならない。長く残る希望は、1 日ごとの記憶の整理が記憶に残すので、それまでの 2 日分でよい。
RECENT_HOURS, RECENT_LIMIT, RECENT_CHARS = 48, 20, 60
TALK_DAYS, TALK_SAMPLES, TALK_MIN_CHARS = 30, 5, 10
# 話しかけ方への頼み。会話の話題の材料がこれだけのときに渡すと、LLM が話題にせず、何も話さない（2026-12-25 の再生で 1 件）。
SELF_TALK_REQUEST = re.compile("話しかけ|そっとして|静かに|黙って|寝かせて|邪魔|声.?かけ")
# 「豆知識はもういらない」「回数は元に戻して」のように、発言だけでは分からない頼みは、返事で分かる。relay は、頼みを登録するときに必ず
# 「わかった。」か「わかりました。」（wishes.py の ACCEPTED）から話す。
# お礼などで登録を保留するときの「うん。」「はい。」は、ほかの返事にも多いので含めない。そのときの発言は、上の語を含む。
SELF_TALK_REPLY = re.compile(r"^\s*(?:わかった|わかりました)。|話しかけ|自分から|いつもどおり")
STOCK_INTERVAL_SEC = 30 * 60
# 話した文の語（漢字、カタカナ、英数字の並び）のうち、ニュースの行にもあるものがこの割合以上なら、同じ出来事を話したとみなす。2026-12-25 の
# 再生では、話したニュースの行は 0.6 以上、続報は 0.5 以上、別のニュースは 0.38 以下だった。
WORDS = re.compile("[一-龥々]{2,}|[ァ-ヶー]{2,}|[A-Za-z0-9]{2,}")
TOLD_SHARE = 0.5
# 調べる前の一言から、物の名前を取り出す。
TALK_THING = re.compile(r"(?:(?:今日|きのう|おととい|この前|先週|先月|\d+日前|最近)[、に]?)?(?:話してくれた)?(.{2,20}?)(?:の話|のこと)")
# どの物事の話にも出るので、同じ話かを見分けるのに使わない語。
COMMON_WORDS = {"今日", "昨日", "明日", "最近", "情報", "話題", "自分", "時間", "仕事"}
# だれでも知っている日。由来を話しても、利用者が知らなかったことにならない。
KNOWN_DAYS = re.compile("クリスマス|元日|大晦日|節分|バレンタイン|ひな祭り|七夕|ハロウィ")
# 発話の種類を残す件数と、合図を受けてから話し終えるまでの最長の時間。アプリは要求を 30 秒で打ち切る。
LOG_LIMIT, KIND_WINDOW = 300, timedelta(minutes=1)


def read(name: str) -> str:
    return (Path(__file__).parent / f"{name}.md").read_text().strip()


# 自発的な発話に共通の決まりは、character_aside.md に書く。合図のたびに渡すと、キャッシュが効かず、使うトークンが増える。
# 自発的な発話は、返事が要らない内容で完結させる（オーナーの「私に何か問いかけるようなせりふをやめさせろ」。Item 79）。応答を求めてよいのは、
# 長い間放置されたときの合図（proactive_long.md）だけなので、それ以外の自発的な発話のプロンプトの末尾に付ける。
SELF_CONTAINED_RULE = "\n" + read("proactive_self_contained")
# 自発的な発話で、キャラが自分の行動を作り話しないための指示（オーナーの「まるで実態とあってない嘘ばかりついてるんだが」。Item 79）。
TRUTH_TEMPLATE = "\n" + read("proactive_truth")
PAST_TEMPLATE = "\n" + read("proactive_past")
RECENT_TEMPLATE = "\n" + read("proactive_recent")
LONG_TEMPLATE = read("proactive_long")
STARTUP_TEMPLATE = read("proactive_startup")

# 短い間隔の話題と、同じ話題をもう一度選ぶまでに空ける時間。astrbot_proactive_reply が、自発的に話すたびに random.choice で 1 件を
# 選ぶのに倣う。天気は、気象庁が予報を 5 時、11 時、17 時に発表するので、同じ予報を繰り返さないよう 6 時間空ける。
# リマインダーは、同じ予定を何度も話すと、残り時間のような中身の無い話になるので、半日空ける。時刻になれば、別に知らせる。
TOPIC_INTERVALS = {
    "proactive_news": timedelta(0),
    "proactive_doing": timedelta(0),
    "proactive_talk": timedelta(0),
    "proactive_day": timedelta(hours=3),
    "proactive_reminder": timedelta(hours=12),
    "proactive_weather": timedelta(hours=6),
}
TOPIC_TEMPLATES = {name: read(name) for name in TOPIC_INTERVALS}

# 利用者が断った種類（wishes.py のツールの avoid の語）と、選ばない話題。渡して LLM に判断させると、話せる話題が残っていても黙る。
AVOIDED_TOPICS = {
    "豆知識": {"proactive_doing", "proactive_day"},
    "ニュース": {"proactive_news", "summaries"},
    "天気": {"proactive_weather"},
    "予定": {"proactive_reminder"},
}
AVOID_RULE = "\n利用者が、あなたから話さないでほしいと頼んだもの: {avoid}。どの指示よりも優先して、これに当たることは話さない。ほかの内容で話す。"
# 話さないときに、LLM に渡す文の代わりに返す値。
SILENT = "$silent"

# アプリの IMERIS.json の activities の id と、LLM に渡す説明。読書は姿勢ごとに id が分かれているので、read にまとめる。
ACTIVITY_LINES = {
    "work": "机に座って、ノートパソコンを使っていた",
    "drink": "缶のレモンサワーを飲んでいた",
    "phone": "座って、スマートフォンを見ていた",
    "sleep": "ベッドで寝ていた",
    "read": "本を読んでいた",
    "snack": "お菓子を食べていた",
    "game": "携帯ゲーム機で遊んでいた",
    "kitchen_coffee": "キッチンで、コーヒーをいれていた",
    "kitchen_drink": "キッチンで、いれたコーヒーを飲んでいた",
    "kitchen_sweep": "キッチンの床を、ほうきで掃いていた",
    "kitchen_window": "キッチンの窓を拭いていた",
    "doze": "うとうとしていた",
}
# していた行動と豆知識のつなげ方。していた行動に触れずに豆知識だけを話すと、なぜ今その話をするのかが分からない（2026-12-25 の
# レビューで、そう聞こえた 9 件はすべてこの場合）。同じ行動が続くと、LLM は毎回「さっきまで〜していたよ」で始め、「前と違う文で
# 始める」と指示しても変えないので、コードで順番に選ぶ。
DOING_STYLES = [
    "最初の文で、さっきまでしていたことを短く話し、続けて、それにまつわる事実を話す。",
    "最初の文から、事実を話し始める。最後に、さっきまでそれをしていたと、短い文で付ける。「この話をした」とは言わない。",
    "していたことと事実を、最初の 1 文の中でつなげる（例:「さっきまで使っていたノートパソコンは、〜」「さっき寝ていたベッドは、〜」）。事実が、していたことに出てくる物の話でなければ、つなげずに、していたことを 1 文で話してから、事実を話す。",
]
DOING_SPOKEN = "さっきまで、{doing}。話しかけるためにやめたので、過去のこととして話す。記事の題名の物を、実際に使った、食べた、読んだとは言わない。"
# 前に利用者と話した物事を、いま話す理由の言い方。例を 1 つだけ見せると、LLM は毎回それをまねる（2026-12-25 の再生で、118 件中
# 51 件が「〇〇のこと、ちょっと見てみるね」）ので、コードで順番に選ぶ。
TALK_OPENINGS = [
    "【いつ】〇〇の話をしていたから、新しいことが出ていないか見てみるね",
    "【いつ】話してくれた〇〇のことで、知らせたいことがないか探してみるね",
    "【いつ】〇〇の話が出たから、もう少し調べてみるね",
    "〇〇の話、【いつ】聞かせてくれたから、続きを調べてみるね",
]
# 前に利用者と話した物事について、調べて話す内容。豆知識を断られている間も TALK_WANTED のままにすると、物の由来や作り方を話す
# （2026-12-25 の再生で、4 件中 2 件）。
TALK_WANTED = "新しい情報か、あまり知られていない事実"
TALK_WANTED_NEWS = "、この 1 年に発表された新しい情報（製品、更新、催し、調査の結果など）だけ（由来、歴史、作り方、仕組み、昔の話は、利用者が断った豆知識なので話さない）"
# ニュースを調べる前の一言。同じ理由で、順番に選ぶ。
NEWS_OPENINGS = [
    "〇〇のニュース、ちょっと見てみるね",
    "〇〇の話題が出ているみたい。詳しく見てみるね",
    "〇〇っていう見出しが出ているよ。中を読んでみるね",
]
# 調べずに話すニュースの、最初の文。
NEWS_STARTS = [
    "「〇〇のニュースだけど」のように、何のニュースかを言ってから話す。",
    "最初の文は、「きのう」のように、行の最初の言い方から始める。",
    "最初の文は、そのニュースの主役（人、会社、場所、物）の名前から始める。",
]
# 事実の文末。指示しないと、半分の発話が「〜なんだって」で終わる（2026-12-25 のレビューで、118 件中 56 件）。
ENDINGS = [
    "事実は「〜だよ」「〜なんだ」と言い切る。「〜なんだって」「〜らしいよ」は使わない。",
    "事実は「〜したよ」「〜しているよ」「〜なんだよ」と話す。「〜なんだって」「〜らしいよ」は使わない。",
    "最初の事実だけを「〜したんだって」か「〜らしいよ」と話し、ほかの文は「〜だよ」と言い切る。",
]
# 行動の報告に添える豆知識のもとにする、日本語の Wikipedia の記事。行動だけを渡すと、話せるのは気分だけになり、中身の無い発話になる
# （2026-12-23〜25 の本番の発話 16 件すべて）。立っているだけ（stand）は、話すことが無いので載せない。
SLEEP_ARTICLES = ["睡眠", "夢", "枕", "布団", "ベッド", "いびき", "あくび", "寝言", "昼寝", "目覚まし時計", "抱き枕", "毛布"]
COFFEE_ARTICLES = ["コーヒー", "コーヒー豆", "コーヒーミル", "コーヒーノキ", "インスタントコーヒー", "エスプレッソ", "カフェ・オ・レ", "喫茶店", "やかん"]
ACTIVITY_ARTICLES = {
    "work": ["ノートパソコン", "キーボード (コンピュータ)", "コピー・アンド・ペースト", "マウス (コンピュータ)", "ユニバーサル・シリアル・バス", "机", "スクリーンセーバー", "デバッグ", "バグ"],
    "drink": ["チューハイ", "レモン", "焼酎", "炭酸水", "イージーオープンエンド", "居酒屋", "乾杯", "缶"],
    "phone": ["スマートフォン", "携帯電話", "絵文字", "自撮り", "QRコード", "タッチパネル", "顔文字", "着信メロディ", "フリック入力"],
    "sleep": SLEEP_ARTICLES,
    "doze": SLEEP_ARTICLES,
    "read": ["本", "文庫本", "栞", "図書館", "推理小説", "書店", "神田神保町", "積読", "活版印刷", "絵本", "速読術"],
    "snack": ["駄菓子", "スナック菓子", "ポテトチップス", "チョコレート", "クッキー", "煎餅", "グミ", "ポップコーン", "キャラメル", "おやつ", "綿菓子"],
    "game": ["コンピュータRPG", "ゲームボーイ", "ゲーム&ウオッチ", "コンピュータゲーム", "テトリス", "十字キー", "ニンテンドーDS", "ドット絵", "チップチューン", "イースターエッグ (隠し要素)"],
    "kitchen_coffee": COFFEE_ARTICLES,
    "kitchen_drink": COFFEE_ARTICLES,
    "kitchen_sweep": ["箒", "掃除", "塵取り", "掃除機", "モップ"],
    "kitchen_window": ["窓", "ガラス", "結露", "カーテン", "雑巾", "ステンドグラス"],
}
# NHK ニュースの RSS（https://www.nhk.or.jp/toppage/rss/index.html 。個人の利用に限って提供されている）の分野。要約と日時が入って
# いるので、Web で調べずに話せる。
NEWS_SUMMARIES = {"cat1": "社会", "cat2": "文化とエンタメ", "cat3": "科学と医療", "cat5": "経済", "cat6": "国際", "cat7": "スポーツ"}
# NHK に無い分野は、Yahoo!ニュースのトピックスの RSS（https://news.yahoo.co.jp/rss）から見出しだけを取り、Web で調べて話す。記事のページは、
# robots.txt が自動の読み取りを断っているので読まない。None は、見出しを渡さず、利用者の好みから選ばせる。好みだけから選ばせると、
# 2026-12-22〜25 の 11 件が、全部 IT とセキュリティになった。
NEWS_HEADLINES = {None: "", "it": "IT", "local": "地域"}
NEWS_DAYS, NEWS_MAX_CHARS = 3, 600
# 世間話に合わないニュースと記事の段落の語。LLM にも同じことを指示するが、候補のほとんどが暗い話だと、選ぶ途中の考えをそのまま話すことがある
# （2026-12-25 の再生で、「選べるのは、〜あたりです」と話した）ので、先に除く。
GRIM = re.compile("事件|自殺|追悼|事故|逮捕|容疑|捜査|告発|起訴|裁判|判決|違反|処分|指導|不正|虐待|暴力|被害|死亡|死去|死者|遺体|火災|火事|地震|津波|災害|大雪|警報|障害|戦争|停戦|攻撃|ミサイル|軍|感染|倒産")
# 「くぁwせdrftgyふじこlp」のように、声にできない文字列のある段落。
UNREADABLE = re.compile("[ぁ-ん][a-z][ぁ-ん]")
NEWS_EXCLUDED = "事件、事故、災害、訃報、暴力、犯罪、不祥事、行政処分の話は選ばない。"
NEWS_SEARCH = """
選んだら、一言（今回の言い方:「[anim:research]{opening}{example}」。〇〇は、「AI のニュース」のような分野の名前ではなく、具体的な話題にする）を話して、Web で調べてから話す。ここ 3 日以内のニュースだけを話す。日は、検索の結果に書いてある日のとおりに話し、分からなければ言わない。"""
NEWS_FROM_TASTE = "あなたが覚えている利用者の好みから、利用者が関心を持ちそうな時事の話題を 1 つ選ぶ。好みが分からなければ、日本の時事から選ぶ。" + NEWS_EXCLUDED + NEWS_SEARCH + "3 日以内の記事が無ければ、一言で言った話題の、いちばん新しい出来事を、いつのことかを付けて話す。3 か月より前のことを「新しい」「出たばかり」と言わない。3 日以内の記事が無かったことは言わない。"
NEWS_FROM_HEADLINES = """次は、{genre}のニュースの、いまの見出しである。
<headlines>
{headlines}
</headlines>
この中から、机の上の相棒が世間話として話すのに合うものを 1 つ選ぶ。""" + NEWS_EXCLUDED + "どれも合わなければ、同じ分野のほかのニュースを選ぶ。" + NEWS_SEARCH + "見出しと違う出来事の記事しか無ければ、見出しに書いてあることだけを話す。"
NEWS_FROM_SUMMARIES = """次は、{genre}のニュースの、日と見出しと要約である。
<news>
{summaries}
</news>
この中から、机の上の相棒が世間話として話すのに合うものを 1 つ選び、書いてあることだけを、行の最初の言い方で、いつのことかを話す。""" + NEWS_EXCLUDED + "どれも合わなければ、いちばん身近なものを選ぶ。Web では調べない。{start}"
# 開いた直後のあいさつに添える話。時刻だけを渡すと、時刻を読み上げて「あたたかくしてね」で終わる。
STARTUP_EXTRAS = {
    "proactive_reminder": "あいさつに続けて、利用者が登録した、これから来るリマインダーを 1 つ、時刻と内容が分かるように伝える: {facts}",
    "proactive_weather": "最初に、短いあいさつを書く。そのあとに、これからの時間の天気を 1 文で伝える。気象庁の予報は次のとおり。覚えていることから利用者の住んでいる場所が分かれば、そこにいちばん近い都市を、分からなければ全国のおおまかな様子を話す。一覧に無いことは足さない。\n<facts>\n{facts}\n</facts>",
    "summaries": "あいさつに続けて、次のニュースから、事件、事故、災害、訃報、暴力、犯罪、不祥事、行政処分ではないものを 1 つ選び、いつ何があったかを、知らない人にも分かる 1 文で伝える。書いてあることだけを話し、Web では調べない。\n<news>\n{facts}\n</news>",
    "proactive_day": "あいさつに続けて、今日が何の日かを 1 つ、由来と一緒に 1 文で伝える。今日の日付の記念日と年中行事は、次のとおり（出典: ウィキペディア日本語版）。一覧に無いことは足さない。\n<facts>\n{facts}\n</facts>",
}
STARTUP_ONLY_GREETING = "短いあいさつを 1 文だけ話す。"
# 長い間隔の発話で頼むこと。どれも、アプリで本当にできることにする。頼むことを LLM に決めさせると、ほぼ毎回「ちょっとだけおしゃべりして」になる。
PLEAS = [
    "端末の画面で、頭をなでてほしいとねだる。",
    "しりとりに誘い、最初の言葉を 1 つ言う。",
    "だれでも知っている定番のなぞなぞを 1 問、よく知られた文のまま出す。答えは、まだ言わない。",
    "答えが 1 つに決まる、動物か食べ物のやさしいクイズを 1 問出す。答えは、まだ言わない。",
    "アプリの音楽をかけてほしいとねだる。",
    "アプリの服装のメニューで、別の服に着替えさせてほしいとねだる。",
    "身近な物の二択を 1 つ出して、どっちが好きかを聞く。",
    "気になっていることを、何か 1 つ、わたしに調べさせてほしいとねだる。",
    "今日あったことを、何か 1 つだけ聞かせてほしいとねだる。",
    "見たいポーズか表情を 1 つ言ってほしい、と頼む。",
    "好きな食べ物を 1 つ教えてほしいとねだる。",
    "豆知識を聞きたいか、面白い話を聞きたいか、選んでほしいと頼む。",
]


def describe_elapsed(delta: timedelta) -> str:
    seconds = max(int(delta.total_seconds()), 0)
    if seconds < 60:
        return f"約{seconds}秒"
    minutes = seconds // 60
    hours, rest = divmod(minutes, 60)
    if hours >= 24:
        return f"約{hours // 24}日{hours % 24}時間"
    return f"約{hours}時間{rest}分" if hours else f"約{minutes}分"


def describe_time(at: datetime) -> str:
    return f"{at:%Y年%m月%d日}（{'月火水木金土日'[at.weekday()]}曜日）{at:%H:%M}"


def greeting_line(last: datetime | None, now: datetime) -> str:
    """アプリを開いたときのあいさつで、前の会話からの時間に触れるか。LLM に決めさせると、日数を間違えて、話しながら言い直す。"""
    days = (now.date() - last.date()).days if last else 0
    if not last or now - last < timedelta(days=1):
        return "前に話してからの時間には触れない。"
    return f"「{'一日' if days == 1 else f'{days}日'}ぶりだね」と短く付ける。"


def describe_day(at: datetime, now: datetime) -> str:
    """話した日の言い方。LLM に日付から数えさせると間違えるので、コードで決める。"""
    days = (now.date() - at.date()).days
    return ("今日", "きのう", "おととい")[days] if days < 3 else "この前"


def presence_line(present: int | None, absent: int | None, welcomed: bool = False) -> str:
    # 人が来たばかりか、前からいるかと、来る前にいなかった時間を、LLM に伝える。値が無い（ELF-MN1 に接続していない）ときは省く。
    # オーナーの指示: 「いま来た」ときは、それに基づいた発話が望ましい。前からいるときは参考情報で、発話に反映しなくてもよい。
    if present is None:
        return ""
    before = f"その前の{describe_elapsed(timedelta(seconds=absent))}は、いなかった。" if absent is not None else ""
    if present >= ARRIVED_WITHIN_SECONDS:
        return f"（参考）利用者は、{describe_elapsed(timedelta(seconds=present))}前から ELF-MN1 の前にいる。{before}「おかえり」とは言わない。この情報は、話しかけの内容に反映しなくてもよい。"
    greeting = "少し前にも迎えたので、今回は「おかえり」と言わず、内容から話し始める。" if welcomed else "最初に「おかえり」と短く迎えてから、内容を話す。"
    return f"利用者は、いま ELF-MN1 の前に来たところ。{before}{greeting}"


def activity_of(arguments: str) -> str:
    """合図の act=<id> から、ACTIVITY_LINES の名前を返す。行動を付けない古いアプリや、表に無い行動のときは空文字。"""
    found = re.search(r" act=([a-z0-9_]+)", arguments)
    name = re.sub(r"^read_.*", "read", found.group(1)) if found else ""
    return name if name in ACTIVITY_LINES else ""


def truth_rule(activity_line: str = "") -> str:
    return TRUTH_TEMPLATE.format(activity_line=activity_line or "いまの気持ちと、話題への感想だけを話してよい。直前まで何をしていたかには、触れない。")


def own_facts(activity_line: str = "") -> str:
    return "\nあなた自身のことで話してよい事実: " + (activity_line or "いまの気持ちと、話題への感想だけ。直前まで何をしていたかには、触れない。")


class Past:
    """AIAvatarKit が要求ごとに残す performance_records から読む、利用者の要求と自発的な発話。

    会話（Claude Code のセッション）は端末ごとに分かれ、プロセスのメモリーはデプロイで消えるので、どちらも同じ話を避ける根拠にできない。
    """

    def __init__(self, db_path: str, user_id: str, now: datetime, kinds: list[tuple[datetime, str]]) -> None:
        since = (now - timedelta(days=TALK_DAYS)).astimezone(timezone.utc)
        connection = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True, timeout=1)
        try:
            rows = connection.execute(
                "SELECT created_at, request_text, response_voice_text FROM performance_records"
                " WHERE user_id = ? AND created_at >= ? ORDER BY created_at DESC", (user_id, str(since))).fetchall()
        finally:
            connection.close()
        self.speeches: list[tuple[str, str]] = []  # 種類と、話した文
        self.welcomed = False
        self.spoke_at: datetime | None = None  # 最後に自分から話した時刻
        self.talks: list[str] = []
        self.recent: list[str] = []
        self.last_user_at: datetime | None = None
        self.unreplied = 0
        for created_at, request, response in rows:
            at, request = datetime.fromisoformat(created_at).astimezone(JST), (request or "").strip()
            if request.startswith("$proactive"):
                if response:
                    self.spoke_at = self.spoke_at or at
                if response and self.last_user_at is None and not request.startswith("$proactive_startup"):
                    self.unreplied += 1
                if response and now - at < timedelta(days=PAST_DAYS):
                    # 行は話し終えたあとに書かれるので、その直前に選んだ種類が、その発話の種類である。
                    kind = next((name for chosen, name in reversed(kinds) if timedelta(0) <= at - chosen < KIND_WINDOW), "")
                    self.speeches.append((kind, " ".join(response.split())))
                    self.welcomed = self.welcomed or now - at < WELCOME_INTERVAL and "おかえり" in response
            elif not request.startswith("$") or request.startswith("$touch_"):
                self.last_user_at = self.last_user_at or at
                if not request.startswith("$") and now - at < timedelta(hours=RECENT_HOURS) and len(self.recent) < RECENT_LIMIT:
                    self.recent.append(f"- {at:%m/%d %H:%M} {' '.join(request.split())[:RECENT_CHARS]}")
                if not request.startswith("$") and len(request) >= TALK_MIN_CHARS and not SELF_TALK_REQUEST.search(request) and not SELF_TALK_REPLY.search(response or ""):
                    self.talks.append(f"{describe_day(at, now)}: {request[:80]} → あなたの返事: {' '.join((response or '').split())[:60]}")

    def manners(self) -> str:
        return RECENT_TEMPLATE.format(recent="\n".join(self.recent)) if self.recent else ""

    def rule(self, kind: str) -> str:
        """同じ話題になりうる種類の、前に話したこと。種類の分からない、種類を残す前の発話も含める。"""
        if kind == "proactive_weather":
            # 予報は同じ内容になりうるので、渡すと、話したあとに「すでに話していたので、見直します」と続ける（2026-12-25 の再生）。
            return ""
        kinds = next((kinds for kinds in PAST_GROUPS if kind in kinds), {kind}) | {""}
        texts = [PAST_BOILERPLATE.sub("", text).strip() for past_kind, text in self.speeches if past_kind in kinds][:PAST_LIMIT]
        return PAST_TEMPLATE.format(speeches="\n".join(
            f"- {text[:PAST_HEAD_CHARS]}" + (f"…{text[-PAST_TAIL_CHARS:]}" if index < PAST_TAIL_COUNT else "") for index, text in enumerate(texts))) if texts else ""


class State:
    """話題と頼みごとを最後に選んだ時刻。デプロイで消えると、同じ話題を 1 日に何度も選ぶので、ファイルに残す。"""

    def __init__(self, path: Path) -> None:
        self.path = path
        try:
            self.users = json.loads(path.read_text())
        except (OSError, ValueError):
            self.users = {}

    def used_at(self, user_id: str) -> dict[str, str]:
        return self.users.setdefault(user_id, {})

    def use(self, user_id: str, name: str, now: datetime) -> None:
        used = self.used_at(user_id)
        used.pop(name, None)
        used[name] = now.isoformat()  # 選んだ順に並ぶ
        self.save()

    def save(self) -> None:
        temporary = self.path.with_suffix(".tmp")
        temporary.write_text(json.dumps(self.users, ensure_ascii=False))
        temporary.replace(self.path)

    def log(self, user_id: str, kind: str, now: datetime) -> None:
        """合図を受けた時刻と、選んだ話の種類。use と違い、1 回ごとに残す。"""
        self.users[f"log:{user_id}"] = [*self.users.get(f"log:{user_id}", []), [now.isoformat(), kind]][-LOG_LIMIT:]
        self.save()

    def kinds(self, user_id: str) -> list[tuple[datetime, str]]:
        return [(datetime.fromisoformat(at), kind) for at, kind in self.users.get(f"log:{user_id}", [])]

    def due(self, user_id: str, name: str, interval: timedelta, now: datetime) -> bool:
        used = self.used_at(user_id).get(name)
        return used is None or now - datetime.fromisoformat(used) >= interval

    def least_recent(self, user_id: str, prefix: str, names: list[str]) -> str:
        """names のうち、最も長く選んでいない 3 分の 1 から、1 つを乱数で選ぶ。"""
        order = list(self.used_at(user_id))
        ranked = sorted(names, key=lambda name: order.index(prefix + name) if prefix + name in order else -1)
        return random.choice(ranked[:max(len(ranked) // 3, 1)])


async def day_facts(now: datetime) -> str:
    # Wikimedia の On this day の API（feed/v1/wikipedia/ja/onthisday）は、日本語の Wikipedia では空を返すので、日付の記事の節を読む。
    # 本文をテキストで返す prop=extracts は、1 月 1 日の記事でこの節を落とすので、HTML を取得してタグを除く。
    response = await get(WIKIPEDIA_API, action="parse", page=f"{now.month}月{now.day}日", prop="text", disableeditsection="1", format="json", formatversion="2")
    section = re.search(r'<h2 id="記念日・年中行事".*?</h2>(.*?)(?=<h2|\Z)', response.json()["parse"]["text"], re.S).group(1)
    days = [re.sub(r"<style.*?</style>|<sup.*?</sup>|<[^>]+>", "", day, flags=re.S) for day in section.split("</dl>")]
    # 名前だけの記念日を渡すと、LLM が由来を自分の知識で足す。
    return "\n".join(re.sub(r"\s*\n\s*", ": ", html.unescape(day).strip()) for day in days if "\n" in day.strip())


async def weather_facts(now: datetime) -> str:
    # 気象庁のホームページが全国の天気予報の表示に使う JSON。利用者の場所はバックエンドに設定せず、都市の一覧を渡して、会話と記憶から
    # LLM に選ばせる。文書化された Web API ではないので、内容が変わったら、呼び出し元が別の話題に切り替える。
    response = await get("https://www.jma.go.jp/bosai/forecast/data/forecast/010000.json")
    today, tomorrow = now.date(), now.date() + timedelta(days=1)
    lines = []
    for city in response.json():
        weather, _, temperature = city["srf"]["timeSeries"]
        parts = [
            f"{'今日' if day == today else '明日'}は{text.replace('　', '')}"
            for at, text in zip(weather["timeDefines"], weather["areas"]["weathers"])
            if (day := datetime.fromisoformat(at).date()) in (today, tomorrow)
        ]
        # 0 時の値が最低気温、9 時の値が最高気温。今日の最低気温の欄には、最高気温と同じ値が入るので使わない。
        for at, value in zip(temperature["timeDefines"], temperature["areas"]["temps"]):
            time = datetime.fromisoformat(at)
            if time.date() == tomorrow or (time.date() == today and time.hour == 9):
                parts.append(f"{'今日' if time.date() == today else '明日'}の{'最高' if time.hour == 9 else '最低'}気温{value}度")
        lines.append(f"{city['name']}: {'、'.join(parts)}")
    return "\n".join(lines)


async def headlines(genre: str) -> str:
    response = await get(f"https://news.yahoo.co.jp/rss/topics/{genre}.xml")
    items = ElementTree.fromstring(response.content).iter("item")
    return "\n".join(f"- {title}" for item in items if not GRIM.search(title := item.findtext("title")))


async def news_summaries(genre: str) -> str:
    now = datetime.now(JST)
    response = await get(f"https://news.web.nhk/n-data/conf/na/rss/{genre}.xml")
    lines = []
    for item in ElementTree.fromstring(response.content).iter("item"):
        at = parsedate_to_datetime(item.findtext("pubDate")).astimezone(JST)
        text = f"{item.findtext('title')}: {' '.join((item.findtext('description') or '').split())}"
        if now - at < timedelta(days=NEWS_DAYS) and not GRIM.search(text):
            lines.append(f"- {at.month}月{at.day}日 {text}")
    return "\n".join(lines)


# 「今月中旬に始める予定」「12 月 23 日に開く予定」の、予定の時期。来年の日、期間（「10 日間」）、回数（「1 日 3 回」）、「25 日、来月に始める予定と
# 発表した」の発表の日は、過ぎた予定ではない。月を書かずに読点をまたぐ「25 日、…予定」は、発表の日と区別できないので、見つけない。
# 「販売開始予定は 12 月中旬」「12 月 23 日にオープンする。」も、同じである。
PLANNED = re.compile(r"(?P<plan>予定(?:日|時期)?(?:は|が|、|:)[^。、\d]{0,12})?(?P<when>(?<![\d来翌去昨]年)(?<![来翌]年の)(?<![月\d])(?P<of>今月|(?P<month>\d{1,2})月)?(?:(?P<day>\d{1,2})日(?!間|あたり|当たり|\d)|(?P<part>[上中下]旬|半ば|末)))"
                     # 「12 月 21 日に始まった募集は、年内に終わる見込み」の 21 日は、予定の日ではない。「12 月 21 日に新しく
                     # できた店で開く予定」も同じ並びなので、見落とす。
                     # 「12 月 24 日の地震の影響で、開業は 1 月以降になる見通し」のように、あとに別の時期があるときも、予定の日ではない。
                     r"(?!付|時点|現在|(?:に|から)[^。、\d]{0,15}[りしえきち]、|から[^。、\d]{0,8}中|の[^。、]{0,10}(?:影響|結果|被害|ため)|[^。]{0,40}?(?:\d(?:月|日)|来[年月春夏秋冬週]|翌[年月]|年明け|年内|年末|年度|近く|今後|将来)[^。]{0,40}(?:予定|見通し|見込み))"
                     r"(?!(?:に|から|まで|までに|で)(?:(?![去昨]年|先月|前に|予定)[^。、\d]){0,20}?(?:[っいきえぎけげしじせてねびべみめりれ]た|[んい]だ)(?![めらい])|から[^。、]{0,8}続[くい])"
                     r"(?(plan)|(?=(?:(?!来年|来月|翌年|翌月|来春|年度|\d日|(?<!未)発表|会見|明らか)(?(of)[^。]|[^。、])){0,60}(?:予定|見通し|見込み)"
                     r"|(?(of)(?:ごろ|頃)?(?:に|から)(?:(?!来年|来月|翌年|翌月|来春|年度|\d日|(?<!未)発表|会見|明らか)[^。]){0,40}(?:する|開く|始まる|始める|行う|われる|かれる)(?:。|\Z)|(?!))))")


def past_plans(line: str, now: datetime) -> str:
    """ニュースの 1 行に、書いてある予定の時期がもう過ぎていれば、そのことを添える。添えないと、12 月 24 日に「今月中旬に始まる予定」と話す
    （2026-12-26 のレビューで 118 件中 2 件）。全部のニュースに「過ぎた予定は…」と指示すると、選ぶのに考える回が増え、話し始めが遅れる。

    「〜する予定だった」と話すように添えることはしない。「22 日に決定した予算案は、国会に提出される予定」のように、過ぎたのが予定の日ではない
    ニュースも、終わった予定のように話す（同じく 10 件中 6 件）。どちらなのかを Claude に決めさせても、20 件中 8 件で取り違えた。"""
    date, _, text = line.partition(": ")
    notes = ""
    for plan in PLANNED.finditer(text.replace(f"{now.year}年", "")):
        month = int(plan["month"] or now.month)
        end = int(plan["day"]) if plan["day"] else {"上旬": 10, "中旬": 20, "半ば": 20, "下旬": 31, "末": 31}[plan["part"]]
        # 12 月に見る「1 月 10 日」は、来年のことである。
        if 0 < now.month - month < 6 or month == now.month and end < now.day:
            try:
                passed = f"{(now.date() - now.date().replace(month=month, day=end)).days} 日前に" if plan["day"] else "もう"
            except ValueError:  # 「11 月 31 日」のような誤記で、ほかのニュースまで失わない
                continue
            # 添えるだけだと、12 件に 2 件は、本文の「〜する予定」のまま話す（同じ日のレビュー）。
            text = re.sub(rf"({re.escape(plan['when'])}[^。]*?予定)(?:です|だ)?(?=。|\Z)", r"\1だと伝えられていた", text, count=1)
            notes += f"（「{plan['when']}」は、{passed}過ぎた。この予定が済んだのか、これからなのかは書いていないので、どちらにも決めずに、「〜する予定だと伝えられていた」と話す）"
    return date + _ + text + notes


def with_days(summaries: str, now: datetime) -> str:
    """news_summaries の行の日に、「きのう」のような言い方を付ける。LLM に数えさせると、話しながら日を言い直す。取得したまま日付が
    変わることがあるので、渡すときに付ける。"""
    for days in range(NEWS_DAYS + 1):
        at = now - timedelta(days=days)
        date = f"{at.month}月{at.day}日"
        summaries = summaries.replace(f"- {date} ", f"- {describe_day(at, now) if days < 3 else date}: ")
    return "\n".join(past_plans(line, now) for line in summaries.splitlines())


def new_days(facts: str, past: "Past") -> str:
    """前に話した日と、だれでも知っている日を除く。残して「選ばない」と指示すると、話し始めてから気づき、「別の日を選ぶね」と話す。"""
    def told(line: str) -> bool:
        # 「終い天神・納め天神」を「終い天神、納め天神」と話すので、名前を分けて探す。
        names = re.split("[・/]", re.match(r"[^（(:]+", line).group().strip())
        return any(len(name) > 2 and name in text for name in names for _, text in past.speeches)
    return "\n".join(line for line in facts.splitlines() if not KNOWN_DAYS.match(line) and not told(line))


def new_news(summaries: str, past: "Past") -> str:
    """前に話した出来事を除く。残すと、話し始めてから気づき、「さっき言ったばかりだから外すね」と話す。"""
    speeches = [words for _, text in past.speeches if len(words := set(WORDS.findall(text))) > 2]
    return "\n".join(line for line in summaries.splitlines()
                     if not any(sum(word in line for word in words) >= len(words) * TOLD_SHARE for words in speeches))


def told_words(speech: str) -> set[str]:
    """前に調べて話した物事を表す語。調べる前の一言（TALK_OPENINGS）の、「〇〇の話」「〇〇のこと」の〇〇から作る。"""
    opening = speech.removeprefix("おかえり。").split("。")[0]
    thing = TALK_THING.match(opening)
    name = thing.group(1) if thing else ""
    words = set(WORDS.findall(opening))
    if not WORDS.search(name):
        # 「ゆず湯」「うどん」のような名前は、一部で比べる。短くしすぎると、別の物に一致する。
        size = 2 if len(name) <= 3 else 3
        words |= {name[at:at + size] for at in range(len(name) - size + 1)}
    return words - COMMON_WORDS


def new_talks(past: "Past") -> list[str]:
    """前に調べて話した物事を除く。「すでに取り上げた物事は選ばない」と指示しても、会話の材料が少ないと、同じ物の話を 5 日間に 3〜4 回する。"""
    told = {word for kind, text in past.speeches if kind == "proactive_talk" for word in told_words(text)}
    # 物の名前が、あなたの返事にだけ出ることもある。
    return [talk for talk in past.talks if not any(word in talk.split(": ", 1)[1] for word in told)]


def some_lines(text: str, limit: int) -> str:
    """乱数で並べ替えた行を、limit 文字まで。"""
    lines = text.split("\n")
    random.shuffle(lines)
    chosen = ""
    for line in lines:
        if not chosen or len(chosen) + len(line) < limit:
            chosen += f"{line}\n"
    return chosen.strip()


async def article(title: str) -> str:
    """記事の冒頭と、本文から乱数で選んだ一続きの段落。いつも冒頭だけを渡すと、同じ事実ばかりを話す。"""
    response = await get(WIKIPEDIA_API, action="query", prop="extracts", explaintext="1", redirects="1", titles=title, format="json", formatversion="2")
    paragraphs = [line for line in response.json()["query"]["pages"][0]["extract"].split("\n") if len(line) > 40]
    # スマートフォンの記事から、自撮り中の死亡事故を話した（2026-12-25 の再生）。
    paragraphs[1:] = [line for line in paragraphs[1:] if not GRIM.search(line) and not UNREADABLE.search(line)]
    start = random.randrange(1, max(len(paragraphs), 2))
    return f"「{title}」\n" + "\n".join([paragraphs[0][:200], *paragraphs[start:]])[:ARTICLE_MAX_CHARS]


async def get(url: str, **params: str) -> httpx.Response:
    async with httpx.AsyncClient(timeout=5, headers={"User-Agent": USER_AGENT}) as client:
        response = await client.get(url, params=params)
    response.raise_for_status()
    return response


class Stock:
    """外部のサービスから取得した材料。合図が来る前に取得しておき、話し始めを遅らせない。"""

    def __init__(self, state: State) -> None:
        self.state = state
        # デプロイのたびに Wikipedia の記事を取得し直すと、Wikimedia が 429 で断り、30 分の間、行動の話ができなくなる（2026-12-25）。
        self.path = state.path.with_name("stock.json")
        try:
            self.texts: dict[str, str] = json.loads(self.path.read_text())
        except (OSError, ValueError):
            self.texts = {}

    def save(self) -> None:
        temporary = self.path.with_suffix(".tmp")
        temporary.write_text(json.dumps({k: v for k, v in self.texts.items() if k.startswith(("article:", "day:"))}, ensure_ascii=False))
        temporary.replace(self.path)

    async def fetch(self, key: str, source) -> str:
        try:
            self.texts[key] = await source
        except Exception as e:
            # 外部のサービスの障害や内容の変更で、自発的な発話を失敗させない。呼び出し元は、材料が無ければ別の話題を選ぶ。
            logger.warning("proactive: %s の材料を取得できない: %r", key.split(":")[0], e)
            self.texts.pop(key, None)
        self.save()
        return self.texts.get(key, "")

    async def day(self, now: datetime) -> str:
        key = f"day:{now.date()}"
        return self.texts.get(key) or await self.fetch(key, day_facts(now))

    async def weather(self, now: datetime) -> str:
        # 文に「今日」「明日」が入っているので、日付が変わったら使わない。
        key = f"weather:{now.date()}"
        return self.texts.get(key) or await self.fetch(key, weather_facts(now))

    async def news(self, genre: str) -> str:
        return self.texts.get(f"news:{genre}") or await self.fetch(f"news:{genre}", headlines(genre))

    async def summaries(self, genre: str) -> str:
        return self.texts.get(f"summaries:{genre}") or await self.fetch(f"summaries:{genre}", news_summaries(genre))

    async def article(self, activity: str) -> str:
        key = f"article:{activity}"
        text = self.texts.get(key) or await self.fill_article(activity)
        # 1 回話したら、次は別の記事か、同じ記事の別の段落を渡す。
        self.texts.pop(key, None)
        self.refill = asyncio.create_task(self.fill_article(activity))
        return text

    async def fill_article(self, activity: str) -> str:
        title = self.state.least_recent("", "article:", ACTIVITY_ARTICLES[activity])
        self.state.use("", f"article:{title}", datetime.now(JST))
        return await self.fetch(f"article:{activity}", article(title))

    async def refresh(self) -> None:
        now = datetime.now(JST)
        for key in [key for key in self.texts if key.startswith(("day:", "weather:")) and not key.endswith(str(now.date()))]:
            del self.texts[key]
        await self.day(now)
        await self.fetch(f"weather:{now.date()}", weather_facts(now))
        for genre in filter(None, NEWS_HEADLINES):
            await self.fetch(f"news:{genre}", headlines(genre))
        for genre in NEWS_SUMMARIES:
            await self.fetch(f"summaries:{genre}", news_summaries(genre))
        for activity in ACTIVITY_ARTICLES:
            if f"article:{activity}" not in self.texts:
                # 続けて要求すると、Wikimedia が 429 で断る。
                await asyncio.sleep(3)
                await self.fill_article(activity)

    async def keep(self) -> None:
        while True:
            await self.refresh()
            await asyncio.sleep(STOCK_INTERVAL_SEC)


def held_back(wishes: dict, past: Past, now: datetime) -> bool:
    """利用者の頼みか、Claude の利用上限で、いまは話さないか。"""
    if wishes.get("limited"):
        logger.info("proactive: Claude の利用上限に達しているので話さない")
        return True
    interval = timedelta(minutes=wishes.get("interval_minutes", 0))
    if not wishes.get("quiet") and not (past.spoke_at and now - past.spoke_at < interval):
        return False
    logger.info("proactive: 利用者の頼みで話さない（%s）", "静かにする" if wishes.get("quiet") else "回数")
    return True


class Proactive:
    def __init__(self, db_path: str, reminders, wishes) -> None:
        self.db_path = db_path
        self.wishes = wishes  # 自分から話すことへの利用者の頼みを返す関数
        self.reminders = reminders  # 今日と明日に来るリマインダーを、1 つの文にして返す関数
        self.state = State(Path(db_path).with_name("proactive.json"))
        self.stock = Stock(self.state)

    def in_turn(self, user_id: str, prefix: str, options: list[str], now: datetime) -> str:
        """options から、しばらく選んでいないものを 1 つ選ぶ。"""
        option = self.state.least_recent(user_id, prefix, options)
        self.state.use(user_id, prefix + option, now)
        return option

    async def material(self, name: str, user_id: str, past: Past, activity: str, now: datetime, opening: str, again: bool = False) -> dict[str, str] | None:
        """話題のテンプレートに埋める材料。無ければ None を返し、その話題を選ばない。"""
        if name == "proactive_news":
            genre = random.choice([*NEWS_SUMMARIES, *NEWS_HEADLINES])
            if genre in NEWS_SUMMARIES and (texts := new_news(await self.stock.summaries(genre), past)):
                return {"choice": NEWS_FROM_SUMMARIES.format(genre=NEWS_SUMMARIES[genre], summaries=with_days(some_lines(texts, NEWS_MAX_CHARS), now), start=self.in_turn(user_id, "news_start:", NEWS_STARTS, now))}
            values = {"opening": opening, "example": self.in_turn(user_id, "news:", NEWS_OPENINGS, now)}
            titles = await self.stock.news(genre) if genre in NEWS_HEADLINES and genre else ""
            return {"choice": NEWS_FROM_HEADLINES.format(genre=NEWS_HEADLINES[genre], headlines=titles, **values) if titles else NEWS_FROM_TASTE.format(**values)}
        if name == "summaries":
            texts = new_news(await self.stock.summaries(random.choice(list(NEWS_SUMMARIES))), past)
            return {"facts": with_days(some_lines(texts, NEWS_MAX_CHARS), now)} if texts else None
        if name == "proactive_doing":
            text = await self.stock.article(activity) if activity else ""
            if not text:
                return None
            doing = ACTIVITY_LINES[activity]
            return {"doing": doing, "facts": text, "style": self.in_turn(user_id, "doing:", DOING_STYLES, now), "truth": DOING_SPOKEN.format(doing=doing)}
        if name == "proactive_talk":
            talks = past.talks if again else new_talks(past)
            talks = random.sample(talks, min(len(talks), TALK_SAMPLES))
            return {"talks": "\n".join(f"- {talk}" for talk in talks), "example": self.in_turn(user_id, "talk:", TALK_OPENINGS, now)} if talks else None
        source = {"proactive_day": self.stock.day, "proactive_weather": self.stock.weather, "proactive_reminder": self.reminders}[name]
        text = await source(now)
        if name == "proactive_day":
            text = some_lines(new_days(text, past), DAY_MAX_CHARS)
        # 天気は、近い予定の話とつなげられるように、最近の会話も渡す。
        return {"facts": text, "talks": "\n".join(f"- {talk}" for talk in past.talks[:TALK_SAMPLES])} if text else None

    async def choose(self, names: list[str], user_id: str, past: Past, activity: str, now: datetime, opening: str = "") -> tuple[str, dict[str, str]] | None:
        for name in names:
            if self.state.due(user_id, name, TOPIC_INTERVALS.get(name, timedelta(0)), now):
                values = await self.material(name, user_id, past, activity, now, opening)
                if values:
                    self.state.use(user_id, name, now)
                    return name, values
        return None

    async def speaks(self, user_id: str) -> bool:
        now = datetime.now(JST)
        past = await asyncio.to_thread(Past, self.db_path, user_id, now, [])
        wishes = await self.wishes()
        if held_back(wishes, past, now):
            return False
        # アプリは、この答えのあとで立つ。話題が無いまま合図を受けると、立つだけで何も話さない。
        avoided = self.avoided(wishes, user_id, now)
        for name in TOPIC_INTERVALS:
            if name not in avoided and self.state.due(user_id, name, TOPIC_INTERVALS[name], now) and await self.has_material(name, past, now):
                return True
        logger.info("proactive: 話せる話題が無い")
        return False

    async def has_material(self, name: str, past: Past, now: datetime) -> bool:
        """material と違い、材料を使わない。していた行動は、合図が来るまで分からないので、どれかの記事があれば、あるとみなす。"""
        if name == "proactive_doing":
            return any(key.startswith("article:") for key in self.stock.texts)
        if name == "proactive_talk":
            return bool(past.talks)
        if name == "proactive_day":
            return bool(new_days(await self.stock.day(now), past))
        source = {"proactive_weather": self.stock.weather, "proactive_reminder": self.reminders}.get(name)
        return bool(await source(now)) if source else True

    def avoided(self, wishes: dict, user_id: str, now: datetime) -> set[str]:
        """利用者の頼みで、いまは選ばない話題。"""
        resting = [word for word, hours in wishes.get("less", {}).items() if not all(self.state.due(user_id, name, timedelta(hours=hours), now) for name in AVOIDED_TOPICS[word])]
        return set().union(*(AVOIDED_TOPICS.get(word, ()) for word in [*wishes.get("avoid", []), *resting]))

    @staticmethod
    def owns(prompt: str) -> bool:
        """prompt() が作った文か。どのテンプレートも、最初の行は埋める値の無い固定の文である。"""
        return prompt.startswith(tuple(t.split("\n", 1)[0] for t in (LONG_TEMPLATE, STARTUP_TEMPLATE, *TOPIC_TEMPLATES.values())))

    async def prompt(self, signal: str, arguments: str, user_id: str) -> str:
        """signal は "$proactive" のあとの部分で、短い間隔は空文字、ほかは "_long" か "_startup"。"""
        now = datetime.now(JST)
        past = await asyncio.to_thread(Past, self.db_path, user_id, now, self.state.kinds(user_id))
        welcomed = past.welcomed
        params = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", arguments)}
        wishes = await self.wishes()
        quiet, avoid = wishes.get("quiet"), wishes.get("avoid", [])
        # 開いた直後のあいさつは、利用者がアプリを開いたことへの返事なので、静かにする頼みがあっても、あいさつもいらないと
        # 言われていなければ、1 文だけ返す。
        if held_back(wishes, past, now) if signal != "_startup" else not wishes.get("greeting", True):
            return SILENT
        closing = past.manners() + (AVOID_RULE.format(avoid="、".join(avoid)) if avoid else "")
        avoided = self.avoided(wishes, user_id, now)
        values = {
            "current_time": describe_time(now),
            "elapsed_line": f"利用者が最後に話したのは {describe_time(past.last_user_at)} で、それから{describe_elapsed(now - past.last_user_at)}が経っている。" if past.last_user_at else "",
            "presence_line": presence_line(params.get("present"), params.get("absent"), welcomed),
            "wanted": TALK_WANTED_NEWS if "proactive_doing" in avoided else TALK_WANTED,
            # 調べる前の一言の例。迎えないときにも「おかえり」の入った例を見せると、それをまねて迎える。
            "opening": "おかえり。" if params.get("present", ARRIVED_WITHIN_SECONDS) < ARRIVED_WITHIN_SECONDS and not welcomed else "",
        }
        if signal == "_long":
            words = [*avoid, *(["なぞなぞ"] if "クイズ" in avoid else [])]
            plea = self.in_turn(user_id, "plea:", [p for p in PLEAS if not any(word in p for word in words)], now)
            self.state.log(user_id, "proactive_long", now)
            logger.info("proactive のプロンプト: proactive_long")
            return LONG_TEMPLATE.format(**values, unreplied=past.unreplied + 1, plea=plea) + own_facts() + past.rule("proactive_long") + closing
        if signal == "_startup":
            topics = [] if quiet else [name for name in ("proactive_reminder", "proactive_weather", "proactive_day", "summaries") if name not in avoided]
            chosen = await self.choose(topics, user_id, past, "", now)
            self.state.log(user_id, chosen[0] if chosen else "proactive_startup", now)
            logger.info("proactive のプロンプト: proactive_startup（%s）", chosen[0] if chosen else "あいさつだけ")
            extra = STARTUP_EXTRAS[chosen[0]].format(**chosen[1]) if chosen else STARTUP_ONLY_GREETING
            return STARTUP_TEMPLATE.format(**values, greeting=greeting_line(past.last_user_at, now), extra=extra) + own_facts() + past.rule(chosen[0] if chosen else "proactive_startup") + "\n" + self.in_turn(user_id, "ending:", ENDINGS, now) + closing
        # 直前と同じ話題は、ほかの話題の材料がどれも無いときだけ選ぶ。
        last = next((name for name in reversed(self.state.used_at(user_id)) if name in TOPIC_INTERVALS), None)
        names = [name for name in TOPIC_INTERVALS if name not in avoided]
        random.shuffle(names)
        names.sort(key=lambda name: name == last)
        chosen = await self.choose(names, user_id, past, activity_of(arguments), now, values["opening"])
        if not chosen:
            # 立っているだけの合図で、していた行動の話ができず、ほかの話題も空ける時間の途中の場合。何の日は、同じ日を 2 回話さない。それも
            # 無ければ、前に話した物事の、別の事実を話す。
            for name in ("proactive_day", "proactive_talk"):
                if name not in avoided and (facts := await self.material(name, user_id, past, "", now, values["opening"], again=True)):
                    chosen = name, facts
                    self.state.use(user_id, name, now)
                    break
        if not chosen:
            logger.info("proactive: 話せる話題が無いので話さない")
            return SILENT
        name, material = chosen
        self.state.log(user_id, name, now)
        # 割合を実機で確認するため、選んだプロンプトの名前だけを出す。会話の文は出さない。
        logger.info("proactive のプロンプト: %s", name)
        # していた行動は、それを話すときだけ渡す。何の日と天気にも渡すと、LLM が 2 つをつなげて「スマートフォンを見ていて知った」
        # のような作り話をする（2026-12-23 に 32 件を生成して確認）。
        return TOPIC_TEMPLATES[name].format(**values, **material) + own_facts(material.get("truth", "")) + past.rule(name) + "\n" + self.in_turn(user_id, "ending:", ENDINGS, now) + closing
