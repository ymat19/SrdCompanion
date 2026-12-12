#!/usr/bin/env python3
"""App Store Connect API の最小限の呼び出し（JWT と GET/POST/PATCH）。取り下げ（ビルドの expire）などから使う。
環境変数: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8 (PEM 本文)
"""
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


class ApiError(Exception):
    def __init__(self, status: int, codes: list[str]):
        super().__init__(f"{status} {codes}")
        self.status = status
        self.codes = codes


def api_quiet(method: str, path: str, body=None) -> dict:
    """本文を出さない版（応答にメールアドレスが入る呼び出し用。公開リポジトリのログに残さない）"""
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
        try:
            codes = [x.get("code", "") for x in json.loads(e.read()).get("errors", [])]
        except Exception:
            codes = []
        raise ApiError(e.code, codes) from None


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
