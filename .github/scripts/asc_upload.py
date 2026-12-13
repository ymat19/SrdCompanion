"""ipa を App Store Connect API の build uploads で送る。

fastlane の upload_to_testflight（altool）は 8.9MB の ipa に 1 分 18 秒かかり、ほとんどが
altool 自体の待ち時間だったので、API に直接 PUT する。
使い方: python asc_upload.py <ipa> <cfBundleShortVersionString> <cfBundleVersion>
"""
import concurrent.futures
import hashlib
import json
import os
import sys
import time
import urllib.parse
import urllib.request

import jwt

BASE = "https://api.appstoreconnect.apple.com/v1"


def token():
    now = int(time.time())
    t = jwt.encode(
        {"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 900, "aud": "appstoreconnect-v1"},
        os.environ["ASC_KEY_P8"], algorithm="ES256",
        headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"})
    print(f"::add-mask::{t}", flush=True)
    return t


def call(method, path, body=None, **params):
    url = f"{BASE}/{path}" + (f"?{urllib.parse.urlencode(params)}" if params else "")
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method, headers={
        "Authorization": f"Bearer {token()}", "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            raw = r.read()
            return json.loads(raw) if raw else {}
    except urllib.error.HTTPError as e:
        raise SystemExit(f"{method} {path}: HTTP {e.code} {e.read().decode(errors='replace')}")


def put(op, blob):
    part = blob[op["offset"]:op["offset"] + op["length"]]
    headers = {h["name"]: h["value"] for h in op.get("requestHeaders") or []}
    req = urllib.request.Request(op["url"], data=part, method=op["method"], headers=headers)
    with urllib.request.urlopen(req, timeout=300) as r:
        r.read()
    return len(part)


def main():
    ipa, short_version, version = sys.argv[1:4]
    blob = open(ipa, "rb").read()
    t0 = time.time()
    stamp = lambda msg: print(f"{time.time() - t0:6.1f}s {msg}", flush=True)

    app = call("GET", "apps", **{"filter[bundleId]": os.environ["BUNDLE_ID"]})["data"][0]
    upload = call("POST", "buildUploads", {"data": {
        "type": "buildUploads",
        "attributes": {"cfBundleShortVersionString": short_version, "cfBundleVersion": version, "platform": "IOS"},
        "relationships": {"app": {"data": {"type": "apps", "id": app["id"]}}}}})["data"]
    stamp(f"buildUpload {upload['id']}")
    reservation = call("POST", "buildUploadFiles", {"data": {
        "type": "buildUploadFiles",
        "attributes": {"fileName": os.path.basename(ipa), "fileSize": len(blob),
                       "uti": "com.apple.ipa", "assetType": "ASSET"},
        "relationships": {"buildUpload": {"data": {"type": "buildUploads", "id": upload["id"]}}}}})["data"]
    ops = reservation["attributes"]["uploadOperations"]
    stamp(f"buildUploadFile {reservation['id']}: {len(blob)} bytes, {len(ops)} parts")
    with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
        sent = sum(pool.map(lambda op: put(op, blob), ops))
    stamp(f"sent {sent} bytes")
    call("PATCH", f"buildUploadFiles/{reservation['id']}", {"data": {
        "type": "buildUploadFiles", "id": reservation["id"],
        "attributes": {"uploaded": True,
                       "sourceFileChecksums": {"file": {"hash": hashlib.md5(blob).hexdigest(), "algorithm": "MD5"}}}}})
    stamp("committed")
    # 受け付けられたか（AWAITING_UPLOAD を抜けたか）までを見る。処理の完了は confirm ジョブが確かめる。
    deadline = time.time() + 180
    while True:
        attrs = call("GET", f"buildUploads/{upload['id']}")["data"]["attributes"]
        state = (attrs.get("state") or {})
        stamp(f"state={json.dumps(state, ensure_ascii=False)}")
        if state.get("state") == "FAILED":
            raise SystemExit("build upload が FAILED")
        if state.get("state") in ("PROCESSING", "COMPLETE") or time.time() > deadline:
            break
        time.sleep(3)


main()
