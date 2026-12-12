#!/bin/sh
# 移行専用（doco-cd への切り替えを確認したら次の PR で消す）。
# 稼働中の LXC の古い srdc-sync.sh が、新しい deploy/ を取ってこのファイルを root で実行する。
# secrets.enc.env に SHARED_TOKEN が入った後（srdc-sync.sh が復号して環境変数にしている）だけ、bootstrap.sh で doco-cd に移る。
# bootstrap.sh が srdc-sync.timer と古いファイルを片付ける。
set -eu
[ -n "${SHARED_TOKEN:-}" ] || { echo "[srdc] secrets.enc.env に SHARED_TOKEN がまだ無い。待つ"; exit 0; }
sh "$SRDC_SRC/bootstrap.sh"
# 呼び出し元の srdc-sync.sh が終わった後に書く状態ファイルを消す
systemd-run --quiet --on-active=2min --unit=srdc-sync-cleanup rm -f /opt/srdcompanion/.sync-state /opt/srdcompanion/.sync-fingerprint /opt/srdcompanion/.lock || true
