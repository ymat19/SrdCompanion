import os, sys
sys.path.insert(0, os.path.join(os.getcwd(), "ci"))
from asc_api import api_quiet
KEEP = "Q5288TANC3"  # match の証明書
for cid in sys.argv[1:]:
    assert cid != KEEP
    a = api_quiet("GET", f"/v1/certificates/{cid}")["data"]["attributes"]
    print(cid, a.get("certificateType"), a.get("displayName"), flush=True)
    api_quiet("DELETE", f"/v1/certificates/{cid}")
    print("revoked", cid, flush=True)
