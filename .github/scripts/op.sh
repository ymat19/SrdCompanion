#!/usr/bin/env bash
# 1Password の CLI を入れ、secrets.op.env に書いた秘密を読んで GITHUB_ENV に書く。
# 使い方: op.sh install / op.sh load <名前>...（OP_SERVICE_ACCOUNT_TOKEN を使う）
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)

case "$1" in
  install)
    version=2.42.0
    case "$(uname -s)-$(uname -m)" in
      Linux-x86_64) zip=op_linux_amd64_v$version.zip sum=261fe3844a43e7e83a3d85e8a9f36411729436a1d3add1dc7dd46cbbceebe9e5 ;;
      Darwin-arm64) zip=op_darwin_arm64_v$version.zip sum=216e86c6db491c752ccb7819b3b1851cc8456ea015a1f7c8a58dd103ef0a474e ;;
      *) echo "op.sh: $(uname -s)-$(uname -m) には対応していない" >&2; exit 1 ;;
    esac
    curl -fsSL -o "$RUNNER_TEMP/$zip" "https://cache.agilebits.com/dist/1P/op2/pkg/v$version/$zip"
    echo "$sum  $RUNNER_TEMP/$zip" | shasum -a 256 -c - > /dev/null
    unzip -q -o "$RUNNER_TEMP/$zip" op -d "$RUNNER_TEMP/op"
    echo "$RUNNER_TEMP/op" >> "$GITHUB_PATH"
    ;;
  load)
    shift
    python3 -I "$here/op-load.py" "$here/../../secrets.op.env" "$@"
    ;;
  *)
    echo "使い方: $0 install | load <名前>..." >&2
    exit 2
    ;;
esac
