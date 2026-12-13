#!/usr/bin/env bash
# timer から呼ばれ、main の compose と GHCR のイメージに追従する。
set -euo pipefail

repo_url=https://github.com/ymat19/SrdCompanion.git
src=/var/lib/srdcompanion/repo
run=/run/srdcompanion

if [ ! -d "$src/.git" ]; then
  git clone --depth 1 --filter=blob:none --sparse "$repo_url" "$src"
  git -C "$src" sparse-checkout set backend
fi
git -C "$src" fetch --depth 1 origin main
git -C "$src" reset --hard FETCH_HEAD

install -d -m 0700 "$run"
SOPS_AGE_KEY_FILE=/etc/srdcompanion/age-keys.txt \
  sops --decrypt --input-type dotenv --output-type dotenv \
  /etc/srdcompanion/secrets.enc.env > "$run/secrets.env.new"
chmod 0600 "$run/secrets.env.new"
mv "$run/secrets.env.new" "$run/secrets.env"

cd "$src/backend"
docker compose pull --quiet
docker compose up -d --remove-orphans
docker image prune -f >/dev/null
echo "deployed $(git -C "$src" rev-parse --short HEAD)"
