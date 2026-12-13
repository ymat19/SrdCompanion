# e2e の判定: アプリ（Sentry Unity SDK）が WireMock に送ったエラーと例外が 0 件か。
# 入力は WireMock の /__admin/requests/find の結果（Sentry の envelope への POST）。envelope は1行目が全体のヘッダー、
# その後に「項目のヘッダー」「項目の中身」の行が続く（https://develop.sentry.dev/sdk/data-model/envelopes/ ）。
# 項目の type が event のものがエラーと例外（Debug.LogError と例外）。1件でもあれば一覧を出して失敗にする。
import json
import sys

events = []
for request in json.load(sys.stdin)["requests"]:
    lines = request["body"].split("\n")
    for i in range(1, len(lines) - 1):
        try:
            header = json.loads(lines[i])
        except ValueError:
            continue
        if isinstance(header, dict) and header.get("type") == "event":
            events.append(json.loads(lines[i + 1]))

for event in events:
    values = (event.get("exception") or {}).get("values") or []
    exceptions = [f"{v.get('type')}: {v.get('value')}" for v in values]
    logentry = event.get("logentry") or {}
    message = logentry.get("formatted") or logentry.get("message") or event.get("message") or ""
    print(f"::error::アプリのエラー（{event.get('level')}）: {' / '.join(exceptions) or message}")

if events:
    sys.exit(f"アプリのエラーと例外が {len(events)} 件")
print("app errors: 0")
