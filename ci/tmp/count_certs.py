import os, sys
sys.path.insert(0, os.path.join(os.getcwd(), "ci"))
from asc_api import api_quiet
certs = api_quiet("GET", "/v1/certificates?limit=200&fields[certificates]=certificateType")["data"]
print("certificates:", len(certs), sorted(f"{c['id']}:{c['attributes']['certificateType']}" for c in certs))
