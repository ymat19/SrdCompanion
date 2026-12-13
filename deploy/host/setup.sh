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
apt-get install -y --no-install-recommends \
  ca-certificates curl git age docker.io docker-cli docker-compose avahi-daemon libnss-mdns

# 秘密を受け取るための鍵。秘密鍵はこのホストの外に出さない。
install -d -m 0700 /etc/srdcompanion
[ -f "$key" ] || age-keygen -o "$key" 2>/dev/null
chmod 0600 "$key"

systemctl enable --now docker avahi-daemon
install -m 0644 "$lib/srdcompanion-deploy.service" "$lib/srdcompanion-deploy.timer" /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now srdcompanion-deploy.timer

echo "このホストの公開鍵（deploy/host/age-recipient.txt に入れてコミットする）:"
age-keygen -y "$key"
