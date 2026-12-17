#!/usr/bin/env bash
# timer から呼ばれ、main の compose と GHCR のイメージ、1Password のシークレットから作った暗号文に追従する。
set -euo pipefail

repo=ymat19/SrdCompanion
image=ghcr.io/ymat19/srdcompanion-backend
src=/var/lib/srdcompanion/repo
run=/run/srdcompanion

if [ ! -d "$src/.git" ]; then
  git clone --depth 1 --filter=blob:none --sparse "https://github.com/$repo.git" "$src"
  git -C "$src" sparse-checkout set backend
fi
git -C "$src" fetch --depth 1 origin main
# 新しい compose が古いイメージで動かないよう、backend-image.yml が backend/ の中身ごとに付けるタグの
# イメージを取れてから、compose ごと切り替える。まだ無ければ、いまのまま次の回を待つ。
# まだ無いことは、Docker がレジストリから返す manifest unknown で判断する。認証や名前解決などのほかの失敗は、
# unit を failed にして journal に残す。
tree=$(git -C "$src" rev-parse FETCH_HEAD:backend)
if ! err=$(docker pull --quiet "$image:tree-$tree" 2>&1 > /dev/null); then
  if [[ $err == *"manifest unknown"* ]]; then
    echo "backend/ $tree のイメージがまだないので切り替えない"
    exit 0
  fi
  echo "$err" >&2
  exit 1
fi
git -C "$src" reset --hard FETCH_HEAD

# backend-secrets.yml が、このホストの公開鍵だけを受け手にして置いた暗号文。メモリ上にだけ復号する。
install -d -m 0700 "$run"
# compose.yaml が、サービスごとのファイルを env_file（format: raw）で読む。
for svc in api relay; do
  curl -fsSL -o "$run/$svc.env.age" "https://github.com/$repo/releases/download/backend-secrets/$svc.env.age"
  age -d -i /etc/srdcompanion/age-key.txt -o "$run/$svc.env.new" "$run/$svc.env.age"
  chmod 0600 "$run/$svc.env.new"
  mv "$run/$svc.env.new" "$run/$svc.env"
  rm "$run/$svc.env.age"
done

cd "$src/backend"
SECRETS_DIR=$run BACKEND_TAG="tree-$tree" docker compose up -d --remove-orphans
# 版のタグが付いたイメージは prune では消えないので、いまの版以外のタグを外してから消す。
docker images --format '{{.Repository}}:{{.Tag}}' "$image" | awk -v keep="$image:tree-$tree" '/:tree-/ && $0 != keep' \
  | xargs -r docker rmi > /dev/null
docker image prune -f >/dev/null
echo "deployed $(git -C "$src" rev-parse --short HEAD)"
