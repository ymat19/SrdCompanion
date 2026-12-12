#!/usr/bin/env python3
"""TestFlight のビルドを取り下げる（期限切れにする）。e2e で不具合が見つかったビルドに使う。

引数: ビルド番号（CFBundleVersion、= ios ワークフローの run_number）
アップロード直後はビルドがまだ現れない・処理中のことがあるので、取り下げられるまで待って繰り返す（最大 30 分）。
ログにはビルド番号と状態だけを出す。
環境変数: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8, BUNDLE_ID
"""
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from asc_upload import ApiError, api_quiet  # noqa: E402


def main() -> None:
    number = sys.argv[1]
    bundle_id = os.environ["BUNDLE_ID"]
    apps = api_quiet("GET", f"/v1/apps?filter[bundleId]={bundle_id}&fields[apps]=bundleId")["data"]
    app_id = next(a["id"] for a in apps if a["attributes"]["bundleId"] == bundle_id)
    deadline = time.time() + 30 * 60
    while True:
        builds = api_quiet("GET", f"/v1/builds?filter[app]={app_id}&filter[version]={number}"
                                  "&fields[builds]=version,processingState,expired")["data"]
        if builds:
            b = builds[0]
            a = b["attributes"]
            if a.get("expired"):
                print(f"build {number}: 取り下げ済み")
                return
            try:
                api_quiet("PATCH", f"/v1/builds/{b['id']}",
                          {"data": {"type": "builds", "id": b["id"], "attributes": {"expired": True}}})
                print(f"build {number}: 取り下げた（processing={a.get('processingState')}）")
                return
            except ApiError as e:
                print(f"build {number}: まだ取り下げられない（processing={a.get('processingState')}, {e}）")
        else:
            print(f"build {number}: まだ App Store Connect に現れていない")
        if time.time() > deadline:
            sys.exit(f"build {number}: 30 分たっても取り下げられなかった")
        time.sleep(30)


if __name__ == "__main__":
    main()
