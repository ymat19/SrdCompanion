#!/usr/bin/env bash
# e2e の前準備: iPhone シミュレータを作って起動を始める（起動の完了は待たない）。
# 起動はアプリのビルドの裏で進み、run-simulator.sh が bootstatus で完了を待つ。作った UDID は SIM_UDID として後のステップに渡す
set -euo pipefail

# いちばん新しい iOS ランタイムの iPhone を1台作って起動する
read -r RUNTIME DEVTYPE < <(xcrun simctl list -j runtimes devicetypes | python3 -c '
import json, sys
d = json.load(sys.stdin)
rt = [r for r in d["runtimes"] if r.get("isAvailable") and r["identifier"].startswith("com.apple.CoreSimulator.SimRuntime.iOS")]
rt.sort(key=lambda r: [int(x) for x in r["version"].split(".")])
r = rt[-1]
names = {t["identifier"] for t in r.get("supportedDeviceTypes", [])} or {t["identifier"] for t in d["devicetypes"]}
iphones = [t for t in d["devicetypes"] if t["identifier"] in names and t["name"].startswith("iPhone") and "SE" not in t["name"]]
print(r["identifier"], iphones[-1]["identifier"])
')
echo "runtime: $RUNTIME, device: $DEVTYPE"
UDID=$(xcrun simctl create srdc-e2e "$DEVTYPE" "$RUNTIME")
xcrun simctl boot "$UDID"
echo "SIM_UDID=$UDID" >> "$GITHUB_ENV"
