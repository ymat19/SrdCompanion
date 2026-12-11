#!/usr/bin/env python3
"""App Store Connect の Build Upload API で .ipa を TestFlight に上げる（Linux で動く）。

Xcode も Transporter も使わず、API だけで予約 → 分割 PUT → コミット → 処理完了待ちまでやる。
環境変数: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8 (PEM 本文), BUNDLE_ID
引数: ipa のパス, CFBundleShortVersionString, CFBundleVersion
"""
import hashlib
import json
import os
import sys
import time
import urllib.error
import urllib.request

import jwt  # PyJWT (cryptography で ES256)

API = "https://api.appstoreconnect.apple.com"


def token() -> str:
    now = int(time.time())
    return jwt.encode(
        {"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 15 * 60, "aud": "appstoreconnect-v1"},
        os.environ["ASC_KEY_P8"],
        algorithm="ES256",
        headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"},
    )


def api(method: str, path: str, body=None) -> dict:
    req = urllib.request.Request(
        API + path,
        method=method,
        data=None if body is None else json.dumps(body).encode(),
        headers={"Authorization": f"Bearer {token()}", "Content-Type": "application/json"},
    )
    try:
        with urllib.request.urlopen(req, timeout=120) as r:
            raw = r.read()
            return json.loads(raw) if raw else {}
    except urllib.error.HTTPError as e:
        sys.exit(f"{method} {path} -> {e.code}: {e.read().decode(errors='replace')[:2000]}")


def put_part(op: dict, chunk: bytes) -> None:
    headers = {h["name"]: h["value"] for h in op.get("requestHeaders") or []}
    for attempt in range(5):
        req = urllib.request.Request(op["url"], method=op.get("method", "PUT"), data=chunk, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=600) as r:
                r.read()
            return
        except (urllib.error.URLError, TimeoutError) as e:
            if attempt == 4:
                raise
            print(f"  part retry {attempt + 1}: {e}", flush=True)
            time.sleep(2 ** attempt)


def main() -> None:
    ipa, short_version, build_version = sys.argv[1:4]
    bundle_id = os.environ["BUNDLE_ID"]
    size = os.path.getsize(ipa)

    apps = api("GET", f"/v1/apps?filter[bundleId]={bundle_id}&fields[apps]=bundleId")["data"]
    app_id = next(a["id"] for a in apps if a["attributes"]["bundleId"] == bundle_id)

    upload = api("POST", "/v1/buildUploads", {"data": {
        "type": "buildUploads",
        "attributes": {"cfBundleShortVersionString": short_version, "cfBundleVersion": build_version, "platform": "IOS"},
        "relationships": {"app": {"data": {"type": "apps", "id": app_id}}},
    }})["data"]
    print(f"buildUpload {upload['id']} ({short_version} ({build_version}))", flush=True)

    f = api("POST", "/v1/buildUploadFiles", {"data": {
        "type": "buildUploadFiles",
        "attributes": {"assetType": "ASSET", "fileName": os.path.basename(ipa), "fileSize": size, "uti": "com.apple.ipa"},
        "relationships": {"buildUpload": {"data": {"type": "buildUploads", "id": upload["id"]}}},
    }})["data"]
    ops = sorted(f["attributes"]["uploadOperations"], key=lambda o: o.get("partNumber") or o["offset"])
    print(f"uploading {size} bytes in {len(ops)} parts", flush=True)

    md5 = hashlib.md5()
    with open(ipa, "rb") as fh:
        for i, op in enumerate(ops, 1):
            fh.seek(op["offset"])
            chunk = fh.read(op["length"])
            put_part(op, chunk)
            print(f"  part {i}/{len(ops)} ok", flush=True)
        fh.seek(0)
        for block in iter(lambda: fh.read(1 << 20), b""):
            md5.update(block)

    api("PATCH", f"/v1/buildUploadFiles/{f['id']}", {"data": {
        "type": "buildUploadFiles", "id": f["id"],
        "attributes": {"uploaded": True, "sourceFileChecksums": {"file": {"hash": md5.hexdigest(), "algorithm": "MD5"}}},
    }})
    print("committed; waiting for App Store Connect processing", flush=True)

    deadline = time.time() + 45 * 60
    while time.time() < deadline:
        attrs = api("GET", f"/v1/buildUploads/{upload['id']}")["data"]["attributes"]
        st = attrs.get("state") or {}
        state = st.get("state")
        for w in st.get("warnings") or []:
            print(f"warning: {w.get('code')}: {w.get('description')}", flush=True)
        if state == "COMPLETE":
            print("upload COMPLETE", flush=True)
            return
        if state == "FAILED":
            for e in st.get("errors") or []:
                print(f"error: {e.get('code')}: {e.get('description')}", flush=True)
            sys.exit("upload FAILED")
        print(f"  state={state}", flush=True)
        time.sleep(30)
    sys.exit("timed out waiting for processing")


if __name__ == "__main__":
    main()
