#!/usr/bin/env python3
"""一時用: CI の xcodebuild が作った開発証明書（名前 Created via API）を revoke する。"""
import os, sys
sys.path.insert(0, os.path.join(os.getcwd(), "ci"))
from asc_api import api_quiet  # noqa: E402
certs = api_quiet("GET", "/v1/certificates?limit=200&fields[certificates]=name,displayName,certificateType,expirationDate")["data"]
for c in certs:
    a = c["attributes"]
    print(f"{a.get('certificateType')} | {a.get('displayName')} | {a.get('name')} | {a.get('expirationDate')}", flush=True)
dev = [c for c in certs if c["attributes"].get("certificateType") in ("DEVELOPMENT", "IOS_DEVELOPMENT")
       and "Created via API" in (c["attributes"].get("displayName") or "") + (c["attributes"].get("name") or "")]
for c in dev:
    api_quiet("DELETE", f"/v1/certificates/{c['id']}")
    print(f"revoked {c['attributes'].get('certificateType')} {c['attributes'].get('displayName')}", flush=True)
print(f"revoked {len(dev)} of {len(certs)}")
