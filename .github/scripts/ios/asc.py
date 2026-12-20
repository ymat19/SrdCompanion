"""App Store Connect API を使う CI の処理。asc.sh から呼ぶ。

使い方: asc.py next-build-number | upload <ipa> | wait-distributed <ビルド番号> | upload-count
環境変数: ASC_ISSUER_ID・ASC_KEY_ID・ASC_KEY_P8・BUNDLE_ID。wait-distributed は GITHUB_TOKEN と SHIP_JOB も使う。
"""
import concurrent.futures
import datetime
import hashlib
import json
import os
import plistlib
import sys
import time
import urllib.parse
import zipfile

import jwt
import urllib3

ASC = "https://api.appstoreconnect.apple.com/v1"
# 待っている途中の一時的な通信の失敗（タイムアウト、5xx、429）は、urllib3 の Retry で間を空けてリトライする。
# Retry は既定で GET などの冪等なメソッドだけを読み取りの失敗でリトライし、POST と PATCH を二重に送らない。
# App Store Connect は、期限内の JWT にも一時的に 401 を返すことがある（ビルド 329 の confirm）。JWT は
# 問い合わせのたびに 15 分の期限で作り、リトライは数分で終わるので、同じ JWT のまま 401 もリトライしてよい
# （Apple の上限は 20 分）。
http = urllib3.PoolManager(
    retries=urllib3.Retry(total=5, backoff_factor=2, status_forcelist=(401, 429, 500, 502, 503, 504)),
    timeout=urllib3.Timeout(connect=10, read=60))


# 待ちのループ（upload の受け付け待ちと wait-distributed）では、1 回の一時的な失敗でジョブを止めない。
# urllib3 の Retry を使い切った失敗（MaxRetryError など）と HTTP 5xx は、その回の失敗として数え、連続
# MAX_TRANSIENT 回に達したら失敗にする。4xx など、待っても変わらないエラーは、これまでどおり SystemExit にする。
# 待ち全体の上限（3 分、35 分、45 分）は変えない。
MAX_TRANSIENT = 5


class Transient(Exception):
    pass


def tolerant(fn, streak):
    """fn() を呼ぶ。一時的な失敗なら 1 行をログに出して None を返す。streak は連続した失敗の回数を持つ 1 要素の list。"""
    try:
        result = fn()
    except (Transient, urllib3.exceptions.HTTPError) as e:
        streak[0] += 1
        print(f"一時的なエラー（連続 {streak[0]}/{MAX_TRANSIENT}）: {type(e).__name__}: {str(e)[:200]}", flush=True)
        if streak[0] >= MAX_TRANSIENT:
            raise SystemExit(f"一時的なエラーが連続 {streak[0]} 回続いた")
        return None
    streak[0] = 0
    return result


def token():
    now = int(time.time())
    t = jwt.encode(
        {"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 900, "aud": "appstoreconnect-v1"},
        os.environ["ASC_KEY_P8"], algorithm="ES256",
        headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"})
    print(f"::add-mask::{t}", flush=True)
    return t


def call(method, path, body=None, **params):
    url = f"{ASC}/{path}" + (f"?{urllib.parse.urlencode(params)}" if params else "")
    data = json.dumps(body).encode() if body is not None else None
    r = http.request(method, url, body=data, headers={
        "Authorization": f"Bearer {token()}", "Content-Type": "application/json"})
    if r.status >= 500:
        raise Transient(f"{method} {path}: HTTP {r.status}")
    if r.status >= 400:
        raise SystemExit(f"{method} {path}: HTTP {r.status} {r.data.decode(errors='replace')}")
    return json.loads(r.data) if r.data else {}


def app():
    apps = call("GET", "apps", **{"filter[bundleId]": os.environ["BUNDLE_ID"]})["data"]
    if not apps:
        raise SystemExit(f"bundle id {os.environ['BUNDLE_ID']} のアプリが App Store Connect にない")
    return apps[0]


def github_output(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a") as f:
        f.writelines(f"{k}={v}\n" for k, v in values.items())


# 切り替えたときの最新のビルド番号 317 が run 34 のものだったので、run 35 から 318 に続くよう 283 を足す。
RUN_NUMBER_OFFSET = 283


def next_build_number():
    builds = call("GET", "builds", **{"filter[app]": app()["id"], "sort": "-uploadedDate", "limit": "50",
                                      "fields[builds]": "version"})["data"]
    # 「最新 + 1」は、別のブランチのデプロイと同時に走ると同じ番号を読んで重なるので、run ごとに一意な
    # run の番号に RUN_NUMBER_OFFSET を足す。workflow を再作成して run の番号が戻っても下がらないよう、
    # 最新 + 1 を下限にする。
    latest = max((int(b["attributes"]["version"]) for b in builds), default=0)
    number = max(int(os.environ["GITHUB_RUN_NUMBER"]) + RUN_NUMBER_OFFSET, latest + 1)
    print(f"ビルド番号 {number}")
    github_output(build_number=number)


def upload(ipa):
    blob = open(ipa, "rb").read()
    with zipfile.ZipFile(ipa) as z:
        name = next(n for n in z.namelist() if n.startswith("Payload/") and n.endswith(".app/Info.plist"))
        info = plistlib.loads(z.read(name))
    upload = call("POST", "buildUploads", {"data": {
        "type": "buildUploads",
        "attributes": {"cfBundleShortVersionString": info["CFBundleShortVersionString"],
                       "cfBundleVersion": info["CFBundleVersion"], "platform": "IOS"},
        "relationships": {"app": {"data": {"type": "apps", "id": app()["id"]}}}}})["data"]
    reservation = call("POST", "buildUploadFiles", {"data": {
        "type": "buildUploadFiles",
        "attributes": {"fileName": os.path.basename(ipa), "fileSize": len(blob),
                       "uti": "com.apple.ipa", "assetType": "ASSET"},
        "relationships": {"buildUpload": {"data": {"type": "buildUploads", "id": upload["id"]}}}}})["data"]

    def put(op):
        part = blob[op["offset"]:op["offset"] + op["length"]]
        headers = {h["name"]: h["value"] for h in op.get("requestHeaders") or []}
        r = http.request(op["method"], op["url"], body=part, headers=headers, timeout=urllib3.Timeout(connect=10, read=300))
        if r.status >= 400:
            raise SystemExit(f"{op['method']} の部分アップロード: HTTP {r.status}")

    with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
        list(pool.map(put, reservation["attributes"]["uploadOperations"]))
    call("PATCH", f"buildUploadFiles/{reservation['id']}", {"data": {
        "type": "buildUploadFiles", "id": reservation["id"],
        "attributes": {"uploaded": True,
                       "sourceFileChecksums": {"file": {"hash": hashlib.md5(blob).hexdigest(), "algorithm": "MD5"}}}}})
    # 受け付けられたか（AWAITING_UPLOAD を抜けたか）までを見る。内部テスターが使える状態になったかは wait-distributed が確認する。
    deadline = time.time() + 180
    streak = [0]
    while True:
        got = tolerant(lambda: call("GET", f"buildUploads/{upload['id']}"), streak)
        if got is None:
            if time.time() > deadline:
                raise SystemExit("build upload が 3 分たっても受け付けられない")
            time.sleep(3)
            continue
        state = got["data"]["attributes"].get("state") or {}
        print(f"{info['CFBundleShortVersionString']} ({info['CFBundleVersion']}): {json.dumps(state, ensure_ascii=False)}", flush=True)
        if state.get("state") == "FAILED":
            raise SystemExit(
                "build upload が FAILED（理由は上の state の errors）。ビルド番号が、同じバージョンで前に送った番号以下と"
                "言われているなら、同時に走った別のデプロイが後の番号を先に送っている。再実行すれば新しい番号で通る")
        if state.get("state") in ("PROCESSING", "COMPLETE"):
            return
        if time.time() > deadline:
            raise SystemExit("build upload が 3 分たっても受け付けられない")
        time.sleep(3)


def job_conclusion(name):
    url = f"https://api.github.com/repos/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{os.environ['GITHUB_RUN_ID']}/jobs"
    r = http.request("GET", url, headers={"Authorization": f"Bearer {os.environ['GITHUB_TOKEN']}", "Accept": "application/vnd.github+json"})
    if r.status >= 500:
        raise Transient(f"GET {url}: HTTP {r.status}")
    if r.status >= 400:
        raise SystemExit(f"GET {url}: HTTP {r.status}")
    jobs = json.loads(r.data)["jobs"]
    return next((j["conclusion"] for j in jobs if j["name"] == name), None)


def wait_distributed(number):
    a = app()
    groups = call("GET", f"apps/{a['id']}/betaGroups")["data"]
    start = time.time()
    valid_at = state = internal = included = uploaded = reason = None
    streak = [0]
    while True:
        def poll():
            # アップロードするジョブが失敗したら、アップロードされないビルドを待ち続けない。
            if job_conclusion(os.environ["SHIP_JOB"]) in ("failure", "cancelled", "timed_out"):
                raise SystemExit(f"{os.environ['SHIP_JOB']} ジョブが失敗した")
            data = call("GET", "builds", **{"filter[app]": a["id"], "filter[version]": number, "include": "buildBetaDetail"})
            if not data["data"]:
                return None, None, None, None
            build = data["data"][0]
            attrs = build["attributes"]
            detail = next((i for i in data.get("included", []) if i["type"] == "buildBetaDetails"), None)
            included = detail["attributes"].get("internalBuildState") if detail else None
            # 成否は include=buildBetaDetail の included ではなく、builds/{id}/buildBetaDetail で判定する。included は
            # 遅れて埋まり、ビルド 471 では、このエンドポイントが IN_BETA_TESTING を返したときも空だった（Item 60）。
            # included は、2 つの照会の差を確認するためにログにだけ出す。
            internal = call("GET", f"builds/{build['id']}/buildBetaDetail")["data"]["attributes"].get("internalBuildState")
            return attrs.get("processingState"), attrs.get("uploadedDate"), internal, included

        polled = tolerant(poll, streak)
        if polled is None:
            if valid_at is None and time.time() - start >= 35 * 60:
                reason = "開始から 35 分たっても VALID にならない"
                break
            if valid_at is not None and time.time() - valid_at >= 45 * 60:
                reason = "VALID から 45 分たっても IN_BETA_TESTING にならない"
                break
            time.sleep(10)
            continue
        if polled[0] is not None:
            state, uploaded, internal, included = polled
        print(f"{time.strftime('%H:%M:%S', time.gmtime())} processing={state} internal={internal}（buildBetaDetail）"
              f" included={included}（include=buildBetaDetail）", flush=True)
        if state == "VALID" and valid_at is None:
            valid_at = time.time()
        if internal == "IN_BETA_TESTING":
            break
        # IN_EXPORT_COMPLIANCE_REVIEW は、Apple の審査が終われば進む可能性があるので、即時の失敗にせず上限まで待つ。
        if state in ("INVALID", "FAILED") or internal in ("PROCESSING_EXCEPTION", "MISSING_EXPORT_COMPLIANCE", "EXPIRED"):
            reason = "回復しない状態になった"
            break
        if valid_at is None and time.time() - start >= 35 * 60:
            reason = "開始から 35 分たっても VALID にならない"
            break
        if valid_at is not None and time.time() - valid_at >= 45 * 60:
            reason = "VALID から 45 分たっても IN_BETA_TESTING にならない"
            break
        time.sleep(10)
    rows = [("ビルド番号", number), ("アップロード", uploaded), ("処理状態", state), ("内部テストの状態", internal),
            ("確認できた時刻（UTC）", time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))]
    rows += [(f"内部グループ「{g['attributes']['name']}」", f"すべてのビルドを自動で受け取る: {g['attributes'].get('hasAccessToAllBuilds')}")
             for g in groups if g["attributes"].get("isInternalGroup")]
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as f:
        f.write("## TestFlight\n\n| 項目 | 値 |\n|---|---|\n")
        f.writelines(f"| {k} | {v} |\n" for k, v in rows)
    if internal != "IN_BETA_TESTING":
        raise SystemExit(f"内部テスターが使える状態になっていない。{reason}（processing={state} internal={internal}）")


def upload_count():
    # Apple はアップロード数の上限を公開していない。エラーの原文「Please wait 1 day and try again.」に合わせて、
    # 直近 1 日の数を出すだけにする。上限の数え方（ビルドかアップロードか、アプリかアカウントか）が分からないので、
    # 2 つの一覧を合計せずに並べる（Item 73）。
    now = datetime.datetime.now(datetime.timezone.utc)
    since = now - datetime.timedelta(days=1)
    recent = lambda value: value is not None and datetime.datetime.fromisoformat(value) > since
    # filter[app] を付けず、アカウントのすべてのアプリのビルドを数える（ITMS-90383 はアカウント単位）。
    builds = call("GET", "builds", **{"sort": "-uploadedDate", "fields[builds]": "uploadedDate,processingState",
                                      "limit": "200"})["data"]
    builds_recent = [b for b in builds if recent(b["attributes"].get("uploadedDate"))]
    uploads = call("GET", f"apps/{app()['id']}/buildUploads", **{"filter[state]": "FAILED",
                                                                "fields[buildUploads]": "createdDate,state",
                                                                "limit": "200"})["data"]
    failed_recent = [u for u in uploads if recent(u["attributes"].get("createdDate"))]
    print(f"builds: 取得 {len(builds)} 件、直近 1 日 {len(builds_recent)} 件。"
          f"buildUploads（FAILED）: 取得 {len(uploads)} 件、直近 1 日 {len(failed_recent)} 件", flush=True)

    def total(recent_items, items):
        # 1 回の取得の上限（limit の最大）が 200 なので、200 件がすべて直近 1 日なら、それ以上ある。
        return f"{len(recent_items)} 以上" if len(items) == 200 and len(recent_items) == 200 else len(recent_items)

    states = {}
    for b in builds_recent:
        states[b["attributes"].get("processingState")] = states.get(b["attributes"].get("processingState"), 0) + 1
    oldest = min((b["attributes"]["uploadedDate"] for b in builds_recent),
                 key=datetime.datetime.fromisoformat, default=None)
    rows = [("アカウントのビルド（直近 1 日）", total(builds_recent, builds)),
            ("そのうち processingState ごと", "、".join(f"{k}: {v}" for k, v in sorted(states.items(), key=str)) or "なし"),
            ("このアプリで受け付けられなかったアップロード（直近 1 日）", total(failed_recent, uploads)),
            ("最も古いビルドが 1 日を過ぎる時刻（UTC）",
             (datetime.datetime.fromisoformat(oldest) + datetime.timedelta(days=1)).astimezone(datetime.timezone.utc)
             .strftime("%Y-%m-%dT%H:%M:%SZ") if oldest else "なし"),
            ("確認した時刻（UTC）", now.strftime("%Y-%m-%dT%H:%M:%SZ"))]
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as f:
        f.write("## App Store Connect のアップロード数（直近 1 日。Apple の上限の残りではない）\n\n| 項目 | 値 |\n|---|---|\n")
        f.writelines(f"| {k} | {v} |\n" for k, v in rows)


commands = {"next-build-number": next_build_number, "upload": upload, "wait-distributed": wait_distributed,
            "upload-count": upload_count}
if len(sys.argv) < 2 or sys.argv[1] not in commands:
    raise SystemExit(f"使い方: asc.py {' | '.join(commands)} [引数]")
commands[sys.argv[1]](*sys.argv[2:])
