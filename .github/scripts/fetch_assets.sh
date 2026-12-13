#!/usr/bin/env bash
# 素材リポジトリから、ビルドに要るライセンス素材だけを app/ に写す。写した先は .gitignore で守る。
# 使い方: fetch_assets.sh <アバター名> <app ディレクトリ>  （GIT_SSH_COMMAND にデプロイ鍵を設定しておく）
set -euo pipefail
avatar="$1"
app="$2"
work="$RUNNER_TEMP/assets"
repo="${ASSETS_REPO_URL:-git@github.com:ymat19/SrdCompanion-assets.git}"

rm -rf "$work"
# VRM は LFS の実体が 78MB あるので、要る 1 体だけを取る。
GIT_LFS_SKIP_SMUDGE=1 git clone --quiet --depth 1 --filter=blob:none --no-checkout "$repo" "$work"
git -C "$work" sparse-checkout set --no-cone "/vrm/$avatar.vrm" /asset-store/AnimeGirlIdleAnimations.unitypackage
GIT_LFS_SKIP_SMUDGE=1 git -C "$work" checkout --quiet
git -C "$work" lfs install --local --skip-smudge > /dev/null
git -C "$work" lfs pull --include "vrm/$avatar.vrm"
if [ "$(wc -c < "$work/vrm/$avatar.vrm")" -lt 1000000 ]; then echo "vrm/$avatar.vrm が LFS の実体になっていない"; exit 1; fi

mkdir -p "$app/Assets/StreamingAssets/Avatars"
rm -f "$app/Assets/StreamingAssets/Avatars/"*.vrm
cp "$work/vrm/$avatar.vrm" "$app/Assets/StreamingAssets/Avatars/"

# unitypackage は GUID ごとのディレクトリに asset・asset.meta・pathname を持つ tar.gz。
# 待機アニメと、その骨格の元になるモデルだけを、元の置き場所と GUID のまま写す。
wanted=(
  "Assets/AnimeGirlIdleAnimations/Animations/01_Idles/AGIA_Idle_generic_01.fbx"
  "Assets/AnimeGirlIdleAnimations/Model/AGIA_anime_girl.fbx"
)
pkg="$work/agia"
mkdir -p "$pkg"
tar -xzf "$work/asset-store/AnimeGirlIdleAnimations.unitypackage" -C "$pkg"
for dir in "$pkg"/*/; do
  path=$(head -n 1 "$dir/pathname")
  for w in "${wanted[@]}"; do
    if [ "$path" = "$w" ]; then
      mkdir -p "$app/$(dirname "$path")"
      cp "$dir/asset" "$app/$path"
      cp "$dir/asset.meta" "$app/$path.meta"
      echo "写した: $path"
    fi
  done
done
rm -rf "$work"
ls -la "$app/Assets/StreamingAssets/Avatars"
