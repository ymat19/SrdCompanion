#!/usr/bin/env bash
# timer から呼ばれ、main の compose と GHCR のイメージ、1Password のシークレットから作った暗号文に追従する。
set -euo pipefail

repo=ymat19/SrdCompanion
image=ghcr.io/ymat19/srdcompanion-backend
src=/var/lib/srdcompanion/repo
run=/run/srdcompanion

# pause のままのコンテナを再開する。pause の間は healthcheck が動かず、docker compose up -d も失敗するので、ほかの処理では戻らない。
# 前の回（2 分前）にも pause だったコンテナだけを再開し、確認のための短い pause は邪魔しない。意図して長く止めるときは、
# systemctl stop srdcompanion-deploy.timer で、この処理ごと止める。取得やデプロイが失敗する間も再開できるよう、最初に行う。
install -d -m 0700 "$run"
paused=$(docker ps --quiet --no-trunc --filter status=paused --filter "label=com.docker.compose.project.working_dir=$src/backend")
for id in $paused; do
  if grep -qxF "$id" "$run/paused" 2>/dev/null; then
    # 1 つが失敗しても、残りの再開とデプロイを続ける。
    docker unpause "$id" > /dev/null && echo "pause のままだった $(docker inspect --format '{{.Name}}' "$id") を再開した" || true
  fi
done
echo "$paused" > "$run/paused"

if [ ! -d "$src/.git" ]; then
  git clone --depth 1 --filter=blob:none --sparse "https://github.com/$repo.git" "$src"
  git -C "$src" sparse-checkout set backend
fi
git -C "$src" fetch --depth 1 origin main
# 新しい compose が古いイメージで動かないよう、backend-image.yml が backend/ の中身ごとに付けるタグの
# イメージを取れてから、compose ごと切り替える。まだ無ければ、いまのまま次の回を待つ。
tree=$(git -C "$src" rev-parse FETCH_HEAD:backend)
ref="$image:tree-$tree"
# タグがまだ無いことは、pull のエラーでは判断しない。pull の文はデーモンのイメージストアで変わり、ホストの
# containerd image store では manifest unknown が出ない。buildx の問い合わせはデーモンを通らない。
# docker manifest inspect も同じ問い合わせができるが、CLI のヘルプで experimental とされている。
if ! err=$(docker buildx imagetools inspect --format '{{json .Manifest}}' "$ref" 2>&1 > /dev/null); then
  if [[ $err == *"$ref: not found"* ]]; then
    echo "backend/ $tree のイメージがまだないので切り替えない"
    exit 0
  fi
  echo "$err" >&2
  exit 1
fi
docker pull --quiet "$ref" > /dev/null
git -C "$src" reset --hard FETCH_HEAD

# backend-secrets.yml が、このホストの公開鍵だけを受け手にして置いた暗号文。メモリ上にだけ復号する。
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
# バージョンのタグが付いたイメージは prune では消えないので、いまのバージョン以外のタグを外してから消す。
docker images --format '{{.Repository}}:{{.Tag}}' "$image" | awk -v keep="$image:tree-$tree" '/:tree-/ && $0 != keep' \
  | xargs -r docker rmi > /dev/null
docker image prune -f >/dev/null
echo "deployed $(git -C "$src" rev-parse --short HEAD)"
