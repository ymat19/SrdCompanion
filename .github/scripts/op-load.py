"""secrets.op.env の参照から、指定した名前の秘密を 1Password で読み、マスクして GITHUB_ENV に書く。

使い方: op-load.py <名前>...（op は 1password/install-cli-action で入れ、OP_SERVICE_ACCOUNT_TOKEN を渡しておく）
1Password のサービスアカウントは読み書きの回数に 1 日の上限があるので、参照を一つずつ読まず、
同じアイテムの欄はアイテムごとに 1 回の op item get でまとめて読む。
"""
import concurrent.futures
import json
import os
import secrets
import subprocess
import sys

refs = {}
for line in open(os.path.join(os.path.dirname(__file__), "..", "..", "secrets.op.env"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#"):
        name, ref = line.split("=", 1)
        vault, item, field = ref.removeprefix("op://").split("/")
        refs[name] = (vault, item, field)

wanted = sys.argv[1:]
missing = [n for n in wanted if n not in refs]
if missing:
    raise SystemExit(f"secrets.op.env にない名前: {', '.join(missing)}")


def get(key):
    vault, item = key
    r = subprocess.run(["op", "item", "get", item, "--vault", vault, "--reveal", "--format", "json"],
                       capture_output=True, text=True, stdin=subprocess.DEVNULL)
    if r.returncode != 0:
        raise SystemExit(f"1Password のアイテム {item} を読めない: {r.stderr.strip()}")
    return key, {f.get("id"): f.get("value", "") for f in json.loads(r.stdout)["fields"]}


keys = {refs[n][:2] for n in wanted}
with concurrent.futures.ThreadPoolExecutor(max_workers=len(keys)) as pool:
    items = dict(pool.map(get, keys))

with open(os.environ["GITHUB_ENV"], "a") as env:
    for name in wanted:
        vault, item, field = refs[name]
        value = items[(vault, item)].get(field)
        if not value:
            raise SystemExit(f"{name}（{item} の {field}）が空")
        # 複数行の値は、行ごとにマスクしないとログで隠れない。
        for part in value.splitlines():
            if part.strip():
                print(f"::add-mask::{part}", flush=True)
        delimiter = secrets.token_hex(16)
        env.write(f"{name}<<{delimiter}\n{value}\n{delimiter}\n")
        print(f"{name} を読んだ")
