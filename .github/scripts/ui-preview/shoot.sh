#!/usr/bin/env bash
# シミュレーター向けにビルドしたアプリを、1 台のシミュレーターで場面ごとに起動し、外観ごとに撮る。
# 使い方: shoot.sh <機種名> <.app のパス> <バンドル ID> <出力先> <外観（light dark を空白区切り）> <場面>...
# 場面は、アプリに起動の引数 -scene <名前> で渡す。撮った PNG は <機種>-<場面>-<外観>.png になる。
# 各段階の秒数をログに出す（遅いときにどこで止まっているかを見るため）。
set -euo pipefail
device=$1 app=$2 bundle=$3 out=$4 appearances=$5; shift 5
runtime_name="iOS 26.5"
slug=$(tr -cs 'A-Za-z0-9' '-' <<< "$device" | sed 's/-$//')
mkdir -p "$out"
step() { echo "$(date +%T) $*"; }

# ランナーのイメージに作ってある同じ機種と iOS のシミュレーターがあれば、それを使う。無ければ作る。
udid=$(xcrun simctl list devices available -j | python3 -I -c '
import json, sys
name, runtime_name = sys.argv[1], sys.argv[2]
for runtime, devices in json.load(sys.stdin)["devices"].items():
    if runtime.endswith(runtime_name.replace(" ", "-").replace(".", "-")):
        for d in devices:
            if d["name"] == name:
                print(d["udid"]); sys.exit()' "$device" "$runtime_name")
if [ -z "$udid" ]; then
  runtime=$(xcrun simctl list runtimes -j | python3 -I -c '
import json, sys
print(next(r["identifier"] for r in json.load(sys.stdin)["runtimes"] if r["name"] == sys.argv[1] and r["isAvailable"]))' "$runtime_name")
  udid=$(xcrun simctl create "ui-preview-$slug" "$device" "$runtime")
  step "作った: $device"
else
  step "イメージにある物を使う: $device"
fi
xcrun simctl boot "$udid"
step "boot を返した"
xcrun simctl bootstatus "$udid" -b > /dev/null
step "起動が済んだ"
xcrun simctl status_bar "$udid" override --time 9:41 --dataNetwork wifi --wifiBars 3 --cellularBars 4 \
  --batteryState charged --batteryLevel 100
xcrun simctl install "$udid" "$app"
step "インストールした"
for appearance in $appearances; do
  xcrun simctl ui "$udid" appearance "$appearance"
  for scene in "$@"; do
    xcrun simctl terminate "$udid" "$bundle" 2> /dev/null || true
    ready="$(xcrun simctl get_app_container "$udid" "$bundle" data)/Documents/ui-preview-ready"
    rm -f "$ready"
    xcrun simctl launch "$udid" "$bundle" -scene "$scene" > /dev/null
    # アプリが画面を描き始めたときに置く印を待つ。決めた秒数だけ待つと、起動が遅れたときに黒い画面が撮れた。
    for _ in $(seq 60); do
      [ -e "$ready" ] && break
      sleep 1
    done
    if [ ! -e "$ready" ]; then
      echo "::error::$slug-$scene-$appearance: 60 秒待っても、アプリが画面を描き始めなかった" >&2
      exit 1
    fi
    # 描き始めてから、吹き出しの出る動きが落ち着くまで待つ。
    sleep 3
    xcrun simctl io "$udid" screenshot "$out/$slug-$scene-$appearance.png" > /dev/null
    step "撮った: $slug-$scene-$appearance.png"
  done
done
xcrun simctl shutdown "$udid"
