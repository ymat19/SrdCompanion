#!/usr/bin/env bash
# claude-code-openai-wrapper（https://github.com/RichardAtCT/claude-code-openai-wrapper、MIT）を固定したコミットで取り、
# このディレクトリの streaming.patch を当てて、ビルドのコンテキスト（上流の Dockerfile のまま）を <dir> に作る。
# images.yml と backend.yml が使う。上げるときは COMMIT を上流の main の新しいものにし、patch が当たるか確かめる。
set -euo pipefail
UPSTREAM=https://github.com/RichardAtCT/claude-code-openai-wrapper.git
COMMIT=aaad0b96a4cd63833003ac340bbcc37f89418acc
dir=$1
patch="$(cd "$(dirname "$0")" && pwd)/streaming.patch"
git init -q "$dir"
git -C "$dir" fetch -q --depth 1 "$UPSTREAM" "$COMMIT"
git -C "$dir" checkout -q FETCH_HEAD
git -C "$dir" apply "$patch"
rm -rf "$dir/.git"
