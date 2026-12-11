#!/bin/sh
# Hermes の claude-subscription-directsdk（MIT、v0.5.2）をコミット固定で取得して vendor/claude-subscription-directsdk に置く。
# リポジトリにはコピーを入れず、ビルド時と CI で取得する。LICENSE は取得物に含まれる。
set -eu
COMMIT=b108680f0c515bd6702ade0cccee3c8a657fd288
DEST="${1:-$(dirname "$0")/vendor/claude-subscription-directsdk}"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
git -C "$tmp" init -q
git -C "$tmp" fetch -q --depth 1 https://github.com/NousResearch/hermes-official-plugins "$COMMIT"
git -C "$tmp" -c advice.detachedHead=false checkout -q FETCH_HEAD
src="$tmp/claude-subscription-directsdk"
test -f "$src/directsdk.py"
grep -q '^version: 0.5.2$' "$src/plugin.yaml"
rm -rf "$DEST"
mkdir -p "$DEST"
# 実行に要るモジュールと LICENSE だけ
cp "$src"/*.py "$src/LICENSE" "$src/plugin.yaml" "$DEST/"
rm -f "$DEST/conftest.py"
echo "fetched claude-subscription-directsdk @ $COMMIT -> $DEST"
