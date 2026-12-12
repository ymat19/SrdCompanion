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
#   SRDC_SRC=/path/to/deploy         compose.yaml などをネットから取らずにこのディレクトリから使う（srdc-sync.sh が使う）
# 普段は srdc-sync.timer が20秒ごとにリポジトリの deploy/ を取り、変わっていれば secrets.enc.env を SOPS で復号して
# このスクリプトを実行する。secret は GitHub の secrets ワークフローが LXC の age 公開鍵宛てに暗号化してコミットする。
set -eu
# systemd から動くときは HOME が無い（git lfs などが失敗する）
: "${HOME:=/root}"; export HOME

DIR="${SRDC_DIR:-/opt/srdcompanion}"
REF="${SRDC_REF:-main}"
RAW="https://raw.githubusercontent.com/ymat19/SrdCompanion/$REF/deploy"

log() { printf '[srdc] %s\n' "$*"; }

[ "$(id -u)" = 0 ] || { echo "root で実行する" >&2; exit 1; }

# srdc-sync.timer と同時に動かない（srdc-sync.sh から呼ばれたときはロック済み）
mkdir -p "$DIR"
if [ -z "${SRDC_LOCKED:-}" ] && command -v flock >/dev/null 2>&1; then
  exec 9>"$DIR/.lock"
  flock 9
fi

# 1. Docker
if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
  log "Docker を入れる"
  command -v curl >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq curl ca-certificates; }
  curl -fsSL https://get.docker.com | sh
fi
systemctl enable --now docker >/dev/null 2>&1 || true

# 1a. LAN に srdcompanion.local の名前と _srdcompanion._tcp を出す（アプリが入力なしで見つけるため）
if ! command -v avahi-daemon >/dev/null 2>&1; then
  apt-get update -q && apt-get install -yq avahi-daemon
fi
sed -i -E 's/^#?host-name=.*/host-name=srdcompanion/' /etc/avahi/avahi-daemon.conf
cat > /etc/avahi/services/srdcompanion.service <<AVAHI
<?xml version="1.0" standalone='no'?>
<!DOCTYPE service-group SYSTEM "avahi-service.dtd">
<service-group>
  <name>SrdCompanion</name>
  <service><type>_srdcompanion._tcp</type><port>${BACKEND_PORT:-8080}</port></service>
</service-group>
AVAHI
systemctl enable avahi-daemon >/dev/null 2>&1 || true
systemctl restart avahi-daemon >/dev/null 2>&1 || true

# 1b. 復号と取り込みに使う道具（age、git、SOPS）
SOPS_VERSION="${SOPS_VERSION:-v3.12.2}"
if ! command -v age >/dev/null 2>&1 || ! command -v git >/dev/null 2>&1; then
  apt-get update -q && apt-get install -yq age git curl ca-certificates
fi
if ! command -v sops >/dev/null 2>&1; then
  t=$(mktemp -d)
  curl -fsSL -o "$t/sops-$SOPS_VERSION.linux.amd64" "https://github.com/getsops/sops/releases/download/$SOPS_VERSION/sops-$SOPS_VERSION.linux.amd64"
  curl -fsSL -o "$t/checksums.txt" "https://github.com/getsops/sops/releases/download/$SOPS_VERSION/sops-$SOPS_VERSION.checksums.txt"
  (cd "$t" && grep " sops-$SOPS_VERSION.linux.amd64\$" checksums.txt | sha256sum -c -)
  install -m 755 "$t/sops-$SOPS_VERSION.linux.amd64" /usr/local/bin/sops
  rm -rf "$t"
  log "sops $SOPS_VERSION を入れた"
fi

# 2. compose と env の雛形
mkdir -p "$DIR/assets"
cd "$DIR"
for f in compose.yaml env.example srdc-sync.sh; do
  if [ -n "${SRDC_SRC:-}" ]; then
    cp "$SRDC_SRC/$f" "$f"
  else
    curl -fsSL "$RAW/$f" -o "$f"
  fi
done
chmod 755 srdc-sync.sh

# 2b. secret の復号鍵（この LXC の中にだけある）。公開鍵はリポジトリの deploy/lxc-age.pub に置く
if [ ! -f age.key ]; then
  (umask 077; age-keygen -o age.key 2>/dev/null)
  log "age の鍵を作った"
fi
log "age 公開鍵（deploy/lxc-age.pub に置く）: $(age-keygen -y age.key)"

# 2c. 取り込みタイマー（20秒ごとに srdc-sync.sh。変わっていなければ git ls-remote と GHCR への HEAD だけで終わる）
# 中身が変わっていたら書き直す（既存の LXC の5分タイマーもこれで置き換わる）
if [ -d /run/systemd/system ]; then
  unit_tmp=$(mktemp -d)
  cat > "$unit_tmp/srdc-sync.service" <<UNIT
[Unit]
Description=SrdCompanion: pull deploy/ from GitHub, decrypt secrets with SOPS, apply
Wants=network-online.target
After=network-online.target docker.service
[Service]
Type=oneshot
Environment=SRDC_DIR=$DIR
Environment=HOME=/root
ExecStart=$DIR/srdc-sync.sh
UNIT
  cat > "$unit_tmp/srdc-sync.timer" <<UNIT
[Unit]
Description=SrdCompanion sync every 20 seconds
[Timer]
OnBootSec=30s
OnUnitActiveSec=20s
AccuracySec=1s
[Install]
WantedBy=timers.target
UNIT
  units_changed=0
  for u in srdc-sync.service srdc-sync.timer; do
    if ! cmp -s "$unit_tmp/$u" "/etc/systemd/system/$u"; then
      cp "$unit_tmp/$u" "/etc/systemd/system/$u"; units_changed=1
    fi
  done
  rm -rf "$unit_tmp"
  if [ "$units_changed" = 1 ]; then
    systemctl daemon-reload
    systemctl enable srdc-sync.timer >/dev/null 2>&1
    # srdc-sync.service の中から呼ばれていても、タイマーの再起動は自分を止めない
    systemctl restart srdc-sync.timer
    log "srdc-sync.timer を更新した（20秒ごと）"
  fi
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

# 声とモデルはリポジトリで決める。環境変数で渡されなければ env.example の値に揃える
for key in WAFFLE_VOICE_ID WAFFLE_MODEL; do
  eval "isset=\${$key+x}"
  [ -n "$isset" ] && continue
  val="$(sed -n "s/^$key=//p" env.example)"
  [ -n "$val" ] || continue
  if ! grep -qx "$key=$val" .env; then
    eval "$key=\$val"; export "$key"; set_kv "$key"; log "$key を $val にした"
  fi
done

# 4. 素材（VRM と .vrma）。ymat19/SrdCompanion-assets を読み取り専用のデプロイキーで取る
#    vrm/IMERIS.vrm（LFS）と motions/VRMA_*.vrma をそのまま /assets としてマウントする
#    キーが無ければ作って公開鍵を表示する。GitHub に登録されるまでは素材なしで起動する
ASSETS_REPO="${ASSETS_REPO:-git@github.com:ymat19/SrdCompanion-assets.git}"
KEY="${ASSETS_DEPLOY_KEY_FILE:-$DIR/assets_deploy_key}"
if [ "${SRDC_SKIP_ASSETS:-}" != 1 ]; then
  missing=""
  for c in git git-lfs ssh ssh-keygen; do command -v "$c" >/dev/null 2>&1 || missing=1; done
  [ -z "$missing" ] || { apt-get update -q && apt-get install -yq git git-lfs openssh-client; }
  if [ -n "${ASSETS_DEPLOY_KEY:-}" ]; then
    # 秘密鍵の中身を環境変数で渡されたとき
    umask 077; printf '%s\n' "$ASSETS_DEPLOY_KEY" > "$KEY"; umask 022
    # 隣の .pub が古い鍵のままだと ssh が食い違う公開鍵を出して拒否されるので作り直す
    ssh-keygen -y -f "$KEY" > "$KEY.pub"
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
      git clone -q --depth 1 --no-checkout "$ASSETS_REPO" assets-repo
    fi
    # バックエンドが配るのは身振り（motions/*.vrma）だけ。アバターはアプリにビルド時に入るので、VRM は LXC に置かない
    git -C assets-repo sparse-checkout set --no-cone /motions/ /LICENSES.md
    git -C assets-repo checkout -q
    git -C assets-repo lfs pull --include "motions/*"
    sed -i '/^VRM_FILE=/d' .env
    ASSETS_HOST_DIR="$DIR/assets-repo"; export ASSETS_HOST_DIR; set_kv ASSETS_HOST_DIR
    log "素材（身振り）を取った（$ASSETS_HOST_DIR）"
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
