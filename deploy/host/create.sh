#!/usr/bin/env bash
# ローカルマシンから実行し、Proxmox に自宅のバックエンド用ホスト（LXC）を作って仕上げる。
# 使い方: deploy/host/create.sh <Proxmox の ssh 先> <VMID> <ホスト名>
# 既にある VMID なら作成を飛ばし、スクリプトの配置と仕上げだけをやり直す。
# シークレットはローカルマシンから写さない。最後に表示されるホストの公開鍵を deploy/host/age-recipient.txt に書いて
# main に push すると、backend-secrets.yml がその鍵あての暗号文を作り、ホストが自分で取りに行く。
set -euo pipefail

pve=$1 vmid=$2 name=$3
here=$(cd "$(dirname "$0")" && pwd)
template=debian-13-standard_13.6-1_amd64.tar.zst

if ! ssh "$pve" pct status "$vmid" >/dev/null 2>&1; then
  ssh "$pve" "pveam list local | grep -q $template || pveam download local $template"
  ssh "$pve" pct create "$vmid" "local:vztmpl/$template" \
    --hostname "$name" --cores 2 --memory 2048 --swap 512 \
    --rootfs local-lvm:16 --net0 name=eth0,bridge=vmbr0,ip=dhcp,ip6=dhcp \
    --unprivileged 1 --features nesting=1,keyctl=1 --onboot 1 --ostype debian
  ssh "$pve" pct start "$vmid"
fi

push() { # push <ローカルのファイル> <コンテナ内のパス> <mode>
  scp -q "$1" "$pve:/tmp/srdc-push"
  ssh "$pve" "pct push $vmid /tmp/srdc-push '$2' --perms $3 && rm /tmp/srdc-push"
}
ssh "$pve" pct exec "$vmid" -- mkdir -p /usr/local/lib/srdcompanion
for f in setup.sh deploy.sh srdcompanion-deploy.service srdcompanion-deploy.timer; do
  push "$here/$f" "/usr/local/lib/srdcompanion/$f" 0755
done
ssh "$pve" pct exec "$vmid" -- /usr/local/lib/srdcompanion/setup.sh
