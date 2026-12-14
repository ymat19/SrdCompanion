#!/usr/bin/env bash
# シミュレーター向けにビルドしたアプリを、iPhone と iPad のシミュレーターで場面ごとに起動し、ライトとダークで撮る。
# 使い方: shoot.sh <.app のパス> <バンドル ID> <出力先> <場面>...
# 場面は、アプリに起動の引数 -scene <名前> で渡す。撮った PNG は <機種>-<場面>-<light|dark>.png になる。
set -euo pipefail
app=$1 bundle=$2 out=$3; shift 3
runtime_name="iOS 26.5"
# オーナーの iPhone 14 Plus と iPad Air 13 インチ（M3）に近い機種。ランナーの iOS 26.5 にある物から選んだ。
devices=("iPhone 17 Pro Max" "iPad Air 13-inch (M4)")
runtime=$(xcrun simctl list runtimes -j | python3 -I -c '
import json, sys
name = sys.argv[1]
print(next(r["identifier"] for r in json.load(sys.stdin)["runtimes"] if r["name"] == name and r["isAvailable"]))' "$runtime_name")
mkdir -p "$out"
# 1 台ずつ起動する。2 台の起動を重ねると、ランナーの上で取り合い、最初の 1 枚まで 13 分かかった（順なら 1 台 4 分）。
for device in "${devices[@]}"; do
  slug=$(tr -cs 'A-Za-z0-9' '-' <<< "$device" | sed 's/-$//')
  udid=$(xcrun simctl create "ui-preview-$slug" "$device" "$runtime")
  xcrun simctl boot "$udid"
  xcrun simctl bootstatus "$udid" -b > /dev/null
  xcrun simctl status_bar "$udid" override --time 9:41 --dataNetwork wifi --wifiBars 3 --cellularBars 4 \
    --batteryState charged --batteryLevel 100
  xcrun simctl install "$udid" "$app"
  for appearance in light dark; do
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
      echo "撮った: $slug-$scene-$appearance.png"
    done
  done
  xcrun simctl shutdown "$udid"
  xcrun simctl delete "$udid"
done
