#!/bin/bash
# Proxmox ホスト（misc-ve）に SrdCompanion 用の LXC を作り、install.sh を実行する。初回の1回だけ使う。
# 何度実行してもよい（ホスト名 srdcompanion の CT があればそれを使う）。他の CT には触らない。
#   ssh root@misc-ve.local 'bash -s' < deploy/proxmox-create-lxc.sh
# 任意: CT_HOSTNAME CT_STORAGE CT_BRIDGE CT_CORES CT_MEMORY CT_DISK_GB CT_TEMPLATE_STORAGE
set -euo pipefail

HOST="${CT_HOSTNAME:-srdcompanion}"
BRIDGE="${CT_BRIDGE:-vmbr0}"
CORES="${CT_CORES:-2}"
MEMORY="${CT_MEMORY:-2048}"
DISK="${CT_DISK_GB:-16}"
log() { printf '[srdc-pve] %s\n' "$*"; }

CTID=$(pct list | awk -v h="$HOST" 'NR>1 && $NF==h {print $1}' | head -1)
if [ -z "$CTID" ]; then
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
    --net0 "name=eth0,bridge=$BRIDGE,ip=dhcp" \
    --onboot 1 --start 1
else
  log "既存の CT $CTID ($HOST) を使う"
  pct status "$CTID" | grep -q running || pct start "$CTID"
fi

for i in $(seq 1 60); do pct exec "$CTID" -- getent hosts github.com >/dev/null 2>&1 && break; sleep 2; done

log "install.sh を実行する"
pct exec "$CTID" -- bash -euc '
  export DEBIAN_FRONTEND=noninteractive
  command -v curl >/dev/null || { apt-get update -q && apt-get install -yq curl ca-certificates; }
  curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sh
'
IP=$(pct exec "$CTID" -- hostname -I | awk '{print $1}')
log "完了: CT $CTID $HOST IP=$IP（backend は http://$IP:8080）"
log "age 公開鍵: $(pct exec "$CTID" -- age-keygen -y /opt/srdcompanion/age.key)"
