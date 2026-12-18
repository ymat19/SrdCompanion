#!/usr/bin/env bash
# asc.py を、pyjwt をインストールした venv で動かす。macOS の Homebrew の Python は pip --user を受け付けないので、
# どのランナーでも同じ venv の形にそろえる。
set -euo pipefail
venv="$RUNNER_TEMP/asc-venv"
if [ ! -x "$venv/bin/python" ]; then
  python3 -m venv "$venv"
  # バージョンとハッシュは asc-requirements.txt で固定する（mise exec -- uv pip compile --universal --generate-hashes で作る）。
  # cryptography は 48.0.1 に固定する。49 以降は macOS の x86_64 の wheel が無く、ship（macos-26-intel）でインストールできない。
  "$venv/bin/pip" install --quiet --require-hashes --only-binary :all: -r "$(dirname "$0")/asc-requirements.txt"
fi
exec "$venv/bin/python" -I "$(dirname "$0")/asc.py" "$@"
