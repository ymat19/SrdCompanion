#!/usr/bin/env bash
# 同じ run の別ジョブが上げる成果物を待って受け取り、受け取ったらすぐ消す。
# 使い方: receive-artifact.sh <成果物名> <上げるジョブ名> <展開先>
# actions/download-artifact は上がっていない成果物を待てないので、API で待つ。上げるジョブが失敗したら止まる。
set -euo pipefail
artifact=$1 producer=$2 dest=$3
api="repos/$GITHUB_REPOSITORY/actions/runs/$GITHUB_RUN_ID"
while :; do
  id=$(gh api "$api/artifacts" -q ".artifacts[] | select(.name == \"$artifact\") | .id")
  [ -n "$id" ] && break
  state=$(gh api "$api/jobs" -q ".jobs[] | select(.name == \"$producer\") | .conclusion")
  case "$state" in failure|cancelled|timed_out) echo "$producer ジョブが $state" >&2; exit 1;; esac
  sleep 5
done
gh api "repos/$GITHUB_REPOSITORY/actions/artifacts/$id/zip" > "$RUNNER_TEMP/$artifact.zip"
# 暗号化してあっても、ライセンス素材を含む成果物は公開リポジトリに残さない。
gh api -X DELETE "repos/$GITHUB_REPOSITORY/actions/artifacts/$id"
mkdir -p "$dest"
unzip -q -o "$RUNNER_TEMP/$artifact.zip" -d "$dest"
rm "$RUNNER_TEMP/$artifact.zip"
