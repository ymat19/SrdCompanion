#!/usr/bin/env bash
# ローカルマシンから実行し、Proxmox に自宅のバックエンド用ホスト（LXC）を作って仕上げる。
# 使い方: deploy/host/create.sh <Proxmox の ssh 先> <VMID> <ホスト名>
# 既にある VMID なら作成を飛ばし、スクリプトの配置と仕上げだけをやり直す。
# シークレットはローカルマシンから写さない。setup.sh が表示するホストの公開鍵を deploy/host/age-recipient.txt に書いて
# main に push すると、backend-secrets.yml がその鍵あての暗号文を作り、ホストが自分で取りに行く。
set -euo pipefail

pve=$1 vmid=$2 name=$3
here=$(cd "$(dirname "$0")" && pwd)
template=debian-13-standard_13.6-1_amd64.tar.zst

# ip6 を指定しないのは、別の機器が使用中のアドレスを DHCPv6 サーバーが割り当てると、アドレスの更新のときに avahi が名前の衝突と判断し、
# <ホスト名>.local でアプリから接続できなくなるため。ip6=auto でも、ifupdown2 が DHCPv6 のクライアントを起動する。IPv6 のアドレスは、
# 指定が無くても、カーネルが SLAAC で付ける。
if ! ssh "$pve" pct status "$vmid" >/dev/null 2>&1; then
  ssh "$pve" "pveam list local | grep -q $template || pveam download local $template"
  ssh "$pve" pct create "$vmid" "local:vztmpl/$template" \
    --hostname "$name" --cores 2 --memory 2048 --swap 512 \
    --rootfs local-lvm:16 --net0 name=eth0,bridge=vmbr0,ip=dhcp \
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

# ホストを作り直しても会話の履歴とセッションを戻せるよう、Proxmox の vzdump で LXC を毎日バックアップする。
# ホストの作成と setup.sh が済んでから登録するので、ここで失敗しても、ホストはそのまま使える。
# 何が入り、何世代残るかは docs/delivery.md の「ホストのバックアップ」。
echo "バックアップのジョブを確認する"
ssh "$pve" bash -s -- "$vmid" <<'REMOTE'
set -euo pipefail
export vmid=$1
node=$(hostname -s)
# pvesh の JSON は、Proxmox に標準で入っている perl の JSON::PP で読む（$d が JSON）。
pick() { perl -MJSON::PP -0777 -ne "\$d = decode_json(\$_); $1"; }
# pvesh の失敗を「無い」と取り違えないよう、JSON を先に変数に取る（失敗すれば set -e で止まる）。
storages=$(pvesh get "/nodes/$node/storage" --content backup --output-format json)
jobs=$(pvesh get /cluster/backup --output-format json)
if ! pick 'exit !grep { $_->{storage} eq "local" } @$d' <<< "$storages"; then
  echo "ストレージ local に backup のコンテンツが無いので、バックアップのジョブを登録しない" >&2
  exit 1
fi
if pick 'exit !grep { $_->{all} || grep { $_ eq $ENV{vmid} } split /,/, ($_->{vmid} // "") } @$d' <<< "$jobs"; then
  echo "VMID $vmid を含むバックアップのジョブが既にあるので、登録しない"
  exit 0
fi
avail=$(pvesh get "/nodes/$node/storage/local/status" --output-format json | pick 'print $d->{avail}')
used=$(pvesh get "/nodes/$node/lxc/$vmid/status/current" --output-format json | pick 'print $d->{disk}')
# local が Proxmox 本体のルートと同じファイルシステムかを、実行した人が判断できるように出す。
df -h /var/lib/vz /
echo "local の空き: $avail バイト、LXC の rootfs の使用量: $used バイト"
# API の avail と disk は省略されうる。値が無いまま比べると、[ がエラーになって登録へ進むので、整数でなければ止める。
if ! [[ $avail =~ ^[0-9]+$ && $used =~ ^[0-9]+$ ]]; then
  echo "pvesh から local の空きか rootfs の使用量を読めなかった。バックアップのジョブは登録しない" >&2
  exit 1
fi
# 残す 3 つと、作成中の 1 つの分。
if [ "$avail" -lt $((used * 4)) ]; then
  echo "local の空きが足りないので、バックアップのジョブを登録しない（rootfs の使用量の 4 倍が要る）" >&2
  exit 1
fi
# mode と compress は vzdump と Web UI の Backup Job の既定値、schedule と keep-last は Proxmox に既定値が無い。
pvesh create /cluster/backup --vmid "$vmid" --storage local --mode snapshot --compress zstd \
  --schedule 04:00 --prune-backups keep-last=3 --enabled 1 --comment "srdcompanion $vmid"
echo "バックアップのジョブを登録した（毎日 04:00、local に 3 つ残す）"
REMOTE
