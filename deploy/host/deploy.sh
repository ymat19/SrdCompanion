#!/usr/bin/env bash
# timer から呼ばれ、main の compose と GHCR のイメージ、GitHub の secret から作った暗号文に追従する。
set -euo pipefail

repo=ymat19/SrdCompanion
src=/var/lib/srdcompanion/repo
run=/run/srdcompanion

if [ ! -d "$src/.git" ]; then
  git clone --depth 1 --filter=blob:none --sparse "https://github.com/$repo.git" "$src"
  git -C "$src" sparse-checkout set backend
fi
git -C "$src" fetch --depth 1 origin main
git -C "$src" reset --hard FETCH_HEAD

# backend-secrets.yml が、このホストの公開鍵だけを受け手にして置いた暗号文。メモリ上にだけ復号する。
install -d -m 0700 "$run"
curl -fsSL -o "$run/secrets.env.age" "https://github.com/$repo/releases/download/backend-secrets/secrets.env.age"
age -d -i /etc/srdcompanion/age-key.txt -o "$run/secrets.env.new" "$run/secrets.env.age"
chmod 0600 "$run/secrets.env.new"
mv "$run/secrets.env.new" "$run/secrets.env"
rm "$run/secrets.env.age"

cd "$src/backend"
docker compose pull --quiet
docker compose up -d --remove-orphans
docker image prune -f >/dev/null
echo "deployed $(git -C "$src" rev-parse --short HEAD)"
