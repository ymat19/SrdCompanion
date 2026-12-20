#!/usr/bin/env bash
# webrtc-audio-processing（AEC3）を、ios-arm64 の静的ライブラリにビルドして xcframework にする（Item 36）。ソースはリポジトリに
# コピーせず、webrtc-apm.env のタグとコミットのハッシュで取得する。
# 使い方: webrtc-apm.sh build <出力先>        <出力先>/webrtc-audio-processing.xcframework を作る
#         webrtc-apm.sh install <出力先> <Xcode プロジェクトのディレクトリ>   Xcode プロジェクトの SrdApm/ にコピーする
#         webrtc-apm.sh headers <出力先>      ヘッダーのディレクトリを表示する
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
# shellcheck source=webrtc-apm.env
source "$here/webrtc-apm.env"
name=webrtc-audio-processing

case "$1" in
  build)
    out=$(mkdir -p "$2" && cd "$2" && pwd)
    work="${RUNNER_TEMP:-$(mktemp -d)}/webrtc-apm"
    rm -rf "$work"
    mkdir -p "$work"
    target=$(awk '/iOSTargetOSVersionString:/ {print $2}' "$root/app/ProjectSettings/ProjectSettings.asset")
    sdk=$(xcrun --sdk iphoneos --show-sdk-path)
    cc=$(xcrun --sdk iphoneos --find clang)
    cxx=$(xcrun --sdk iphoneos --find clang++)

    git clone --quiet --depth 1 --branch "$WEBRTC_APM_TAG" "$WEBRTC_APM_URL" "$work/src"
    actual=$(git -C "$work/src" rev-parse HEAD)
    [ "$actual" = "$WEBRTC_APM_COMMIT" ] || { echo "タグ $WEBRTC_APM_TAG のコミットが $actual で、webrtc-apm.env の $WEBRTC_APM_COMMIT と違う" >&2; exit 1; }

    python3 -m venv "$work/venv"
    "$work/venv/bin/pip" install --quiet "meson==$MESON_VERSION" "ninja==$NINJA_VERSION"
    export PATH="$work/venv/bin:$PATH"

    # webrtc-audio-processing の meson.build は、TargetConditionals.h の TARGET_OS_IPHONE を見て、iOS 向けのビルドを決める。
    cat > "$work/cross.ini" <<INI
[binaries]
c = ['$cc', '-arch', 'arm64', '-isysroot', '$sdk']
cpp = ['$cxx', '-arch', 'arm64', '-isysroot', '$sdk']
ar = 'ar'
strip = 'strip'

[built-in options]
c_args = ['-miphoneos-version-min=$target']
cpp_args = ['-miphoneos-version-min=$target']
c_link_args = ['-miphoneos-version-min=$target']
cpp_link_args = ['-miphoneos-version-min=$target']

[properties]
needs_exe_wrapper = true

[host_machine]
system = 'darwin'
subsystem = 'ios'
kernel = 'xnu'
cpu_family = 'aarch64'
cpu = 'aarch64'
endian = 'little'
INI
    start=$SECONDS
    meson setup "$work/build" "$work/src" --cross-file "$work/cross.ini" --buildtype=release -Ddefault_library=static --prefix "$work/inst"
    meson compile -C "$work/build"
    meson install -C "$work/build" --no-rebuild
    echo "meson: $((SECONDS - start)) 秒"

    # abseil は subproject なので、meson install は abseil のライブラリを置かない。ヘッダー（absl/）だけが include に置かれる。
    # SrdApm.mm がリンクするとき abseil も要るので、webrtc-audio-processing と abseil を 1 つの静的ライブラリにまとめる。
    libs=()
    while IFS= read -r f; do libs+=("$f"); done < <(find "$work/inst/lib" -name "lib${name}-*.a" | sort)
    while IFS= read -r f; do libs+=("$f"); done < <(find "$work/build/subprojects" -name 'libabsl_*.a' | sort)
    [ "${#libs[@]}" -gt 1 ] || { echo "静的ライブラリが見つからない" >&2; exit 1; }
    xcrun libtool -static -o "$work/lib$name.a" "${libs[@]}"
    lipo -info "$work/lib$name.a"

    # ヘッダーは、Xcode が xcframework の Headers を include のルートにするので、api/ と absl/ が同じディレクトリの直下に並ぶようにする。
    mkdir -p "$work/headers"
    cp -R "$work"/inst/include/${name}-*/. "$work/headers/"
    cp -R "$work/inst/include/absl" "$work/headers/absl"
    rm -rf "$out/$name.xcframework"
    xcodebuild -create-xcframework -library "$work/lib$name.a" -headers "$work/headers" -output "$out/$name.xcframework"
    # 同梱するライブラリのライセンス（BSD-3-Clause の WebRTC と、Apache-2.0 の abseil）。
    cp "$work/src/COPYING" "$out/$name.COPYING"
    du -sh "$out/$name.xcframework"
    ;;
  install)
    mkdir -p "$3/SrdApm"
    rm -rf "$3/SrdApm/$name.xcframework"
    cp -R "$2/$name.xcframework" "$3/SrdApm/"
    ;;
  headers)
    find "$2/$name.xcframework" -type d -name Headers | head -1
    ;;
  *)
    echo "使い方: $0 build <出力先> | install <出力先> <Xcode プロジェクト> | headers <出力先>" >&2
    exit 2
    ;;
esac
