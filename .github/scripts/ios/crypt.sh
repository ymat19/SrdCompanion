#!/usr/bin/env bash
# ライセンス素材を含むディレクトリを、公開リポジトリの成果物やキャッシュに置ける形に age で暗号化する。
# 使い方: crypt.sh pack <ディレクトリ> <出力ファイル> / crypt.sh unpack <入力ファイル> <展開先>
# 鍵は CI_ARTIFACT_KEY（age-keygen で作った age のプライベートキー）。age は mise.toml のバージョンを jdx/mise-action でインストールする。
set -euo pipefail
case "$1" in
  pack)
    tar -C "$(dirname "$2")" -cf - "$(basename "$2")" | zstd -T0 -3 -q \
      | age -e -i <(printf '%s\n' "$CI_ARTIFACT_KEY") -o "$3"
    ;;
  unpack)
    mkdir -p "$3"
    age -d -i <(printf '%s\n' "$CI_ARTIFACT_KEY") "$2" | zstd -dc -q | tar -C "$3" -xf -
    rm "$2"
    ;;
  *)
    echo "使い方: $0 pack <ディレクトリ> <出力> | unpack <入力> <展開先>" >&2
    exit 2
    ;;
esac
