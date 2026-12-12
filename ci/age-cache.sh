#!/usr/bin/env bash
# Actions キャッシュに置くディレクトリを tar + zstd + age で封をする／開ける。
# 鍵は secret の SSH 秘密鍵（環境変数 CACHE_SSH_KEY）。age は SSH 鍵をそのまま受取人・身元に使える。
#   pack   <親ディレクトリ> <名前> <出力>     例: pack unity Library library.tar.zst.age
#   unpack <入力> <展開先>                     例: unpack library.tar.zst.age unity
set -euo pipefail
: "${CACHE_SSH_KEY:?CACHE_SSH_KEY が無い}"
if [[ "$(uname)" == Darwin ]]; then
  # macOS ランナー（sign、e2e）。brew の自動更新は止める（https://docs.brew.sh/Manpage#environment）
  command -v age >/dev/null && command -v zstd >/dev/null || HOMEBREW_NO_AUTO_UPDATE=1 HOMEBREW_NO_INSTALL_CLEANUP=1 brew install -q age zstd
else
  command -v age >/dev/null || { sudo apt-get update -q >/dev/null && sudo apt-get install -yq age >/dev/null; }
fi
key=$(mktemp); trap 'rm -f "$key"' EXIT
printf '%s\n' "$CACHE_SSH_KEY" > "$key"; chmod 600 "$key"
case "$1" in
  pack)   tar -cf - -C "$2" "$3" | zstd -q -T0 -3 | age -r "$(ssh-keygen -y -f "$key")" -o "$4"; ls -lh "$4" ;;
  unpack) age -d -i "$key" "$2" | zstd -dq -T0 | tar -xf - -C "$3"; du -sh "$3" ;;
  *) echo "usage: $0 pack|unpack ..." >&2; exit 2 ;;
esac
