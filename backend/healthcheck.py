"""relay が固まっていたら、プロセスを終了させる。コンテナが終了し、restart: unless-stopped で起動する。使い方: healthcheck.py <秒>

Docker は、healthcheck が失敗しても、Swarm でなければコンテナを起動し直さない。起動し直す autoheal には、ホストの Docker を操作する
権限（docker.sock）を渡すことになり、autoheal が止まれば働かない。uvicorn の worker の監視は、別のスレッドが応答するので、
イベントループが固まったことに気づかない。
"""
import os
from pathlib import Path
import signal
import socket
import sys
import urllib.error
import urllib.request

seconds = float(sys.argv[1])
# 2 回続けて応答が無いときだけ終了させる。1 回では、ホストごと止まって動き始めた直後にも、時間切れになる。
for _ in range(2):
    try:
        with urllib.request.urlopen("http://127.0.0.1:8001/health", timeout=seconds) as response:
            response.read()
        sys.exit(0)
    except (TimeoutError, urllib.error.URLError) as e:
        if not isinstance(getattr(e, "reason", e), (TimeoutError, socket.timeout)):
            sys.exit(f"relay is not listening: {e}")  # 起動中か、終了したところである。
    except OSError as e:
        sys.exit(f"relay is not listening: {e}")
# PID 1 は compose.yaml の init（tini）で、その子が uvicorn である。固まったプロセスは、SIGTERM では終了しない。
for pid in Path("/proc/1/task/1/children").read_text().split():
    os.kill(int(pid), signal.SIGKILL)
sys.exit(f"relay did not respond for {2 * seconds:.0f} seconds; killed")
