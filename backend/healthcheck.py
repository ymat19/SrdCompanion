"""固まったプロセスを終了させる。コンテナが終了し、restart: unless-stopped で起動する。使い方: healthcheck.py <URL> <秒>

Docker は、healthcheck が失敗しても、Swarm でなければコンテナを起動し直さない。起動し直す autoheal には、ホストの Docker を操作する
権限（docker.sock）を渡すことになり、autoheal が止まれば働かない。uvicorn の worker の監視は、別のスレッドが応答するので、
イベントループが固まったことに気づかない。
"""
import os
from pathlib import Path
import signal
import sys
import time
import urllib.request

url, seconds = sys.argv[1], float(sys.argv[2])
started = time.monotonic()
timeouts = 0
# 2 回続けて応答が無いときに終了させる。1 回では、ホストごと止まって動き始めた直後にも、時間切れになる。
# 接続を拒否されるのは、起動の途中である。起動が遅いだけのときに終了させないよう、6 倍の時間を待つ。
while timeouts < 2 and time.monotonic() - started < 6 * seconds:
    try:
        with urllib.request.urlopen(url, timeout=seconds) as response:
            response.read()
        sys.exit(0)
    except OSError as e:  # URLError も含む
        if isinstance(getattr(e, "reason", e), TimeoutError):
            timeouts += 1
        else:
            time.sleep(0.5)
# PID 1 は compose.yaml の init（tini）で、その子が uvicorn である。固まったプロセスは、SIGTERM では終了しない。
for pid in Path("/proc/1/task/1/children").read_text().split():
    os.kill(int(pid), signal.SIGKILL)
sys.exit(f"no response for {time.monotonic() - started:.0f} seconds; killed")
