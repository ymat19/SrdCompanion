#!/usr/bin/env bash
# Item 60: 服装の変換用の Unity プロジェクトを、作業用ディレクトリに用意する。
# 使い方: bash tools/outfit/setup.sh <作業用ディレクトリ> <IMERIS.vrm> <IMERIS.fbx>
# VRM と FBX は、非公開の素材（素材リポジトリの vrm/IMERIS.vrm と、購入した IMERIS_ver1.05.zip）から渡す。
# 作業用ディレクトリは、リポジトリの外に置く（Library が数 GB になり、素材をリポジトリに置かないため）。
set -euo pipefail

work=$1
vrm=$2
fbx=$3
repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)

mkdir -p "$work"
rsync -a "$repo/tools/outfit/" "$work/"
mkdir -p "$work/Assets/Local"
cp "$vrm" "$work/Assets/Local/IMERIS.vrm"
cp "$fbx" "$work/Assets/Local/IMERIS.fbx"

# Modular Avatar と NDMF を、Packages/vpm-manifest.json に固定したバージョンでインストールする。vrc-get は VPM のリポジトリの設定を
# XDG_DATA_HOME に書くので、ホームディレクトリに書かないよう、作業用ディレクトリの中に向ける。
vrcget=$(cd "$repo" && mise which vrc-get)
export XDG_DATA_HOME="$work/.vrc-get"
cd "$work"
if ! grep -q 'vpm.nadena.dev' <<<"$("$vrcget" repo list)"; then
  "$vrcget" repo add https://vpm.nadena.dev/vpm.json
fi
"$vrcget" resolve

# NDMF は、VRChat SDK が持つ dll（0Harmony、System.Collections.Immutable など）を参照する。VRChat SDK を入れない
# プロジェクトでは、NDMF のリポジトリの SetupStandalone.ps1 と CI（.github/workflows/unity-ci.yml の sdk: standalone）と
# 同じく、パッケージに同梱の Dependencies~ を、Unity が読む名前のリンクにする。
ln -sfn 'Dependencies~' "$work/Packages/nadena.dev.ndmf/Dependencies"
