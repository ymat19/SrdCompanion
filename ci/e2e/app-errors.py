# e2e の判定: アプリ（Sentry SDK）が WireMock に送ったエラーと例外が 0 件か。
# 入力は WireMock の /__admin/requests/find の結果（Sentry の envelope への POST）。
# envelope は仕様どおりに読む（https://develop.sentry.dev/sdk/data-model/envelopes/ ）:
#   1行目が envelope のヘッダー。続いて項目ごとに「項目のヘッダー（JSON 1行）」と「中身」。中身はヘッダーの length バイト、
#   length が無ければ次の改行まで。本文は Content-Encoding（gzip など）に従って戻す。
# 判定:
#   - envelope が1件も届いていなければ失敗（送り先の設定や通信が効いていない。0件のエラーと区別する）。
#     アプリは起動ごとにセッション（AutoSessionTracking）を送るので、正常に動けば必ず届く。
#   - 読めない envelope があれば失敗（黙って捨てない）。
#   - 項目の type が event のもの（Debug.LogError と例外）が1件でもあれば、一覧を出して失敗。
import base64
import gzip
import json
import sys
import zlib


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


def items(data):
    pos = data.find(b"\n")
    if pos < 0:
        raise ValueError("envelope のヘッダーの後に改行が無い")
    json.loads(data[:pos])
    pos += 1
    while pos < len(data):
        if data[pos:pos + 1] == b"\n":  # 項目の間の空行
            pos += 1
            continue
        end = data.find(b"\n", pos)
        header = json.loads(data[pos:end if end >= 0 else len(data)])
        pos = end + 1 if end >= 0 else len(data)
        if "length" in header:
            length = header["length"]
            payload = data[pos:pos + length]
            if len(payload) != length:
                raise ValueError(f"項目の中身が length（{length}）より短い")
            pos += length
        else:
            end = data.find(b"\n", pos)
            payload = data[pos:end if end >= 0 else len(data)]
            pos = end if end >= 0 else len(data)
        yield header, payload


requests = json.load(sys.stdin)["requests"]
if not requests:
    sys.exit("アプリからの Sentry の envelope が1件も届いていない（送り先の設定か通信が効いていない）")

types = {}
events = []
for request in requests:
    for header, payload in items(body_bytes(request)):
        types[header.get("type")] = types.get(header.get("type"), 0) + 1
        if header.get("type") == "event":
            events.append(json.loads(payload))
print(f"Sentry envelope {len(requests)} 件、項目 {types}")

for event in events:
    values = (event.get("exception") or {}).get("values") or []
    exceptions = [f"{v.get('type')}: {v.get('value')}" for v in values]
    logentry = event.get("logentry") or {}
    message = logentry.get("formatted") or logentry.get("message") or event.get("message") or ""
    print(f"::error::アプリのエラー（{event.get('level')}）: {' / '.join(exceptions) or message}")

if events:
    sys.exit(f"アプリのエラーと例外が {len(events)} 件")
print("app errors: 0")
