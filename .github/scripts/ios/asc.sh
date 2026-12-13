#!/usr/bin/env bash
# asc.py を、pyjwt を入れた venv で動かす。macOS の Homebrew の Python は pip --user を受け付けないので、
# どのランナーでも同じ venv の形にそろえる。
set -euo pipefail
venv="$RUNNER_TEMP/asc-venv"
if [ ! -x "$venv/bin/python" ]; then
  python3 -m venv "$venv"
  "$venv/bin/pip" install --quiet 'pyjwt[crypto]'
fi
exec "$venv/bin/python" -I "$(dirname "$0")/asc.py" "$@"
