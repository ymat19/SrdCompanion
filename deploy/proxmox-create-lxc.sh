#!/bin/bash
# Proxmox ホスト（misc-ve）で、SrdCompanion 用の LXC を作り、Docker と GitHub Actions のセルフホストランナーを入れる。
# 何度実行してもよい（ホスト名 srdcompanion の CT があればそれを使う）。Proxmox の root で実行する。
#   ssh root@misc-ve.local "RUNNER_TOKEN=<登録トークン> bash -s" < deploy/proxmox-create-lxc.sh
# RUNNER_TOKEN は gh api -X POST repos/ymat19/SrdCompanion/actions/runners/registration-token --jq .token（1時間有効）。
# 任意: CT_HOSTNAME CT_STORAGE CT_BRIDGE CT_CORES CT_MEMORY CT_DISK_GB CT_TEMPLATE_STORAGE
set -euo pipefail

HOST="${CT_HOSTNAME:-srdcompanion}"
BRIDGE="${CT_BRIDGE:-vmbr0}"
CORES="${CT_CORES:-2}"
MEMORY="${CT_MEMORY:-2048}"
DISK="${CT_DISK_GB:-16}"
REPO_URL=https://github.com/ymat19/SrdCompanion
RUNNER_LABELS=srdc-lxc
RUNNER_VERSION="${RUNNER_VERSION:-}"

log() { printf '[srdc-pve] %s\n' "$*"; }

# 既存の CT を探す
CTID=$(pct list | awk -v h="$HOST" 'NR>1 && $NF==h {print $1}' | head -1)

if [ -z "$CTID" ]; then
  # テンプレートとストレージを決める
  TSTORE="${CT_TEMPLATE_STORAGE:-$(pvesm status -content vztmpl | awk 'NR>1 && $3=="active" {print $1; exit}')}"
  STORE="${CT_STORAGE:-$(pvesm status -content rootdir | awk 'NR>1 && $3=="active" {print $1; exit}')}"
  [ -n "$TSTORE" ] && [ -n "$STORE" ] || { echo "テンプレート用かルートディスク用のストレージが見つからない" >&2; exit 1; }
  pveam update >/dev/null
  TEMPLATE=$(pveam available --section system | awk '{print $2}' | grep -E '^debian-12-standard_.*_amd64' | sort -V | tail -1)
  [ -n "$TEMPLATE" ] || { echo "Debian 12 テンプレートが見つからない" >&2; exit 1; }
  pveam list "$TSTORE" | grep -q "$TEMPLATE" || pveam download "$TSTORE" "$TEMPLATE"
  CTID=$(pvesh get /cluster/nextid)
  log "CT $CTID ($HOST) を作る: $TEMPLATE on $STORE"
  pct create "$CTID" "$TSTORE:vztmpl/$TEMPLATE" \
    --hostname "$HOST" --unprivileged 1 --features nesting=1,keyctl=1 \
    --cores "$CORES" --memory "$MEMORY" --swap 512 \
    --rootfs "$STORE:$DISK" \
    --net0 "name=eth0,bridge=$BRIDGE,ip=dhcp,ip6=auto" \
    --onboot 1 --start 1
else
  log "既存の CT $CTID ($HOST) を使う"
  pct set "$CTID" --features nesting=1,keyctl=1 --onboot 1
  pct status "$CTID" | grep -q running || pct start "$CTID"
fi

# ネットワークが上がるまで待つ
for i in $(seq 1 60); do pct exec "$CTID" -- getent hosts github.com >/dev/null 2>&1 && break; sleep 2; done

log "パッケージ、Docker を入れる"
pct exec "$CTID" -- bash -euc '
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -q
  apt-get install -yq curl ca-certificates git git-lfs openssh-client jq avahi-daemon >/dev/null
  command -v docker >/dev/null || curl -fsSL https://get.docker.com | sh
  systemctl enable --now docker
  id runner >/dev/null 2>&1 || useradd -m -s /bin/bash runner
  usermod -aG docker runner
  mkdir -p /opt/srdcompanion && chown runner:runner /opt/srdcompanion
'

if pct exec "$CTID" -- test -f /home/runner/actions-runner/.runner; then
  log "ランナーは登録済み"
else
  [ -n "${RUNNER_TOKEN:-}" ] || { echo "RUNNER_TOKEN が要る" >&2; exit 1; }
  log "GitHub Actions ランナーを入れて登録する"
  pct exec "$CTID" -- env RUNNER_TOKEN="$RUNNER_TOKEN" RUNNER_VERSION="$RUNNER_VERSION" REPO_URL="$REPO_URL" LABELS="$RUNNER_LABELS" NAME="$HOST" bash -euc '
    v="${RUNNER_VERSION:-$(curl -fsSL https://api.github.com/repos/actions/runner/releases/latest | jq -r .tag_name | sed s/^v//)}"
    su - runner -c "mkdir -p ~/actions-runner && cd ~/actions-runner && curl -fsSL -o r.tgz https://github.com/actions/runner/releases/download/v$v/actions-runner-linux-x64-$v.tar.gz && tar xzf r.tgz && rm r.tgz"
    su - runner -c "cd ~/actions-runner && ./config.sh --unattended --url $REPO_URL --token $RUNNER_TOKEN --name $NAME --labels $LABELS --replace"
    cd /home/runner/actions-runner && ./svc.sh install runner && ./svc.sh start
  '
fi

IP=$(pct exec "$CTID" -- hostname -I | awk '{print $1}')
log "完了: CT $CTID $HOST IP=$IP（backend は http://$IP:8080）"
