# e2e の判定: アプリ（Sentry SDK）が WireMock に送ったエラーと例外が 0 件か。
# 入力は WireMock の /__admin/requests/find の結果（Sentry の envelope への POST）。
# envelope は Sentry 公式の Python SDK（sentry-sdk）のパーサー Envelope.deserialize で読む。HTTP の本文は Content-Encoding（gzip など）に従って戻す。
# 判定:
#   - envelope が1件も届いていなければ失敗（送り先の設定や通信が効いていない。0件のエラーと区別する）。
#     アプリは起動ごとにセッション（AutoSessionTracking）を送るので、正常に動けば必ず届く。
#   - 読めない envelope があれば失敗（パーサーの例外をそのまま出す。黙って捨てない）。
#   - 項目の type が event のもの（Debug.LogError と例外）が1件でもあれば、一覧を出して失敗。
# アプリのログ（項目の type が log。Sentry の Logs、e2e のビルドだけ有効）は判定に使わず、時刻順に出す（統合ログでは Debug.Log が伏せられるため）。
# log の中身は {"items": [{"timestamp", "level", "body", ...}]}（https://develop.sentry.dev/sdk/telemetry/logs/ ）
import base64
import datetime
import gzip
import json
import sys
import zlib

from sentry_sdk.envelope import Envelope


def body_bytes(request):
    raw = base64.b64decode(request["bodyAsBase64"])
    headers = {k.lower(): v for k, v in (request.get("headers") or {}).items()}
    encoding = headers.get("content-encoding") or ""
    if isinstance(encoding, list):  # WireMock は同じ名前のヘッダーが複数あると配列にする
        encoding = ",".join(encoding)
    encoding = encoding.strip().lower()
    if encoding == "gzip":
        return gzip.decompress(raw)
    if encoding == "deflate":
        return zlib.decompress(raw)
    if encoding in ("", "identity"):
        return raw
    raise ValueError(f"対応していない Content-Encoding: {encoding}")


requests = json.load(sys.stdin)["requests"]
if not requests:
    sys.exit("アプリからの Sentry の envelope が1件も届いていない（送り先の設定か通信が効いていない）")

types = {}
events = []
logs = []
for request in requests:
    for item in Envelope.deserialize(body_bytes(request)).items:
        types[item.type] = types.get(item.type, 0) + 1
        if item.type == "event":
            events.append(item.get_event())
        elif item.type == "log":
            logs.extend(json.loads(item.payload.get_bytes())["items"])
print(f"Sentry envelope {len(requests)} 件、項目 {types}")

print("::group::アプリのログ（Sentry の Logs、UTC）")
for log in sorted(logs, key=lambda l: l["timestamp"]):
    at = datetime.datetime.fromtimestamp(log["timestamp"], datetime.timezone.utc).strftime("%H:%M:%S.%f")[:-3]
    print(f"{at} {log.get('level', '')}: {log.get('body', '')}")
print("::endgroup::")

for event in events:
    values = (event.get("exception") or {}).get("values") or []
    exceptions = [f"{v.get('type')}: {v.get('value')}" for v in values]
    logentry = event.get("logentry") or {}
    message = logentry.get("formatted") or logentry.get("message") or event.get("message") or ""
    print(f"::error::アプリのエラー（{event.get('level')}）: {' / '.join(exceptions) or message}")

if events:
    sys.exit(f"アプリのエラーと例外が {len(events)} 件")
print("app errors: 0")
