"""検索の文にある地点の、気象庁の観測値と予報を読む。検索サイトの天気欄と同じく、検索の結果に添える。

検索で見つかるページだけでは、今日の最高気温のような値が、短い時間では読めないことがある。SearXNG の天気のエンジンが使う
Open-Meteo は、数値モデルの値を返し、8 都市の実測と比べて最高は 2.4 度、最低は 4.2 度までずれた（2026-12-26 の計測）。
"""
import asyncio
import re
from datetime import datetime, timedelta, timezone
from typing import NamedTuple

import httpx

BASE = "https://www.jma.go.jp/bosai/"
JST = timezone(timedelta(hours=9))
WEATHER = re.compile(r"天気|気温|気象|予報|何度|雨|雪|寒|暑|weather|temperature", re.I)
# weatherCodes の先頭の桁。週間予報には、天気の文が無い。
SKY = {"1": "晴れ", "2": "くもり", "3": "雨", "4": "雪"}
# 予報が、隣の区域のファイルに入っている区域（十勝と奄美）。
OFFICES = {"014030": "014100", "460040": "460100"}
# 府県予報区の名前が、都道府県の名前と違う県。
PREFECTURES = {"鹿児島県": "460100", "沖縄県": "471000"}
MAX_PLACES = 6
# 地点の名前の前後に続いてよい語。ほかの漢字が続く名前は、別の土地（高田馬場など）なので使わない。
BEFORE = re.compile(r"(?<![一-龥々])|(?<=[都道府県市郡区日今朝夜])")
AFTER = re.compile(r"(?![一-龥々])|今|明|昨|来週|週|現在|本日|当日|午前|午後|朝|昼|夜|夕|天気|天候|気温|気象|予報|最高|最低|平均|降水|降雪|積雪|"
                   r"大雪|大雨|雨|雪|台風|寒|暑|地方|周辺|付近|市内|市街|都心|駅|空港|港|城|温泉")
# 1 文字の地点（津、呉など）は、ほかの語の一部に当たるので、1 語のときだけ使う。
ALONE = re.compile(r"(?<!\S).(?=の|\s|$)")


class Place(NamedTuple):
    name: str  # 市町村か都道府県か地点の名前
    prefecture: str  # 都道府県の番号
    station: str  # アメダスの番号
    station_name: str
    office: str  # 予報の府県のコード
    area: str  # 予報の区域のコード
    substitute: bool = False  # 気温の値が、同じ予報の区域にある別の市町村の値か

    @property
    def label(self) -> str:
        """同じ名前の土地と区別できる、県の名前を付けた名前。"""
        return self.name if self.name == prefectures[self.prefecture] else prefectures[self.prefecture] + self.name


# 名前 → 同じ名前の土地。別の県に、同じ名前の町村や、「市」「町」「区」を省くと同じになる市町村がある。
places: dict[str, list[Place]] = {}
# 横浜、福島のように、同じ名前の土地があっても、県の名前が無ければその地点とみなす名前。
defaults: dict[str, Place] = {}
prefectures: dict[str, str] = {}  # 都道府県の番号 → 名前


async def load(client: httpx.AsyncClient, path: str):
    response = await client.get(BASE + path)
    response.raise_for_status()
    return response


async def load_places(client: httpx.AsyncClient) -> None:
    stations, offices, areas = [r.json() for r in await asyncio.gather(
        load(client, "amedas/const/amedastable.json"), load(client, "forecast/const/forecast_area.json"),
        load(client, "common/const/area.json"))]
    points: dict[str, list[Place]] = {}  # 予報の区域 → 気温の予報がある地点
    homes: dict[str, str] = {}  # 地点 → その地点がある市町村の番号
    for office, items in offices.items():
        for item in items:
            homes.update({code: item["class20"][:5] for code in item["amedas"][:1]})
            points[item["class10"]] = [Place(stations[code]["kjName"], item["class20"][:2], code, stations[code]["kjName"], OFFICES.get(office, office), item["class10"])
                                       for code in item["amedas"] if code in stations]
    found: dict[str, dict[tuple, Place]] = {}

    def add(name: str, place: Place) -> None:
        found.setdefault(name, {})[place.prefecture, place.area] = place

    towns: dict[str, set[str]] = {}
    for code, town in areas["class20s"].items():
        # 「神戸市北区」「横浜市北部」「佐世保市（宇久地域）」のように、市町村を分けた区域がある。
        name = re.match(r".+?市(?=.*区$)|.+[市町村区]$|.+?[市町村]", town["name"])[0]
        towns.setdefault(name, set()).add(code[:2])
        near = points[areas["class15s"][town["parent"]]["parent"]]
        place = next((p for p in near if p.station_name == name[:-1]), near[0])
        place = place._replace(prefecture=code[:2], name=name, substitute=place.station_name != name[:-1] and homes.get(place.station) != code[:5])
        # 予報の区域が 2 つに分かれた市は、市の名前の地点がある区域にする。
        if place.station_name == name[:-1] or not any(p.prefecture == code[:2] for p in found.get(name, {}).values()):
            found[name] = {k: p for k, p in found.get(name, {}).items() if p.prefecture != code[:2]}
            add(name, place)
    # 町と村は、昭和、平和のように、ふつうの語と同じ名前が多いので、市だけを「市」なしでも引く。草津（滋賀県の市と群馬県の町）や
    # 中野（長野県の市と東京都の区）のように、省くと同じ名前になる土地は、町、村、区も候補に入れる。
    cities = {name[:-1] for name in found if name.endswith("市")} | {p.station_name for near in points.values() for p in near}
    for name in list(found):
        if name[:-1] in cities and name[-1] in "市町村区":
            for place in found[name].values():
                add(name[:-1], place)
    for near in points.values():
        for place in near:
            name = place.station_name
            own = any(town[:-1] == name and place.prefecture in where for town, where in towns.items())
            # 上野（三重県）、古川（宮城県）のように、別の県の市町村の名前と重なる地点は、名前だけでは決められない。
            if own or not any(name in town and where - {place.prefecture} for town, where in towns.items()):
                add(name, place)
                defaults[name] = place
            elif not any(town == f"{name}市" for town in towns):
                found.pop(name, None)
    for code, office in [*((c, o["name"]) for c, o in areas["offices"].items()), *((c, n) for n, c in PREFECTURES.items())]:
        if office[-1] in "都府県":
            prefectures[code[:2]] = office
            inside = [p for near in points.values() for p in near if p.prefecture == code[:2]]
            add(office, next((p for p in inside if p.station_name == office[:-1]), points[areas["offices"][code]["children"][0]][0])._replace(name=office))
    prefectures["01"] = "北海道"
    places.update({name: list(same.values()) for name, same in found.items()})


def fits(query: str, start: int, end: int) -> bool:
    """文のその位置が、別の語の一部ではなく、地点の名前か。"""
    if end - start == 1:
        return bool(ALONE.match(query, start))
    if not BEFORE.match(query, start) or query[start - 1:start] == "市" and query[end - 1] == "区":
        return False
    return query[end - 1] in "都府県市町村区" or bool(AFTER.match(query, end))


def find_places(query: str) -> list[Place]:
    # 長い名前から先に当て、当てた文字は使い終える。「東松山」を松山、「東京都」を京都としない。
    # 全部の名前を 1 つの正規表現にすると、作るのに 5 秒かかり、その間は relay が止まる。
    longest = max(map(len, places))
    names: list[str] = []
    at = 0
    while at < len(query):
        for end in range(min(len(query), at + longest), at, -1):
            name = query[at:end]
            if name in places and fits(query, at, end):
                names.append(name)
                at = end
                break
        else:
            at += 1
    found: dict[str, list[Place]] = {}
    for name in names:
        rest = query.replace(name, "")
        same = [p for p in places[name] if prefectures[p.prefecture] in rest]
        if not same and name in defaults:
            same = [defaults[name]]
        elif not same and not re.search(rf"(?:{'|'.join(prefectures.values())})\s*{name}", query):
            # どの土地のことか、文だけでは決められないときは、県の名前を付けて並べ、Claude が質問に合わせて選ぶ。
            same = [p for p in places[name] if re.sub("[都府県]$", "", prefectures[p.prefecture]) in rest] or places[name]
            same = sorted(same, key=lambda p: not p.name.endswith("市"))
        if same:
            found[name] = same
    # 一覧の区は東京だけなので、「大阪市 北区」の北区を、東京の北区にしない。
    if any(p.prefecture != "13" for same in found.values() for p in same):
        found = {name: same for name, same in found.items() if not name.endswith("区")}
    towns = {p.prefecture for name, same in found.items() if name not in prefectures.values() for p in same}
    chosen: dict[tuple, Place] = {}
    # 名前ごとに 1 件ずつ選んでから、残りの枠に、同じ名前の別の土地を足す。名前の順に全部を選ぶと、後ろの都市の枠が無くなる。
    for name, place in ((name, same[i]) for i in range(MAX_PLACES) for name, same in found.items() if i < len(same)):
        # 「兵庫県 加古川市」の兵庫県は、場所を絞るための語なので、県の代表の地点の値は添えない。
        if name in prefectures.values() and place.prefecture in towns:
            continue
        # 川崎市と大和市のように、天気も気温も同じ値になる土地は、名前を並べて 1 件にする。
        key = place.station, place.area
        if (other := chosen.get(key)) and place.name not in other.name.split("、"):
            place = place._replace(name=f"{other.name}、{place.name}", substitute=other.substitute and place.substitute)
        elif other:
            continue
        chosen[key] = place
    return list(chosen.values())[:MAX_PLACES]


def day(at: datetime) -> str:
    return f"{at.month}月{at.day}日（{'月火水木金土日'[at.weekday()]}）"


def observed(points: dict, station: str) -> str:
    at, latest = max(points.items())
    at = datetime.strptime(at, "%Y%m%d%H%M%S")
    until = f"{at.hour}時{at.minute:02d}分"
    if at.hour == at.minute == 0:
        # 0 時 0 分の最高と最低は、終わった日の値である。
        at, until = at - timedelta(days=1), "24時"
    values = []
    for label, key in (("最高", "maxTemp"), ("最低", "minTemp"), ("いま", "temp")):
        # 2 つ目の値は品質の情報で、0 が正常。
        value, quality = latest.get(key) or (None, None)
        if value is None or quality != 0:
            continue
        # 最高と最低の時刻は UTC で書かれている。
        when = latest.get(f"{key}Time")
        values.append(f"{label} {value}度" + (f"（{(when['hour'] + 9) % 24}時{when['minute']:02d}分）" if when else ""))
    return f"{station}で観測した気温（{day(at)}の0時から{until}まで）: " + "、".join(values)


def pick(areas: list[dict], code: str) -> tuple[dict, str]:
    """区域か地点の値と、別の区域の値で代えたときの、その名前。"""
    for area in areas:
        if area["area"]["code"] == code:
            return area, ""
    return areas[0], f"（{areas[0]['area']['name']}の値）" if len(areas) > 1 or "tempsMax" in areas[0] else ""


def forecast(parts: list[dict], place: Place, today, keys: tuple[str, ...]) -> str:
    days: dict = {}
    # parts は、短期の予報、週間予報の順に並ぶ。後に読む短期の予報で、週間予報の値を上書きする。
    for part in reversed(parts):
        reported = datetime.fromisoformat(part["reportDatetime"]).date()
        rain: dict = {}
        for series in part["timeSeries"]:
            areas = series["areas"]
            if areas[0].keys() & {"temps", "tempsMax"}:
                values, other = pick(areas, place.station)
                if place.station_name not in (place.name, place.name[:-1]):
                    other = f"（{values['area']['name']}の値）"
            else:
                values, other = pick(areas, place.area)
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
    return "\n".join(f"{day(date)}の予報: " + "、".join(filter(None, map(texts.get, keys)))
                     for date, texts in sorted(days.items()) if date >= today and any(map(texts.get, keys)))


async def read_place(client: httpx.AsyncClient, place: Place, latest: datetime) -> str:
    station, office = place.station, place.office
    points, parts = await asyncio.gather(
        load(client, f"amedas/data/point/{station}/{latest:%Y%m%d}_{latest.hour // 3 * 3:02d}.json"),
        load(client, f"forecast/data/forecast/{office}.json"))
    parts = parts.json()
    reported = datetime.fromisoformat(parts[0]["reportDatetime"])
    today = datetime.now(JST).date()
    source = (f"（{parts[0]['publishingOffice']}、{day(reported)}{reported.hour}時発表）\nURL: {BASE}forecast/#area_type=offices&area_code={office}\n"
              f"Published: {latest:%Y-%m-%d}\n")
    seen = observed(points.json(), place.station_name)
    if not place.substitute:
        return f"Title: 気象庁の観測と予報 {place.label}{source}{seen}\n{forecast(parts, place, today, ('sky', 'high', 'low', 'rain'))}"
    # 1 件にまとめると、値に地点の名前を添えても、Claude が、別の土地の気温をその町の気温として話す（2026-12-26 の計測で 6 回中 4 回）。
    return (f"Title: 気象庁の天気の予報 {place.label}{source}{forecast(parts, place, today, ('sky', 'rain'))}\n\n"
            f"Title: 気象庁の気温の観測と予報 {place.station_name}（{place.label}ではなく、同じ予報の区域にある別の土地）{source}{seen}\n"
            f"{forecast(parts, place, today, ('high', 'low'))}")


async def weather(client: httpx.AsyncClient, query: str) -> str:
    """検索の文に天気の語と地点の名前があれば、観測値と予報を、検索の結果 1 件と同じ形で返す。無ければ空文字。"""
    if not WEATHER.search(query):
        return ""
    if not places:
        await load_places(client)
    if not (found := find_places(query)):
        return ""
    latest = datetime.fromisoformat((await load(client, "amedas/data/latest_time.txt")).text.strip())
    return "\n\n".join(await asyncio.gather(*(read_place(client, place, latest) for place in found)))
