#!/bin/sh
# LXC の初期構築（1回だけ。proxmox-create-lxc.sh が CT の中で実行する）。root で実行する。
#   Docker、avahi（srdcompanion.local と _srdcompanion._tcp）、age 鍵、doco-cd の bootstrap。
# その後の反映はすべて doco-cd が main から行う（.doco-cd.yml）。このスクリプトは日々の反映には使わない。
# 公式手順: https://doco.cd/latest/Getting-Started/#option-a-self-updating-install
set -eu
REPO_URL="https://github.com/ymat19/SrdCompanion.git"
RAW="https://raw.githubusercontent.com/ymat19/SrdCompanion/main"
# deploy/ のチェックアウトがあればそこから読む（無ければ main から取る）
SRC="${SRDC_SRC:-}"
fetch() { if [ -n "$SRC" ]; then cat "$SRC/$1"; else curl -fsSL "$RAW/deploy/$1"; fi; }
DIR=/opt/srdcompanion
export DEBIAN_FRONTEND=noninteractive
log() { printf '[srdc-bootstrap] %s\n' "$*"; }

[ "$(id -u)" = 0 ] || { echo "root で実行する" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq curl ca-certificates; }

# Docker（公式の導入スクリプト）
if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
  curl -fsSL https://get.docker.com | sh
fi
systemctl enable --now docker >/dev/null

# アプリが入力なしで見つけるため、LAN に srdcompanion.local と _srdcompanion._tcp を出す
command -v avahi-daemon >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq avahi-daemon; }
sed -i -E 's/^#?host-name=.*/host-name=srdcompanion/' /etc/avahi/avahi-daemon.conf
cat > /etc/avahi/services/srdcompanion.service <<'AVAHI'
<?xml version="1.0" standalone='no'?>
<!DOCTYPE service-group SYSTEM "avahi-service.dtd">
<service-group>
  <name>SrdCompanion</name>
  <service><type>_srdcompanion._tcp</type><port>8080</port></service>
</service-group>
AVAHI
systemctl enable avahi-daemon >/dev/null
systemctl restart avahi-daemon

# SOPS の復号鍵（この LXC の中にだけある）。公開鍵は deploy/lxc-age.pub としてコミットする
mkdir -p "$DIR"
command -v age-keygen >/dev/null 2>&1 || { apt-get update -q && apt-get install -yq age; }
[ -f "$DIR/age.key" ] || (umask 077; age-keygen -o "$DIR/age.key" 2>/dev/null)
PUB=$(age-keygen -y "$DIR/age.key")
log "age 公開鍵: $PUB"
if [ "$(fetch lxc-age.pub | tr -d ' \n')" != "$PUB" ]; then
  log "deploy/lxc-age.pub と違う。この公開鍵を deploy/lxc-age.pub にコミットすると secrets ワークフローが暗号化し直し、doco-cd が反映する"
fi

# doco-cd の bootstrap（ホストごとに1回だけ。以後 doco-cd が自分を含めて main から反映する）
if docker ps -a --filter label=com.docker.compose.project=doco-cd -q | grep -q .; then
  log "doco-cd は既にある。bootstrap しない"
else
  IMAGE=$(fetch doco-cd/compose.yaml | sed -n 's/^ *image: *\(ghcr.io\/kimdre\/doco-cd:[^@ ]*\).*/\1/p')
  [ -n "$IMAGE" ]
  docker volume create doco-cd_data >/dev/null
  docker run --rm \
    -v /var/run/docker.sock:/var/run/docker.sock \
    -v doco-cd_data:/data \
    -v "$DIR/age.key:/run/secrets/sops_age_key:ro" \
    -e SOPS_AGE_KEY_FILE=/run/secrets/sops_age_key \
    -e SELF_UPDATE_ENABLED=true \
    -e POLL_CONFIG="- url: $REPO_URL
  reference: main" \
    "$IMAGE" apply-self --bootstrap
fi

# 以前の自作の同期（srdc-sync.timer、install.sh）の片付け。age.key は残す
if [ -d /run/systemd/system ]; then
  systemctl disable --now srdc-sync.timer >/dev/null 2>&1 || true
  rm -rf /etc/systemd/system/srdc-sync.timer /etc/systemd/system/srdc-sync.service /etc/systemd/system/srdc-sync.service.d
  systemctl daemon-reload
fi
(cd "$DIR" && rm -rf .env .env.tmp env.example compose.yaml srdc-sync.sh install.sh repo assets-repo assets assets_deploy_key assets_deploy_key.pub .sync-state .sync-fingerprint)
# 古いイメージ（latest）を消す
docker image prune -af >/dev/null 2>&1 || true
docker ps --format '{{.Names}}\t{{.Status}}'
