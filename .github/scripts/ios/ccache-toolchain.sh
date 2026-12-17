#!/usr/bin/env bash
# IL2CPP の C++ を ccache 経由でコンパイルさせるため、clang と clang++ だけを ccache に差し替えた
# Xcode のツールチェーンの写しを作り、IL2CPP_TOOLCHAIN_OVERRIDE と ccache の設定を GITHUB_ENV に書く。
# IL2CPP は自前のビルドシステムでコンパイラを直に呼ぶので、Xcode の CC/CXX の差し替えでは挟めない。
# Unity のエクスポートの後処理が、Xcode の実行スクリプトをこの環境変数を読む形に書き換えている。
set -euo pipefail
# ccache は、ccache/ccache の GitHub Releases にある macOS のユニバーサルバイナリを、バージョンとハッシュを固定してダウンロードする。brew ではバージョンを固定できない。
version=4.14.4
sha256=de1429cbcd37d761c5b01153aa99f6f7df7b9a6796d0bd6661bea72782954c72
curl -fsSL -o "$RUNNER_TEMP/ccache.tar.gz" "https://github.com/ccache/ccache/releases/download/v$version/ccache-$version-darwin.tar.gz"
echo "$sha256  $RUNNER_TEMP/ccache.tar.gz" | shasum -a 256 -c --quiet
tar -C "$RUNNER_TEMP" -xzf "$RUNNER_TEMP/ccache.tar.gz"
rm "$RUNNER_TEMP/ccache.tar.gz"
bin="$RUNNER_TEMP/ccache-$version-darwin"
echo "$bin" >> "$GITHUB_PATH"
real="$(xcode-select -p)/Toolchains/XcodeDefault.xctoolchain"
wrap="$RUNNER_TEMP/cc-toolchain"
mkdir -p "$wrap/usr/bin"
for e in "$real"/*; do [ "$(basename "$e")" = usr ] || ln -s "$e" "$wrap/"; done
for e in "$real"/usr/*; do [ "$(basename "$e")" = bin ] || ln -s "$e" "$wrap/usr/"; done
for e in "$real"/usr/bin/*; do ln -s "$e" "$wrap/usr/bin/"; done
for c in clang clang++; do
  rm "$wrap/usr/bin/$c"
  printf '#!/bin/sh\nexec "%s" "%s" "$@"\n' "$bin/ccache" "$real/usr/bin/$c" > "$wrap/usr/bin/$c"
  chmod +x "$wrap/usr/bin/$c"
done
{
  echo "IL2CPP_TOOLCHAIN_OVERRIDE=$wrap"
  echo "CCACHE_DIR=$RUNNER_TEMP/ccache"
  # 保存の前に、これより前の時刻のまま使われなかったエントリーを消すのに使う（ios-testflight.yml の ccache-pack）。
  echo "CCACHE_JOB_START=$(date +%s)"
  # 成果物から展開したファイルは毎回時刻が新しくなるので、時刻ではなく中身で判定させる。
  echo "CCACHE_SLOPPINESS=include_file_mtime,include_file_ctime,time_macros"
} >> "$GITHUB_ENV"
