#!/usr/bin/env bash
# 体の動きに使う非公開アセットを Unity プロジェクトに展開する（リポジトリには入れない）。
# 使い方: bash ci/import-motion-assets.sh <非公開リポジトリのチェックアウト> <unity プロジェクト>
#  - Final IK            → Assets/Plugins/RootMotion
#  - Anime Girl Idle     → Assets/AnimeGirlIdleAnimations（サンプルシーンは除く）
# 待機モーションは ChatdollKit の AGIA.controller（Assets/ChatdollKit/Demo）が GUID で参照する。
set -euo pipefail
ASSETS="${1:?private assets dir}"
PROJECT="${2:?unity project dir}"
HERE="$(cd "$(dirname "$0")" && pwd)"

import() {
  local pkg="$1"; shift
  if [[ -f "$pkg" ]]; then
    python3 "$HERE/import_unitypackage.py" "$pkg" "$PROJECT" "$@"
  else
    echo "::warning::$(basename "$pkg") が無いので飛ばす"
  fi
}

# デモのスクリプトはエディタ拡張から参照されるので除かない（シーンはビルドに入らない）
import "$ASSETS/asset-store/FinalIK.unitypackage"
import "$ASSETS/asset-store/AnimeGirlIdleAnimations.unitypackage" \
  --exclude Assets/AnimeGirlIdleAnimations/Scene
