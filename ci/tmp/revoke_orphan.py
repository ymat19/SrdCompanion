import sys; sys.path.insert(0, "ci")
from asc_api import api_quiet
ORPHAN, KEEP = "BB7LL5RXJ3", "MYW4URDJ47"
assert ORPHAN != KEEP
a = api_quiet("GET", f"/v1/certificates/{ORPHAN}")["data"]["attributes"]
print(ORPHAN, a.get("certificateType"), a.get("expirationDate"))
assert a.get("certificateType") in ("DISTRIBUTION", "IOS_DISTRIBUTION"), a.get("certificateType")
api_quiet("DELETE", f"/v1/certificates/{ORPHAN}")
print("revoked", ORPHAN)
k = api_quiet("GET", f"/v1/certificates/{KEEP}")["data"]["attributes"]
print("kept", KEEP, k.get("certificateType"), k.get("expirationDate"))
