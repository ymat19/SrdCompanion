#!/bin/sh
# LXC の初期構築（1回だけ。proxmox-create-lxc.sh が CT の中で実行する）。root で実行する。
#   Docker、avahi（srdcompanion.local と _srdcompanion._tcp）、age 鍵、doco-cd の bootstrap。
# その後の反映はすべて doco-cd が deploy ブランチ（main + 固定 + 暗号化した secret）から行う（.doco-cd.yml）。このスクリプトは日々の反映には使わない。
# 公式手順: https://doco.cd/latest/Getting-Started/#option-a-self-updating-install
set -eu
REPO_URL="https://github.com/ymat19/SrdCompanion.git"
RAW="https://raw.githubusercontent.com/ymat19/SrdCompanion/main"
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
if [ "$(curl -fsSL "$RAW/deploy/lxc-age.pub" | tr -d ' \n')" != "$PUB" ]; then
  log "deploy/lxc-age.pub と違う。この公開鍵を deploy/lxc-age.pub にコミットすると secrets ワークフローが暗号化し直し、doco-cd が反映する"
fi

# doco-cd の bootstrap（ホストごとに1回だけ。以後 doco-cd が自分を含めて deploy ブランチから反映する）
if docker ps -a --filter label=com.docker.compose.project=doco-cd -q | grep -q .; then
  log "doco-cd は既にある。bootstrap しない"
else
  IMAGE=$(curl -fsSL "$RAW/deploy/doco-cd/compose.yaml" | sed -n 's/^ *image: *\(ghcr.io\/kimdre\/doco-cd:[^@ ]*\).*/\1/p')
  [ -n "$IMAGE" ]
  docker volume create doco-cd_data >/dev/null
  docker run --rm \
    -v /var/run/docker.sock:/var/run/docker.sock \
    -v doco-cd_data:/data \
    -v "$DIR/age.key:/run/secrets/sops_age_key:ro" \
    -e SOPS_AGE_KEY_FILE=/run/secrets/sops_age_key \
    -e SELF_UPDATE_ENABLED=true \
    -e POLL_CONFIG="- url: $REPO_URL
  reference: deploy" \
    "$IMAGE" apply-self --bootstrap
fi

docker ps --format '{{.Names}}\t{{.Status}}'
