"""検索の文にある地点の、気象庁の観測値と予報を読む。検索サイトの天気欄と同じく、検索の結果に添える。

検索で見つかるページだけでは、今日の最高気温のような値が、短い時間では読めないことがある。SearXNG の天気のエンジンが使う
Open-Meteo は、数値モデルの値を返し、8 都市の実測と比べて最高は 2.4 度、最低は 4.2 度までずれた（2026-12-26 の計測）。
"""
import asyncio
import re
from datetime import datetime, timedelta, timezone

import httpx

BASE = "https://www.jma.go.jp/bosai/"
JST = timezone(timedelta(hours=9))
WEATHER = re.compile(r"天気|気温|気象|予報|何度|雨|雪|寒|暑|weather|temperature", re.I)
# weatherCodes の先頭の桁。週間予報には、天気の文が無い。
SKY = {"1": "晴れ", "2": "くもり", "3": "雨", "4": "雪"}
# 予報が、隣の区域のファイルに入っている区域（十勝と奄美）。
OFFICES = {"014030": "014100", "460040": "460100"}
MAX_PLACES = 2
# 地点の名前 → (アメダスの番号, 予報の府県のコード, 予報の区域のコード)
places: dict[str, tuple[str, str, str]] = {}


async def load(client: httpx.AsyncClient, path: str):
    response = await client.get(BASE + path)
    response.raise_for_status()
    return response


async def load_places(client: httpx.AsyncClient) -> None:
    stations, offices = [r.json() for r in await asyncio.gather(
        load(client, "amedas/const/amedastable.json"), load(client, "forecast/const/forecast_area.json"))]
    for office, areas in offices.items():
        for area in areas:
            for code in area["amedas"]:
                if code in stations:
                    places[stations[code]["kjName"]] = (code, OFFICES.get(office, office), area["class10"])


def find_places(query: str) -> list[str]:
    # 長い名前から先に当て、当てた文字は使い終える。「東京都」を京都としない。
    # 1 文字の地点（津、呉、萩）は、ほかの語の一部に当たるので、語の先頭だけで探す。
    names = [name if len(name) > 1 else rf"(?<!\S){name}(?=市|の|\s|$)" for name in sorted(places, key=len, reverse=True)]
    return list(dict.fromkeys(re.findall("|".join(names), query)))[:MAX_PLACES]


def day(at: datetime) -> str:
    return f"{at.month}月{at.day}日（{'月火水木金土日'[at.weekday()]}）"


def observed(points: dict) -> str:
    at, latest = max(points.items())
    at = datetime.strptime(at, "%Y%m%d%H%M%S")
    values = []
    for label, key in (("最高", "maxTemp"), ("最低", "minTemp"), ("いま", "temp")):
        # 2 つ目の値は品質の情報で、0 が正常。
        value, quality = latest.get(key) or (None, None)
        if value is None or quality != 0:
            continue
        # 最高と最低の時刻は UTC で書かれている。
        when = latest.get(f"{key}Time")
        values.append(f"{label} {value}度" + (f"（{(when['hour'] + 9) % 24}時{when['minute']:02d}分）" if when else ""))
    return f"観測した気温（{day(at)}の0時から{at.hour}時{at.minute:02d}分まで）: " + "、".join(values)


def pick(areas: list[dict], code: str) -> tuple[dict, str]:
    """区域か地点の値と、別の区域か地点の値で代えたときの、その名前。"""
    for area in areas:
        if area["area"]["code"] == code:
            return area, ""
    return areas[0], f"（{areas[0]['area']['name']}の値）" if len(areas) > 1 or "tempsMax" in areas[0] else ""


def forecast(parts: list[dict], station: str, area: str, today) -> str:
    days: dict = {}
    # parts は、短期の予報、週間予報の順に並ぶ。後に読む短期の予報で、週間予報の値を上書きする。
    for part in reversed(parts):
        reported = datetime.fromisoformat(part["reportDatetime"]).date()
        rain: dict = {}
        for series in part["timeSeries"]:
            areas = series["areas"]
            values, other = pick(areas, station if areas[0].keys() & {"temps", "tempsMax"} else area)
            for i, at in enumerate(map(datetime.fromisoformat, series["timeDefines"])):
                date = at.date()
                texts = days.setdefault(date, {})
                value = {key: v[i] for key, v in values.items() if isinstance(v, list) and i < len(v) and v[i]}
                if "weathers" in value or "weatherCodes" in value:
                    sky = value.get("weathers") or SKY.get(value["weatherCodes"][:1], "")
                    texts["sky"] = re.sub(r"\s+", "", sky) + other
                high, low = value.get("tempsMax"), value.get("tempsMin")
                # 0 時の値は朝の最低、9 時の値は日中の最高。発表した日の 0 時には、最低でなく最高と同じ値が入る。
                if at.hour == 9:
                    high = value.get("temps")
                elif date != reported:
                    low = low or value.get("temps")
                if high:
                    texts["high"] = f"最高 {high}度{other}"
                if low:
                    texts["low"] = f"最低 {low}度{other}"
                if "pops" in value:
                    rain[date] = max(rain.get(date, 0), int(value["pops"]))
        for date, percent in rain.items():
            days[date]["rain"] = f"降水確率 {percent}%"
    return "\n".join(f"{day(date)}の予報: " + "、".join(filter(None, map(texts.get, ("sky", "high", "low", "rain"))))
                     for date, texts in sorted(days.items()) if date >= today)


async def read_place(client: httpx.AsyncClient, name: str, latest: datetime) -> str:
    station, office, area = places[name]
    points, parts = await asyncio.gather(
        load(client, f"amedas/data/point/{station}/{latest:%Y%m%d}_{latest.hour // 3 * 3:02d}.json"),
        load(client, f"forecast/data/forecast/{office}.json"))
    parts = parts.json()
    reported = datetime.fromisoformat(parts[0]["reportDatetime"])
    lines = forecast(parts, station, area, datetime.now(JST).date())
    return (f"Title: 気象庁の観測と予報 {name}（{parts[0]['publishingOffice']}、{day(reported)}{reported.hour}時発表）\nURL: {BASE}forecast/#area_type=offices&area_code={office}\n"
            f"Published: {latest:%Y-%m-%d}\n{observed(points.json())}\n{lines}")


async def weather(client: httpx.AsyncClient, query: str) -> str:
    """検索の文に天気の語と地点の名前があれば、観測値と予報を、検索の結果 1 件と同じ形で返す。無ければ空文字。"""
    if not WEATHER.search(query):
        return ""
    if not places:
        await load_places(client)
    if not (names := find_places(query)):
        return ""
    latest = datetime.fromisoformat((await load(client, "amedas/data/latest_time.txt")).text.strip())
    return "\n\n".join(await asyncio.gather(*(read_place(client, name, latest) for name in names)))
