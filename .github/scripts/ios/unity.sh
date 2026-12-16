#!/usr/bin/env bash
# CI で Unity をコンテナ（unityci/editor）の中で動かす。版は app/ProjectSettings/ProjectVersion.txt に従う。
# 使い方: unity.sh pull-start|pull-wait|activate|build|return
#   activate は UNITY_EMAIL・UNITY_PASSWORD・UNITY_LICENSE を、return は前の 2 つを使う。
#   build は BUILD_NUMBER・AVATAR_NAME・BUNDLE_ID・TEAM_ID・BACKEND_URL・APP_TOKEN・SENTRY_DSN_APP を Unity に渡し、Xcode プロジェクトを
#   $RUNNER_TEMP/out/xcode にエクスポートする。
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
version=$(awk '/^m_EditorVersion:/ {print $2}' "$root/app/ProjectSettings/ProjectVersion.txt")
image="unityci/editor:ubuntu-$version-ios-4.0.0"
container=unity

# Unity は有効化のとき、最後のグループだけ伏せたシリアルをログに出す。secret そのものではないので
# add-mask では隠れず、Unity の出力はすべてこのフィルタに通す。jsonserialize などのパッケージ名まで
# 伏せるとログが読めなくなるので、serializ… は残す。
# ライセンスのクライアントは、アクセストークンの先頭と、マシンやセッションの ID も出すので、値だけを伏せる。
filter() {
  perl -ne 'BEGIN { $| = 1 } if (/serial(?!iz)/i) { print "[serial を含む行を伏せた]\n"; next } s/\b[A-Z0-9]{2}(-[A-Z0-9*]{4}){5}\b/[伏せた]/g; s/(access token)\s+[A-Za-z0-9+\/=_.-]{6,}/$1 [伏せた]/gi; s/((?:Machine|Session|Correlation) Id:)\s*\S+/$1 [伏せた]/gi; print'
}

case "$1" in
  pull-start)
    # 取得元は mirror.gcr.io（Google の Docker Hub のキャッシュ）、docker.io の順に試す。
    # Docker の daemon.json の registry-mirrors を使わないのは、ミラーにできるのが docker.io と同じパスで
    # イメージを返すレジストリだけで、Item 55 のステップ 2 で先頭に加える ghcr.io のコピーを並べられないため。
    # 取得元ごとのタイムアウトは設けない。5.84GB の取得の所要時間を測っておらず、値を決める根拠が無いため、
    # 全体の上限は ios-testflight.yml の pull-wait の timeout-minutes に従う。
    nohup bash -c '
      for src in "mirror.gcr.io/$1" "docker.io/$1"; do
        if docker pull --quiet "$src"; then
          docker tag "$src" "$1"
          echo "取得元: $src"
          echo 0 > "$RUNNER_TEMP/pull_exit"
          exit 0
        fi
        echo "取得元 $src から取得できなかった"
      done
      echo 1 > "$RUNNER_TEMP/pull_exit"' _ "$image" > "$RUNNER_TEMP/pull.log" 2>&1 &
    ;;
  pull-wait)
    until [ -f "$RUNNER_TEMP/pull_exit" ]; do sleep 2; done
    cat "$RUNNER_TEMP/pull.log"
    exit "$(cat "$RUNNER_TEMP/pull_exit")"
    ;;
  activate)
    # game-ci/cli の UnityLicense.getLicenseSerialFromUlf と同じ取り出し方。
    UNITY_SERIAL=$(python3 -I -c '
import base64, os, re
m = re.search(r"<DeveloperData Value=\"([^\"]*)\"", os.environ["UNITY_LICENSE"])
print(base64.b64decode(m.group(1)).decode("utf-8", "replace")[4:] if m else "")')
    if [ -z "$UNITY_SERIAL" ]; then echo "UNITY_LICENSE からシリアルを取り出せない" >&2; exit 1; fi
    echo "::add-mask::$UNITY_SERIAL"
    export UNITY_SERIAL
    mkdir -p "$RUNNER_TEMP/out"
    docker run -d --name "$container" -e UNITY_EMAIL -e UNITY_PASSWORD -e UNITY_SERIAL \
      -v "$root:/work" -v "$RUNNER_TEMP/out:/out" "$image" sleep infinity > /dev/null
    # 返却のステップを、有効化が途中で落ちても走らせるための印。
    [ -n "${GITHUB_OUTPUT:-}" ] && echo "started=true" >> "$GITHUB_OUTPUT"
    docker exec "$container" bash -c '
      mkdir -p /activate && cd /activate &&
      unity-editor -logFile /dev/stdout -quit \
        -serial "$UNITY_SERIAL" -username "$UNITY_EMAIL" -password "$UNITY_PASSWORD"' 2>&1 | filter
    ;;
  build)
    docker exec -e BUILD_NUMBER -e GITHUB_SHA -e AVATAR_NAME -e BUNDLE_ID -e TEAM_ID -e BACKEND_URL -e APP_TOKEN -e SENTRY_DSN_APP \
      -e XCODE_PROJECT_DIR=/out/xcode "$container" bash -c '
      unity-editor -batchmode -nographics -quit -logFile /dev/stdout \
        -projectPath /work/app -buildTarget iOS \
        -executeMethod SrdCompanion.Editor.BuildIOS.Build' 2>&1 | filter
    # コンテナは root で書くので、後のステップ（キャッシュの保存など）が読めるよう持ち主を戻す。
    sudo chown -R "$(id -u):$(id -g)" "$RUNNER_TEMP/out" "$root/app"
    ;;
  return)
    log="$RUNNER_TEMP/return.log"
    code=0
    docker exec "$container" bash -c '
      cd /activate &&
      unity-editor -logFile /dev/stdout -quit -returnlicense \
        -username "$UNITY_EMAIL" -password "$UNITY_PASSWORD" -projectPath /activate' 2>&1 | filter | tee "$log" || code=$?
    docker rm -f "$container" > /dev/null
    # 返却できても Unity が 0 以外で終わることがあるので、返却を知らせる行でも成功とみなす。
    if [ "$code" -ne 0 ] && ! grep -qE 'Successfully returned|License has been returned' "$log"; then
      echo "ライセンスの返却が失敗（exit $code）。Unity ID の管理画面でシートを解除すること" >&2
      exit 1
    fi
    ;;
  *)
    echo "使い方: $0 pull-start|pull-wait|activate|build|return" >&2
    exit 2
    ;;
esac
