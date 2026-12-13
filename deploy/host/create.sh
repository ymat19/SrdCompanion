#!/usr/bin/env bash
# 開発機から実行し、Proxmox に自宅のバックエンド用ホスト（LXC）を作って仕上げる。
# 使い方: deploy/host/create.sh <Proxmox の ssh 先> <VMID> <ホスト名>
# 前提: 開発機に ~/.config/sops/age/keys.txt と deploy/secrets.enc.env がある（別の場所なら SECRETS_ENC_ENV で渡す）。
# 既にある VMID なら作成を飛ばし、鍵とスクリプトの配置と仕上げだけをやり直す。
set -euo pipefail

pve=$1 vmid=$2 name=$3
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
secrets=${SECRETS_ENC_ENV:-$repo/deploy/secrets.enc.env}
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
ssh "$pve" pct exec "$vmid" -- mkdir -p /etc/srdcompanion /usr/local/lib/srdcompanion
push "$HOME/.config/sops/age/keys.txt" /etc/srdcompanion/age-keys.txt 0600
push "$secrets" /etc/srdcompanion/secrets.enc.env 0600
for f in setup.sh deploy.sh srdcompanion-deploy.service srdcompanion-deploy.timer; do
  push "$here/$f" "/usr/local/lib/srdcompanion/$f" 0755
done
ssh "$pve" pct exec "$vmid" -- /usr/local/lib/srdcompanion/setup.sh
