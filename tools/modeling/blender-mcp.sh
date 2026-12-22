#!/usr/bin/env bash
# Blender 公式の MCP サーバー（Blender Lab、https://www.blender.org/lab/mcp-server/）を、このワークツリーの .modeling/ の中だけで使う。
# 使い方: blender-mcp.sh setup   … アドオンを .modeling/ にインストールし、MCP クライアントの設定 .mcp.json を書く
#         blender-mcp.sh blender … アドオンを有効にした Blender を、ウィンドウなしで起動する（MCP の接続先）
#         blender-mcp.sh server  … MCP サーバー（stdio）。.mcp.json から MCP クライアントが起動する
#         blender-mcp.sh run <script.py> [引数]  … Blender でスクリプトを 1 本実行する
set -euo pipefail
version=1.0.3
sha256=a7a9da816192502e5a0a202a396444e266b47d8fc4f74ad4698048bd43040707
repo=https://projects.blender.org/lab/blender_mcp
root=$(cd "$(dirname "$0")/../.." && pwd)
work="$root/.modeling"
export BLENDER_USER_RESOURCES="$work/blender-user" BLENDER_MCP_PORT="${BLENDER_MCP_PORT:-9877}"

blender() {
  local bin
  bin=$(nix build --no-link --print-out-paths 'nixpkgs#blender')/bin/blender
  nice -n 19 "$bin" --threads "$(($(nproc) / 2))" "$@"
}

case "${1:-}" in
  setup)
    mkdir -p "$work" "$BLENDER_USER_RESOURCES"
    echo '*' > "$work/.gitignore"
    zip="$work/mcp-$version.zip"
    curl -sSfL -o "$zip" "$repo/releases/download/v$version/mcp-$version.zip"
    echo "$sha256  $zip" | sha256sum --check
    blender --background --command extension install-file --repo user_default --enable "$zip"
    printf '{"mcpServers":{"blender":{"command":"%s","args":["server"]}}}\n' "$root/tools/modeling/blender-mcp.sh" > "$root/.mcp.json"
    ;;
  blender) blender --background --online-mode --command blender_mcp --port "$BLENDER_MCP_PORT" ;;
  server) exec uvx --cache-dir "$work/uv" --from "git+$repo.git@v$version#subdirectory=mcp" blender-mcp ;;
  run) shift; script=$1; shift; blender --background --factory-startup --python-exit-code 1 --python "$script" -- "$@" ;;
  *) sed -n '3,7p' "$0" >&2; exit 2 ;;
esac
