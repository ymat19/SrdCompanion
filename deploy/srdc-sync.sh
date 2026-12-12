#!/bin/sh
# LXC 側の取り込み（srdc-sync.timer で20秒ごと）。LXC から GitHub に取りに行くだけで、CI は LXC に依存しない。
# リポジトリ（main）の deploy/ を取り、変わっていたら secrets.enc.env を SOPS + age で復号して install.sh を実行する。
# 復号鍵は $SRDC_DIR/age.key（この LXC の中にだけある）。
# 新しいイメージがあれば pull して入れ替える（compose を触るのはこのスクリプトだけにして競合を避ける）。
# 20秒ごとに動くので、まず安い確認をする: main のコミット（git ls-remote）と GHCR の latest のダイジェスト（manifest への HEAD）。
# どちらも前回反映したときと同じなら何もしない。確認に失敗したときと、前回の全体実行から10分たったときは全体を実行する。
set -eu
# systemd から動くときは HOME が無い（git lfs などが失敗する）
: "${HOME:=/root}"; export HOME
PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"; export PATH
DIR="${SRDC_DIR:-/opt/srdcompanion}"
REF="${SRDC_REF:-main}"
REPO_URL="${SRDC_REPO_URL:-https://github.com/ymat19/SrdCompanion.git}"
STATE="$DIR/.sync-state"
log() { printf '[srdc-sync] %s\n' "$*"; }

cd "$DIR"
# install.sh の手動実行や前回の同期と重ならないようにする
exec 9>"$DIR/.lock"
flock -n 9 || { log "別の実行中。今回は見送る"; exit 0; }
export SRDC_LOCKED=1

# GHCR の公開イメージの latest のダイジェスト（匿名トークン、manifest に HEAD するだけ）
ghcr_digest() {
  tok=$(curl -fsS --max-time 10 "https://ghcr.io/token?scope=repository:$1:pull" | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
  [ -n "$tok" ] || return 1
  curl -fsSI --max-time 10 -H "Authorization: Bearer $tok" \
    -H 'Accept: application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json' \
    "https://ghcr.io/v2/$1/manifests/${IMAGE_TAG:-latest}" | tr -d '\r' | sed -n 's/^[Dd]ocker-[Cc]ontent-[Dd]igest: *//p' | grep .
}
# 確認用の指紋（取れなければ空）
fingerprint() {
  sha=$(git ls-remote "$REPO_URL" "refs/heads/$REF" 2>/dev/null | cut -f1) || return 0
  [ -n "$sha" ] || return 0
  prefix=$(sed -n 's/^IMAGE_PREFIX=//p' .env 2>/dev/null | tail -1)
  prefix=${prefix:-ghcr.io/ymat19/srdcompanion}
  tag=$(sed -n 's/^IMAGE_TAG=//p' .env 2>/dev/null | tail -1)
  IMAGE_TAG=${tag:-latest}
  case "$prefix" in ghcr.io/*) ;; *) return 0 ;; esac
  out="$sha"
  for c in backend llm-gateway; do
    d=$(ghcr_digest "${prefix#ghcr.io/}-$c") || return 0
    out="$out $d"
  done
  printf '%s' "$out"
}
FAST="$DIR/.sync-fingerprint"
fp=$(fingerprint)
if [ "${1:-}" != --force ] && [ -n "$fp" ] && [ -f "$FAST" ] && [ "$(cat "$FAST")" = "$fp" ] \
   && [ -z "$(find "$FAST" -mmin +10 2>/dev/null)" ]; then
  exit 0
fi
# リポジトリの deploy/ だけを持つ浅いクローン
if [ ! -d repo/.git ]; then
  git clone -q --depth 1 --filter=blob:none --sparse --branch "$REF" "$REPO_URL" repo
  git -C repo sparse-checkout set deploy
else
  git -C repo fetch -q --depth 1 origin "$REF"
  git -C repo reset -q --hard FETCH_HEAD
fi
src="$DIR/repo/deploy"
new_state=$(git -C repo rev-parse HEAD:deploy)
if [ "${1:-}" != --force ] && [ -f "$STATE" ] && [ "$(cat "$STATE")" = "$new_state" ]; then
  # 設定は同じ。イメージだけ更新（新しいものが無ければ何も変わらない）
  docker compose pull -q
  docker compose up -d --remove-orphans >/dev/null
  docker image prune -f >/dev/null
  [ -z "$fp" ] || printf '%s' "$fp" > "$FAST"
  exit 0
fi

if [ -s "$src/secrets.enc.env" ]; then
  tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
  (umask 077; SOPS_AGE_KEY_FILE="$DIR/age.key" sops --decrypt --input-type dotenv --output-type dotenv \
    "$src/secrets.enc.env" > "$tmp/secrets.env")
  # KEY=value の行だけを環境変数にする（ASSETS_DEPLOY_KEY は base64）
  while IFS= read -r line; do
    case "$line" in
      [A-Z_]*=*) k=${line%%=*}; v=${line#*=}
        case "$k" in *[!A-Z0-9_]*) continue ;; esac
        if [ "$k" = ASSETS_DEPLOY_KEY_B64 ]; then
          ASSETS_DEPLOY_KEY=$(printf '%s' "$v" | base64 -d); export ASSETS_DEPLOY_KEY
        else
          export "$k=$v"
        fi ;;
    esac
  done < "$tmp/secrets.env"
  log "secrets.enc.env を復号した"
fi
SRDC_SRC="$src" sh "$src/install.sh"
printf '%s' "$new_state" > "$STATE"
# install.sh が pull と up までやる
[ -z "$fp" ] || printf '%s' "$fp" > "$FAST"
log "反映した（deploy tree $new_state）"
