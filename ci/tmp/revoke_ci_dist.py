#!/usr/bin/env python3
"""一時用: CI が作った配布用証明書（Created via API）と、それに付いた match のプロファイルを消す。前後の数を出す。"""
import os, sys
sys.path.insert(0, os.path.join(os.getcwd(), "ci"))
from asc_api import api_quiet  # noqa: E402
certs = api_quiet("GET", "/v1/certificates?limit=200&fields[certificates]=name,displayName,certificateType,expirationDate")["data"]
for c in certs:
    a = c["attributes"]
    print(f"{c['id']} | {a.get('certificateType')} | {a.get('displayName')} | {a.get('expirationDate')}", flush=True)
dist = [c for c in certs if c["attributes"].get("certificateType") in ("DISTRIBUTION", "IOS_DISTRIBUTION")
        and "Created via API" in (c["attributes"].get("displayName") or "") + (c["attributes"].get("name") or "")]
for c in dist:
    api_quiet("DELETE", f"/v1/certificates/{c['id']}")
    print(f"revoked {c['id']}", flush=True)
profs = api_quiet("GET", "/v1/profiles?limit=200&fields[profiles]=name,profileState")["data"]
for p in profs:
    if p["attributes"].get("name", "").startswith("match AppStore "):
        api_quiet("DELETE", f"/v1/profiles/{p['id']}")
        print(f"deleted profile {p['attributes']['name']} ({p['attributes'].get('profileState')})", flush=True)
