#!/usr/bin/env bash
# バックエンド用ホストの中で root として実行する。何度実行してもよい。
set -euo pipefail

sops_version=3.12.2
lib=/usr/local/lib/srdcompanion

until ping -c1 -W2 deb.debian.org >/dev/null 2>&1; do sleep 2; done
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y --no-install-recommends \
  ca-certificates curl git docker.io docker-cli docker-compose avahi-daemon libnss-mdns

if [ "$(sops --version 2>/dev/null | awk 'NR==1{print $2}')" != "$sops_version" ]; then
  base=https://github.com/getsops/sops/releases/download/v$sops_version
  tmp=$(mktemp -d)
  curl -fsSL -o "$tmp/sops" "$base/sops-v$sops_version.linux.amd64"
  curl -fsSL -o "$tmp/sums" "$base/sops-v$sops_version.checksums.txt"
  (cd "$tmp" && grep " sops-v$sops_version.linux.amd64\$" sums | sed 's/ sops-v.*$/ sops/' | sha256sum -c -)
  install -m 0755 "$tmp/sops" /usr/local/bin/sops
  rm -rf "$tmp"
fi

chown -R root:root /etc/srdcompanion
chmod 0700 /etc/srdcompanion
chmod 0600 /etc/srdcompanion/*

systemctl enable --now docker avahi-daemon
install -m 0644 "$lib/srdcompanion-deploy.service" "$lib/srdcompanion-deploy.timer" /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now srdcompanion-deploy.timer
systemctl start srdcompanion-deploy.service
