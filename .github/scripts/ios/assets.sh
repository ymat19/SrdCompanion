#!/usr/bin/env bash
# 素材リポジトリ（ASSETS_REPO）を、読み取り専用のデプロイ鍵 ASSETS_REPO_SSH_KEY で扱う。
# 使い方: assets.sh ssh  … git が素材リポジトリに ssh できるようにし、GIT_SSH_COMMAND を GITHUB_ENV に書く
#         assets.sh fetch <アバター名>  … assets.txt に書いた物を app/ に写す（ssh を済ませておく）
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
app="$here/../../../app"

case "$1" in
  ssh)
    key="$RUNNER_TEMP/assets_key"
    printf '%s\n' "$ASSETS_REPO_SSH_KEY" | tr -d '\r' > "$key"
    chmod 600 "$key"
    ssh-keyscan -t ed25519,rsa,ecdsa github.com > "$RUNNER_TEMP/known_hosts" 2>/dev/null
    echo "GIT_SSH_COMMAND=ssh -i $key -o IdentitiesOnly=yes -o UserKnownHostsFile=$RUNNER_TEMP/known_hosts -o StrictHostKeyChecking=yes" >> "$GITHUB_ENV"
    ;;
  fetch)
    avatar=$2
    work="$RUNNER_TEMP/assets"
    list=$(grep -v '^#' "$here/assets.txt" | sed "s/{avatar}/$avatar/g")
    rm -rf "$work"
    # LFS の実体は大きいので、一覧に書いた物だけを取る。file の種類は、素材リポジトリに .meta と .source があれば一緒に取る。
    GIT_LFS_SKIP_SMUDGE=1 git clone --quiet --depth 1 --filter=blob:none --no-checkout "$ASSETS_REPO" "$work"
    mapfile -t paths < <(awk '$1 == "directory" {print "/" $2 "/"} $1 == "unitypackage" {print "/" $2}
      $1 == "file" {n = split($2, c, "|"); for (i = 1; i <= n; i++) {base = c[i]; sub(/\.[^.\/]*$/, "", base); print "/" c[i]; print "/" c[i] ".meta"; print "/" base ".source"}}' <<< "$list" | sort -u)
    git -C "$work" sparse-checkout set --no-cone "${paths[@]}"
    GIT_LFS_SKIP_SMUDGE=1 git -C "$work" checkout --quiet
    git -C "$work" lfs install --local --skip-smudge > /dev/null
    while read -r kind src dest; do
      mkdir -p "$app/$(dirname "$dest")"
      case "$kind" in
        file)
          # 候補のうち、素材リポジトリにある最初の物を写す（LFS の実体を取る前でも、ポインタのファイルはある）。
          IFS='|' read -r -a candidates <<< "$src"
          src=""
          for candidate in "${candidates[@]}"; do
            if [ -f "$work/$candidate" ]; then src=$candidate; break; fi
          done
          if [ -z "$src" ]; then
            echo "${candidates[*]} のどれも素材リポジトリに無い" >&2
            exit 1
          fi
          # 変換で作った物（tools/outfit の {avatar}_outfits.vrm）には、変換に使った元のファイル（最後の候補）の LFS の oid を、
          # 同じ名前の .source に書いてある。元のポインタの oid と違えば、元を差し替えたあとに変換し直していないので、
          # ビルドは止めずに警告を出す。
          original=${candidates[${#candidates[@]}-1]}
          source="$work/${src%.*}.source"
          if [ "$src" != "$original" ] && [ -f "$source" ] && [ -f "$work/$original" ] \
            && [ "$(head -n 1 "$source")" != "$(grep -m 1 '^oid ' "$work/$original")" ]; then
            echo "::warning::$src は、いまの $original から変換した物ではない（${src%.*}.source の oid が違う）。tools/outfit で変換し直す"
          fi
          git -C "$work" lfs pull --include "$src"
          if head -c 100 "$work/$src" | grep -q '^version https://git-lfs'; then
            echo "$src が LFS の実体になっていない" >&2
            exit 1
          fi
          cp "$work/$src" "$app/$dest"
          # .meta があれば一緒に写し、guid と取り込みの設定を固定する（無ければ、Unity が取り込みのときに作る）。
          if [ -f "$work/$src.meta" ]; then cp "$work/$src.meta" "$app/$dest.meta"; fi
          ;;
        directory)
          # .meta も含めて、ディレクトリの中のファイルを全部写す。Git LFS で置いた物は扱わない。
          if [ ! -d "$work/$src" ]; then
            echo "$src が素材リポジトリに無い" >&2
            exit 1
          fi
          mkdir -p "$app/$dest"
          cp "$work/$src"/* "$app/$dest/"
          ;;
        unitypackage)
          # unitypackage は GUID ごとのディレクトリに asset・asset.meta・pathname を持つ tar.gz。
          pkg="$work/unpacked/$src"
          if [ ! -d "$pkg" ]; then
            # 100MB を超えるパッケージ（FurnishedCabin）は Git LFS のポインタなので、実体を取る。LFS でない物には何もしない。
            git -C "$work" lfs pull --include "$src"
            mkdir -p "$pkg" && tar -xzf "$work/$src" -C "$pkg"
          fi
          dir=$(grep -lx "$dest" "$pkg"/*/pathname | head -n 1 | xargs dirname)
          cp "$dir/asset" "$app/$dest"
          cp "$dir/asset.meta" "$app/$dest.meta"
          ;;
        *)
          echo "assets.txt の種類 $kind は扱えない" >&2
          exit 1
          ;;
      esac
    done <<< "$list"
    rm -rf "$work"
    ;;
  *)
    echo "使い方: $0 ssh | fetch <アバター名>" >&2
    exit 2
    ;;
esac
