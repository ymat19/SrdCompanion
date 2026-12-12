#!/usr/bin/env python3
"""TestFlight への配信の結果を App Store Connect API で確かめてログに出す（ios ワークフローの delivery ジョブ）。

引数: ビルド番号（CFBundleVersion、= ios ワークフローの run_number）
アップロード直後はビルドが現れない・処理中なので、処理が終わるまで待つ（最大 60 分）。
出すのはビルド番号、processingState、internalBuildState、内部グループの名前と配信の有無だけ（応答の本文は出さない）。
処理に失敗した、または内部テスターに届かない状態なら終了コード 1。
環境変数: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8（PEM 本文）, BUNDLE_ID
"""
import json
import os
import sys
import time
import urllib.error
import urllib.request

import jwt  # PyJWT（cryptography で ES256）

API = "https://api.appstoreconnect.apple.com"


def get(path: str) -> dict:
    now = int(time.time())
    token = jwt.encode(
        {"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 15 * 60, "aud": "appstoreconnect-v1"},
        os.environ["ASC_KEY_P8"],
        algorithm="ES256",
        headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"},
    )
    req = urllib.request.Request(API + path, headers={"Authorization": f"Bearer {token}"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return json.loads(r.read())
    except urllib.error.HTTPError as e:
        raise SystemExit(f"ASC API {e.code}: {path.split('?')[0]}") from None


def main() -> None:
    number = sys.argv[1]
    app = get(f"/v1/apps?filter[bundleId]={os.environ['BUNDLE_ID']}&fields[apps]=bundleId")["data"][0]["id"]
    deadline = time.time() + 60 * 60
    build = None
    while time.time() < deadline:
        found = get(f"/v1/builds?filter[app]={app}&filter[version]={number}&fields[builds]=processingState,expired")["data"]
        if found:
            build = found[0]
            state = build["attributes"]["processingState"]
            print(f"build {number}: processingState={state}", flush=True)
            if state != "PROCESSING":
                break
        else:
            print(f"build {number}: まだ App Store Connect に現れていない", flush=True)
        time.sleep(60)
    if build is None or build["attributes"]["processingState"] == "PROCESSING":
        raise SystemExit(f"build {number}: 60 分たっても処理が終わらない")

    state = build["attributes"]["processingState"]
    detail = get(f"/v1/builds/{build['id']}/buildBetaDetail?fields[buildBetaDetails]=internalBuildState")["data"]
    internal = detail["attributes"]["internalBuildState"]
    print(f"build {number}: internalBuildState={internal} expired={build['attributes']['expired']}")

    # 内部グループ: 全ビルド配信（hasAccessToAllBuilds）か、このビルドが入っていれば届く
    groups = get(f"/v1/apps/{app}/betaGroups?fields[betaGroups]=name,isInternalGroup,hasAccessToAllBuilds")["data"]
    with_build = {g["id"] for g in get(f"/v1/betaGroups?filter[builds]={build['id']}&fields[betaGroups]=name")["data"]}
    delivered = False
    for g in groups:
        a = g["attributes"]
        if not a.get("isInternalGroup"):
            continue
        ok = bool(a.get("hasAccessToAllBuilds")) or g["id"] in with_build
        delivered |= ok
        print(f"  内部グループ「{a['name']}」: {'配信あり' if ok else '配信なし'}（全ビルド配信={a.get('hasAccessToAllBuilds')}）")

    if state != "VALID":
        raise SystemExit(f"build {number}: 処理に失敗した（{state}）")
    if internal not in ("IN_BETA_TESTING", "READY_FOR_BETA_TESTING") or not delivered:
        raise SystemExit(f"build {number}: 内部テスターに届いていない（internalBuildState={internal}）")
    print(f"build {number}: 内部テスターに配信済み")


if __name__ == "__main__":
    main()
