#!/bin/sh
# 自宅 LXC に backend と llm-gateway を入れる（何度実行してもよい）。root で実行する。
#   curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sudo -E sh
# 秘密情報は環境変数で渡す。渡したものだけ .env に書き込み、渡さなかったものは既存の値を残す。
#   ANIWAFFLE_API_KEY, CLAUDE_CODE_OAUTH_TOKEN, SHARED_TOKEN, LLM_* など env.example にあるキー
# 任意:
#   SRDC_DIR=/opt/srdcompanion       置き場所
#   SRDC_REF=main                    取得する compose のブランチ
#   ASSETS_DEPLOY_KEY_FILE=/path     ymat19/SrdCompanion-assets のデプロイキー（既定: $SRDC_DIR/assets_deploy_key、無ければ作る）
#   ASSETS_DEPLOY_KEY="$(cat key)"   デプロイキーの秘密鍵を中身で渡すとき（CI の ASSETS_REPO_SSH_KEY と同じものでよい）
#   SRDC_SKIP_ASSETS=1               素材を扱わない
#   SRDC_SRC=/path/to/deploy         compose.yaml と env.example をネットから取らずにこのディレクトリから使う
# root でなくても、docker が使えて SRDC_DIR に書ければ動く（LXC 内のセルフホストランナーから実行する場合）。
set -eu

DIR="${SRDC_DIR:-/opt/srdcompanion}"
REF="${SRDC_REF:-main}"
RAW="https://raw.githubusercontent.com/ymat19/SrdCompanion/$REF/deploy"

log() { printf '[srdc] %s\n' "$*"; }

# 1. Docker
if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
  [ "$(id -u)" = 0 ] || { echo "Docker が無い。root で実行する" >&2; exit 1; }
  log "Docker を入れる"
  command -v curl >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq curl ca-certificates; }
  curl -fsSL https://get.docker.com | sh
fi
[ "$(id -u)" != 0 ] || systemctl enable --now docker >/dev/null 2>&1 || true

# 2. compose と env の雛形
mkdir -p "$DIR/assets"
cd "$DIR"
if [ -n "${SRDC_SRC:-}" ]; then
  cp "$SRDC_SRC/compose.yaml" "$SRDC_SRC/env.example" .
else
  curl -fsSL "$RAW/compose.yaml" -o compose.yaml
  curl -fsSL "$RAW/env.example" -o env.example
fi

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

# 4. 素材（VRM と .vrma）。ymat19/SrdCompanion-assets を読み取り専用のデプロイキーで取る
#    vrm/IMERIS.vrm（LFS）と motions/VRMA_*.vrma をそのまま /assets としてマウントする
#    キーが無ければ作って公開鍵を表示する。GitHub に登録されるまでは素材なしで起動する
ASSETS_REPO="${ASSETS_REPO:-git@github.com:ymat19/SrdCompanion-assets.git}"
KEY="${ASSETS_DEPLOY_KEY_FILE:-$DIR/assets_deploy_key}"
if [ "${SRDC_SKIP_ASSETS:-}" != 1 ]; then
  missing=""
  for c in git git-lfs ssh ssh-keygen; do command -v "$c" >/dev/null 2>&1 || missing=1; done
  if [ -n "$missing" ]; then
    [ "$(id -u)" = 0 ] || { echo "git、git-lfs、ssh が要る（root で入れる）" >&2; exit 1; }
    apt-get update -q && apt-get install -yq git git-lfs openssh-client
  fi
  if [ -n "${ASSETS_DEPLOY_KEY:-}" ]; then
    # 秘密鍵の中身を環境変数で渡されたとき
    umask 077; printf '%s\n' "$ASSETS_DEPLOY_KEY" > "$KEY"; umask 022
  elif [ ! -f "$KEY" ]; then
    ssh-keygen -q -t ed25519 -N '' -C "srdcompanion-lxc" -f "$KEY"
    log "素材リポジトリ用のデプロイキーを作った: $KEY"
  fi
  chmod 600 "$KEY"
  export GIT_SSH_COMMAND="ssh -i $KEY -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new"
  if git ls-remote -q "$ASSETS_REPO" HEAD >/dev/null 2>&1; then
    git lfs install --skip-repo >/dev/null
    if [ -d assets-repo/.git ]; then
      git -C assets-repo pull -q --ff-only
    else
      git clone -q --depth 1 "$ASSETS_REPO" assets-repo
    fi
    git -C assets-repo lfs pull
    ASSETS_HOST_DIR="$DIR/assets-repo"; export ASSETS_HOST_DIR; set_kv ASSETS_HOST_DIR
    VRM_FILE="${VRM_FILE:-vrm/IMERIS.vrm}"; export VRM_FILE; set_kv VRM_FILE
    log "素材を取った（$ASSETS_HOST_DIR、VRM_FILE=$VRM_FILE）"
  else
    log "素材リポジトリに届かない。次の公開鍵を ymat19/SrdCompanion-assets の Deploy keys に読み取り専用で登録し、install.sh をもう一度実行する"
    log "  https://github.com/ymat19/SrdCompanion-assets/settings/keys/new"
    cat "$KEY.pub" 2>/dev/null || ssh-keygen -y -f "$KEY"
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
