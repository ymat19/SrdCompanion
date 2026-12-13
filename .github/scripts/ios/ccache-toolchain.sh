#!/usr/bin/env bash
# IL2CPP の C++ を ccache 経由でコンパイルさせるため、clang と clang++ だけを ccache に差し替えた
# Xcode のツールチェーンの写しを作り、IL2CPP_TOOLCHAIN_OVERRIDE と ccache の設定を GITHUB_ENV に書く。
# IL2CPP は自前のビルドシステムでコンパイラを直に呼ぶので、Xcode の CC/CXX の差し替えでは挟めない。
# Unity の書き出しの後処理が、Xcode の実行スクリプトをこの環境変数を読む形に書き換えている。
set -euo pipefail
command -v ccache > /dev/null || brew install --quiet ccache
real="$(xcode-select -p)/Toolchains/XcodeDefault.xctoolchain"
wrap="$RUNNER_TEMP/cc-toolchain"
mkdir -p "$wrap/usr/bin"
for e in "$real"/*; do [ "$(basename "$e")" = usr ] || ln -s "$e" "$wrap/"; done
for e in "$real"/usr/*; do [ "$(basename "$e")" = bin ] || ln -s "$e" "$wrap/usr/"; done
for e in "$real"/usr/bin/*; do ln -s "$e" "$wrap/usr/bin/"; done
for c in clang clang++; do
  rm "$wrap/usr/bin/$c"
  printf '#!/bin/sh\nexec ccache "%s" "$@"\n' "$real/usr/bin/$c" > "$wrap/usr/bin/$c"
  chmod +x "$wrap/usr/bin/$c"
done
{
  echo "IL2CPP_TOOLCHAIN_OVERRIDE=$wrap"
  echo "CCACHE_DIR=$RUNNER_TEMP/ccache"
  echo "CCACHE_MAXSIZE=1500M"
  # 成果物から展開したファイルは毎回時刻が新しくなるので、時刻ではなく中身で判定させる。
  echo "CCACHE_SLOPPINESS=include_file_mtime,include_file_ctime,time_macros"
} >> "$GITHUB_ENV"
