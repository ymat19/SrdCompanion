#!/usr/bin/env bash
# ライセンス素材を含むディレクトリを、公開リポジトリの成果物やキャッシュに置ける形に暗号化する。
# 使い方: crypt.sh pack <ディレクトリ> <出力ファイル> / crypt.sh unpack <入力ファイル> <展開先>
# 鍵は secret の CI_ARTIFACT_KEY。
set -euo pipefail
openssl=openssl
if [ "$(uname)" = Darwin ]; then
  # macOS の /usr/bin/openssl は LibreSSL で、Linux 側（OpenSSL 3）と同じ -pbkdf2 の形式で復号できない。
  openssl="$(brew --prefix openssl@3)/bin/openssl"
fi
cipher=(enc -aes-256-cbc -pbkdf2 -iter 100000 -pass env:CI_ARTIFACT_KEY)
case "$1" in
  pack)
    tar -C "$(dirname "$2")" -cf - "$(basename "$2")" | zstd -T0 -3 -q | "$openssl" "${cipher[@]}" -salt -out "$3"
    ;;
  unpack)
    mkdir -p "$3"
    "$openssl" "${cipher[@]}" -d -in "$2" | zstd -dc -q | tar -C "$3" -xf -
    rm "$2"
    ;;
  *)
    echo "使い方: $0 pack <ディレクトリ> <出力> | unpack <入力> <展開先>" >&2
    exit 2
    ;;
esac
