"""プロファイルと、それに入っているデプロイ用証明書の有効期限を、ジョブのサマリに書く。

使い方: signing-summary.py <プロファイルのパス>
"""
import os
import plistlib
import subprocess
import sys

profile = plistlib.loads(subprocess.run(["security", "cms", "-D", "-i", sys.argv[1]],
                                        capture_output=True, check=True).stdout)
rows = [(f"プロファイル「{profile['Name']}」", f"{profile['ExpirationDate']:%Y-%m-%d} まで")]
for der in profile.get("DeveloperCertificates", []):
    out = subprocess.run(["openssl", "x509", "-inform", "der", "-noout", "-subject", "-enddate", "-nameopt", "multiline"],
                         input=der, capture_output=True, check=True).stdout.decode().splitlines()
    name = next((l.split("=", 1)[1].strip() for l in out if "commonName" in l), "?")
    end = next(l.split("=", 1)[1] for l in out if l.startswith("notAfter"))
    rows.append((f"証明書「{name}」", f"{end} まで"))
with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as f:
    f.write("## 署名の有効期限\n\n| 対象 | 期限 |\n|---|---|\n")
    f.writelines(f"| {k} | {v} |\n" for k, v in rows)
