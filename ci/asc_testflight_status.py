#!/usr/bin/env python3
"""TestFlight の配信状態を調べ、内部テスターの招待が済んでいなければ送り直す。

ログは公開されるので、メールアドレスや名前は出さない（状態と件数だけ）。
環境変数: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8, BUNDLE_ID
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from asc_upload import ApiError, api_quiet  # noqa: E402


def main() -> None:
    bundle_id = os.environ["BUNDLE_ID"]
    apps = api_quiet("GET", f"/v1/apps?filter[bundleId]={bundle_id}&fields[apps]=bundleId")["data"]
    app_id = next(a["id"] for a in apps if a["attributes"]["bundleId"] == bundle_id)

    builds = api_quiet("GET", f"/v1/builds?filter[app]={app_id}&sort=-uploadedDate&limit=3"
                              "&include=buildBetaDetail&fields[builds]=version,processingState,expired,usesNonExemptEncryption,buildBetaDetail"
                              "&fields[buildBetaDetails]=internalBuildState")
    details = {d["id"]: d["attributes"] for d in builds.get("included", []) if d["type"] == "buildBetaDetails"}
    for b in builds["data"]:
        a = b["attributes"]
        rel = (b.get("relationships", {}).get("buildBetaDetail", {}).get("data") or {}).get("id")
        print(f"build {a.get('version')}: processing={a.get('processingState')} expired={a.get('expired')} "
              f"encryption={a.get('usesNonExemptEncryption')} internal={details.get(rel, {}).get('internalBuildState')}")

    for g in api_quiet("GET", f"/v1/apps/{app_id}/betaGroups?limit=50")["data"]:
        ga = g["attributes"]
        print(f"group: internal={ga.get('isInternalGroup')} allBuilds={ga.get('hasAccessToAllBuilds')}")
        gb = api_quiet("GET", f"/v1/betaGroups/{g['id']}/builds?limit=5&fields[builds]=version")["data"]
        print(f"  builds in group: {[x['attributes']['version'] for x in gb]}")
        for t in api_quiet("GET", f"/v1/betaGroups/{g['id']}/betaTesters?limit=50&fields[betaTesters]=state,inviteType,appDevices")["data"]:
            ta = t["attributes"]
            print(f"  tester: state={ta.get('state')} inviteType={ta.get('inviteType')} devices={ta.get('appDevices')}")
            if ta.get("state") in ("NOT_INVITED", "INVITED"):
                try:
                    api_quiet("POST", "/v1/betaTesterInvitations", {"data": {
                        "type": "betaTesterInvitations",
                        "relationships": {"betaTester": {"data": {"type": "betaTesters", "id": t["id"]}},
                                          "app": {"data": {"type": "apps", "id": app_id}}}}})
                    print("    invitation re-sent")
                except ApiError as e:
                    print(f"    invitation failed: {e}")


if __name__ == "__main__":
    main()
