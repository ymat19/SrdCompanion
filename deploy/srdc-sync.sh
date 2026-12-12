#!/bin/sh
# LXC 側の取り込み（srdc-sync.timer で5分ごと）。LXC から GitHub に取りに行くだけで、CI は LXC に依存しない。
# リポジトリ（main）の deploy/ を取り、変わっていたら secrets.enc.env を SOPS + age で復号して install.sh を実行する。
# 復号鍵は $SRDC_DIR/age.key（この LXC の中にだけある）。
# 変わっていなくても毎回 GHCR の新しいイメージを pull して入れ替える（compose を触るのはこのスクリプトだけにして競合を避ける）。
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
log "反映した（deploy tree $new_state）"
