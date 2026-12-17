#!/usr/bin/env bash
# バックエンド用ホストの中で root として実行する。何度実行してもよい。
set -euo pipefail

lib=/usr/local/lib/srdcompanion
key=/etc/srdcompanion/age-key.txt

for _ in $(seq 60); do
  ping -c1 -W2 deb.debian.org >/dev/null 2>&1 && break
  sleep 2
done
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y --no-install-recommends ca-certificates curl git age avahi-daemon libnss-mdns

# Docker は、Docker 社が提供する apt リポジトリから、バージョンを固定してインストールする（docs.docker.com の Debian へのインストール手順）。
# Debian の docker-compose（trixie は 2.26）は、シークレットのファイルを展開せずに渡す env_file の format: raw（Compose 2.30 から）を読めない。
docker_version=5:29.10.2-1~debian.13~trixie
compose_version=5.8.1-1~debian.13~trixie
buildx_version=0.39.1-1~debian.13~trixie
containerd_version=2.4.3-1~debian.13~trixie
conflicts=$(dpkg --get-selections docker.io docker-cli docker-compose docker-doc docker-buildx podman-docker containerd runc 2>/dev/null | cut -f1)
[ -z "$conflicts" ] || apt-get remove -y $conflicts
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc
chmod a+r /etc/apt/keyrings/docker.asc
cat > /etc/apt/sources.list.d/docker.sources <<EOF
Types: deb
URIs: https://download.docker.com/linux/debian
Suites: $(. /etc/os-release && echo "$VERSION_CODENAME")
Components: stable
Architectures: $(dpkg --print-architecture)
Signed-By: /etc/apt/keyrings/docker.asc
EOF
apt-get update
apt-get install -y --allow-downgrades "docker-ce=$docker_version" "docker-ce-cli=$docker_version" \
  "containerd.io=$containerd_version" "docker-buildx-plugin=$buildx_version" "docker-compose-plugin=$compose_version"

# シークレットを受け取るための鍵。create.sh が登録する vzdump のバックアップ（Proxmox の local）にも含まれるので、
# シークレットをローテーションするときは、この鍵も作り直す（docs/delivery.md の「ホストのバックアップ」）。
install -d -m 0700 /etc/srdcompanion
[ -f "$key" ] || age-keygen -o "$key" 2>/dev/null
chmod 0600 "$key"

systemctl enable --now docker avahi-daemon
install -m 0644 "$lib/srdcompanion-deploy.service" "$lib/srdcompanion-deploy.timer" /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now srdcompanion-deploy.timer

echo "このホストの公開鍵（deploy/host/age-recipient.txt に書いてコミットする）:"
age-keygen -y "$key"
