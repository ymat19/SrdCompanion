#!/bin/sh
# 自宅 LXC に backend と llm-gateway を入れる（何度実行してもよい）。root で実行する。
#   curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sudo -E sh
# 秘密情報は環境変数で渡す。渡したものだけ .env に書き込み、渡さなかったものは既存の値を残す。
#   ANIWAFFLE_API_KEY, CLAUDE_CODE_OAUTH_TOKEN, SHARED_TOKEN, LLM_* など env.example にあるキー
# 任意:
#   SRDC_DIR=/opt/srdcompanion       置き場所
#   SRDC_REF=main                    取得する compose のブランチ
#   ASSETS_DEPLOY_KEY_FILE=/path     ymat19/SrdCompanion-assets のデプロイキー（読み取り専用）
#   ASSETS_SUBDIR=avatar             そのリポジトリ内で avatar.vrm と motions/ がある場所
set -eu

DIR="${SRDC_DIR:-/opt/srdcompanion}"
REF="${SRDC_REF:-main}"
RAW="https://raw.githubusercontent.com/ymat19/SrdCompanion/$REF/deploy"

log() { printf '[srdc] %s\n' "$*"; }

[ "$(id -u)" = 0 ] || { echo "root で実行する" >&2; exit 1; }

# 1. Docker
if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
  log "Docker を入れる"
  command -v curl >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq curl ca-certificates; }
  curl -fsSL https://get.docker.com | sh
fi
systemctl enable --now docker >/dev/null 2>&1 || true

# 2. compose と env の雛形
mkdir -p "$DIR/assets"
cd "$DIR"
curl -fsSL "$RAW/compose.yaml" -o compose.yaml
curl -fsSL "$RAW/env.example" -o env.example

# 3. .env（初回だけ雛形から作り、合言葉は自動生成する）
if [ ! -f .env ]; then
  cp env.example .env
  chmod 600 .env
  sed -i "s/^SHARED_TOKEN=\$/SHARED_TOKEN=$(openssl rand -hex 32 2>/dev/null || head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')/" .env
  sed -i "s/^LLM_GATEWAY_API_KEY=\$/LLM_GATEWAY_API_KEY=$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')/" .env
  log ".env を作った（$DIR/.env）"
fi

# env.example にあるキーで、環境変数として渡されたものだけ書き込む
set_kv() {
  key="$1"
  awk -v k="$key" 'BEGIN { v = ENVIRON[k]; done = 0 }
    $0 ~ "^" k "=" { print k "=" v; done = 1; next } { print }
    END { if (!done) print k "=" v }' .env > .env.tmp
  cat .env.tmp > .env && rm -f .env.tmp
}
for key in $(sed -n 's/^\([A-Z_][A-Z0-9_]*\)=.*/\1/p' env.example); do
  eval "isset=\${$key+x}"
  if [ -n "$isset" ]; then set_kv "$key"; log "$key を設定"; fi
done

# 4. 素材（VRM と .vrma）。デプロイキーが渡されたときだけ取る
if [ -n "${ASSETS_DEPLOY_KEY_FILE:-}" ]; then
  command -v git >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq git; }
  export GIT_SSH_COMMAND="ssh -i $ASSETS_DEPLOY_KEY_FILE -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new"
  if [ -d assets-repo/.git ]; then
    git -C assets-repo pull -q --ff-only
  else
    git clone -q --depth 1 git@github.com:ymat19/SrdCompanion-assets.git assets-repo
  fi
  if [ -n "${ASSETS_SUBDIR:-}" ]; then
    ASSETS_HOST_DIR="$DIR/assets-repo/$ASSETS_SUBDIR"; export ASSETS_HOST_DIR
    set_kv ASSETS_HOST_DIR
  fi
fi

grep -q '^ANIWAFFLE_API_KEY=.' .env || log "注意: ANIWAFFLE_API_KEY が空（TTS が動かない）"
grep -q '^CLAUDE_CODE_OAUTH_TOKEN=.' .env || grep -q '^LLM_API_KEY=.' .env || log "注意: CLAUDE_CODE_OAUTH_TOKEN が空（LLM が動かない）"

# 5. 起動
docker compose pull
docker compose up -d --remove-orphans
log "backend の起動を待つ"
i=0
PORT="$(sed -n 's/^BACKEND_PORT=//p' .env | grep . || echo 8080)"
until curl -fsS "http://127.0.0.1:$PORT/healthz" >/dev/null 2>&1; do
  i=$((i + 1)); [ "$i" -ge 60 ] && { docker compose logs --no-color --tail 50; echo "backend が起動しない" >&2; exit 1; }
  sleep 2
done
docker compose ps
log "完了。Unity アプリには http://<この LXC の IP>:$PORT と $DIR/.env の SHARED_TOKEN を設定する"
