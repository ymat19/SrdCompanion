"""secrets.op.env の参照から、指定した名前のシークレットを 1Password で読み、マスクして GITHUB_ENV に書く。

使い方: op-load.py <名前>...（op は 1password/install-cli-action でインストールし、OP_SERVICE_ACCOUNT_TOKEN を渡しておく）

公式の 1password/load-secrets-action を使わないのは、参照ごとに op を実行して読むため。サービスアカウントは
op を実行するたびに認証の分も数えられ（実測で 1 参照 2 回）、デプロイ 1 回で 40 回（3 つのジョブの参照が合わせて 20）、1 日 50 回で 2,000 回と、
アカウント全体の 1 日の上限 1,000 回を超える。op inject なら、いくつ参照があっても 1 回の実行で 1 回で済む。
"""
import os
import secrets
import subprocess
import sys

refs = {}
for line in open(os.path.join(os.path.dirname(__file__), "..", "..", "secrets.op.env"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#"):
        name, ref = line.split("=", 1)
        refs[name] = ref

wanted = sys.argv[1:]
missing = [n for n in wanted if n not in refs]
if missing:
    raise SystemExit(f"secrets.op.env にない名前: {', '.join(missing)}")

# 複数行の値もそのまま取り出せるよう、値ごとに推測できない区切りの行で挟んだ雛形を 1 回で埋めさせる。
marker = secrets.token_hex(16)
template = "".join(f"{marker} {name}\n{{{{ {refs[name]} }}}}\n" for name in wanted) + f"{marker} end\n"
r = subprocess.run(["op", "inject"], input=template, capture_output=True, text=True)
if r.returncode != 0:
    raise SystemExit(f"1Password から読めない: {r.stderr.strip()}")

values = {}
parts = r.stdout.split(f"{marker} ")
for part in parts[1:-1]:
    name, value = part.split("\n", 1)
    values[name] = value[:-1]  # 区切りの前に足した改行を外す

with open(os.environ["GITHUB_ENV"], "a") as env:
    for name in wanted:
        value = values.get(name, "")
        if not value:
            raise SystemExit(f"{name} が空")
        # 複数行の値は、行ごとにマスクしないとログで隠れない。
        for line in value.splitlines():
            if line.strip():
                print(f"::add-mask::{line}", flush=True)
        delimiter = secrets.token_hex(16)
        env.write(f"{name}<<{delimiter}\n{value}\n{delimiter}\n")
        print(f"{name} を読んだ")
