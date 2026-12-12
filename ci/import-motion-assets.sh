#!/usr/bin/env bash
# 体の動きに使う非公開アセットを Unity プロジェクトに展開する（リポジトリには入れない）。
# 使い方: bash ci/import-motion-assets.sh <非公開リポジトリのチェックアウト> <unity プロジェクト>
#  - Anime Girl Idle Animations → Assets/AnimeGirlIdleAnimations（サンプルシーンは除く）
#  - Final IK → Assets/Plugins/RootMotion（視線）
# ChatdollKit の AGIA.controller（Assets/ChatdollKit/Demo）がこのクリップを GUID で参照するので、無ければ止める。
set -euo pipefail
ASSETS="${1:?private assets dir}"
PROJECT="${2:?unity project dir}"
HERE="$(cd "$(dirname "$0")" && pwd)"

python3 "$HERE/import_unitypackage.py" "$ASSETS/asset-store/AnimeGirlIdleAnimations.unitypackage" "$PROJECT" \
  --exclude Assets/AnimeGirlIdleAnimations/Scene
# 視線: Final IK（LookAtIK と LookAtController）→ Assets/Plugins/RootMotion。BuildIOS がアバターに付けるので、無ければ止める。
# デモのスクリプトはエディタ拡張から参照されるので除かない（シーンはビルドに入らない）
python3 "$HERE/import_unitypackage.py" "$ASSETS/asset-store/FinalIK.unitypackage" "$PROJECT"
