#!/usr/bin/env bash
# Plugins/iOS の Swift と ObjC++ を、Unity のエクスポートを待たずにコンパイルする。
# 使い方: plugin-check.sh swift
#         plugin-check.sh objc <trampoline の Classes のディレクトリ> <webrtc-audio-processing のヘッダーのディレクトリ>
#         plugin-check.sh trampoline <エクスポートした Xcode プロジェクト> <保存先>（export ジョブが使う）
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
plugins="$root/app/Assets/SrdCompanion/Plugins/iOS"
target=$(awk '/iOSTargetOSVersionString:/ {print $2}' "$root/app/ProjectSettings/ProjectSettings.asset")

case "$1" in
  swift)
    # ship と別のバージョンをコンパイルしないよう、パッケージと Swift のバージョンは XcodePostprocess.cs から読む。
    pkg="$RUNNER_TEMP/plugin-check"
    mkdir -p "$pkg/Sources/SrdPlugins"
    cp "$plugins"/*.swift "$pkg/Sources/SrdPlugins/"
    # ウェイクワードの検出（SrdWakeWord.swift）が import する。ship と同じスクリプトで作る。
    "$root/.github/scripts/ios/wake-word.sh" package "$pkg"
    python3 -I - "$root/app/Assets/SrdCompanion/Editor/XcodePostprocess.cs" "$target" > "$pkg/Package.swift" <<'PY'
import re, sys
src = open(sys.argv[1]).read()
refs = {v: (u, ver) for v, u, ver in re.findall(r'var (\w+) = project\.AddRemotePackageReferenceAtVersion\("([^"]+)", "([^"]+)"\)', src)}
links = re.findall(r'AddRemotePackageFrameworkToProject\([^,]+, "([^"]+)", (\w+),', src)
swift = re.search(r'"SWIFT_VERSION", "(\d+)', src)
if not refs or not links or not swift or any(v not in refs for _, v in links):
    sys.exit("XcodePostprocess.cs から、パッケージか SWIFT_VERSION を読み取れなかった")
deps = "".join(f'    .package(url: "{u}", exact: "{ver}"),\n' for u, ver in refs.values())
prods = ", ".join(f'.product(name: "{p}", package: "{refs[v][0].rstrip("/").split("/")[-1].removesuffix(".git").lower()}")' for p, v in links)
print(f'''// swift-tools-version: 6.0
import PackageDescription
let package = Package(
  name: "SrdPlugins",
  platforms: [.iOS("{sys.argv[2]}")],
  products: [.library(name: "SrdPlugins", targets: ["SrdPlugins"])],
  dependencies: [
{deps}    .package(path: "LiveKitWakeWord"),
  ],
  targets: [.target(name: "SrdPlugins", dependencies: [{prods}, .product(name: "LiveKitWakeWord", package: "LiveKitWakeWord")])],
  swiftLanguageModes: [.v{swift.group(1)}]
)''')
PY
    cat "$pkg/Package.swift"
    cd "$pkg"
    # xcodebuild は、パッケージの解決とビルドに計 3 分かかった（Intel のランナー）。swift build に iOS の SDK を渡す。
    start=$SECONDS
    swift build --triple "arm64-apple-ios$target" --sdk "$(xcrun --sdk iphoneos --show-sdk-path)"
    echo "swift build: $((SECONDS - start)) 秒"
    ;;
  objc)
    classes="$2"
    # SrdApm.mm が include する webrtc-audio-processing のヘッダー（webrtc-apm.sh headers）。
    apm="$3"
    # Xcode はヘッダーマップで、プロジェクトのヘッダーをファイル名だけで見つける（Prefix.pch の "UnityInterface.h" など）。
    # clang を直接呼ぶので、ヘッダーのあるディレクトリをすべて -I に渡す。
    includes=()
    while IFS= read -r d; do includes+=(-I "$d"); done < <(find "$classes" -name '*.h' -exec dirname {} \; | sort -u)
    # UnityTrampolineConfigure.h は、Unity がエクスポートした Xcode プロジェクトの設定で渡す 3 つの値を要求する。
    IFS=. read -r ver maj min < <(awk '/^m_EditorVersion:/ {print $2}' "$root/app/ProjectSettings/ProjectVersion.txt")
    min=${min%%[!0-9]*}
    status=0
    for f in "$plugins"/*.mm; do
      echo "== $(basename "$f")"
      # フラグは Unity の trampoline の UnityFramework（Unity-iPhone.xcodeproj）に合わせる。
      xcrun -sdk iphoneos clang++ -fsyntax-only -target "arm64-apple-ios$target" -std=gnu++17 -fobjc-arc \
        -DUNITY_VERSION_VER="$ver" -DUNITY_VERSION_MAJ="$maj" -DUNITY_VERSION_MIN="$min" \
        -include "$classes/Prefix.pch" -I "$classes" -I "$apm" "${includes[@]}" "$f" || status=1
    done
    exit $status
    ;;
  trampoline)
    mkdir -p "$3"
    (cd "$2" && find Classes \( -name '*.h' -o -name '*.pch' \) -print0 | xargs -0 tar -cf -) | tar -xf - -C "$3"
    ;;
  *)
    echo "使い方: $0 swift | objc <Classes> <apm のヘッダー> | trampoline <Xcode プロジェクト> <保存先>" >&2
    exit 2
    ;;
esac
