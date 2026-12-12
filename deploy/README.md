# 自宅 LXC へのデプロイ

backend と llm-gateway を自宅の LXC（Proxmox misc-ve の CT 100）で動かす。反映は [doco-cd](https://doco.cd/)（Docker Compose 用の GitOps ツール）が `deploy` ブランチをポーリングして行う。LXC 側でビルドはせず、外から LXC には入らない。CI は GitHub のホストランナーだけで完結し、LXC に依存しない。

```
push to main ─> deploy-branch.yml ─> main を deploy ブランチに取り込む
            └─> images.yml ─> ghcr.io/ymat19/srdcompanion-{backend,llm-gateway}:sha-xxxxxxx
                     └─> deploy ブランチの deploy/compose.yaml の image を sha-xxxxxxx@sha256:... に書き換えてコミット
GitHub secret ─> secrets.yml ─> deploy ブランチに deploy/secrets.enc.env（SOPS + age、LXC の公開鍵宛て）をコミット

自宅 LXC: doco-cd（10秒ごとに deploy ブランチを確認）─> 変わったスタックだけ docker compose up
          secrets.enc.env は doco-cd が LXC の age 鍵で復号して compose.yaml に展開する
```

## ファイル

| ファイル | 役割 |
|---|---|
| `../.doco-cd.yml` | doco-cd の設定。`doco-cd`（doco-cd 自身）と `srdcompanion`（backend と llm-gateway）の2つのスタック |
| `compose.yaml` | backend、llm-gateway、bugsink（エラー収集）。アプリの image は images.yml が、Bugsink の image は Dependabot が固定する。渡すのは secret だけ |
| `secrets.enc.env` | SOPS で暗号化した secret（secrets.yml が作る）。キー名は見えるが値は LXC 以外読めない |
| `doco-cd/compose.yaml` | doco-cd 自身。tag と digest で固定し、Dependabot の PR で上げる（自己更新） |
| `lxc-age.pub` | LXC の age 公開鍵 |
| `bootstrap.sh` | LXC の初期構築（Docker、avahi、age 鍵、doco-cd の bootstrap）。初回の1回だけ |
| `proxmox-create-lxc.sh` | Proxmox ホストで LXC を作り、中で `bootstrap.sh` を実行する。初回の1回だけ |

## deploy ブランチ

- doco-cd が追うのは `deploy` ブランチ。中身は main に、images.yml の固定（`deploy/compose.yaml` の backend と llm-gateway の image 行）と secrets.yml の `deploy/secrets.enc.env` を重ねたもの。
- main は Ruleset で PR と critical-review の success を必須にしている。固定と secret の更新は、検証で止めずにすぐ配信するため、Ruleset の対象外の `deploy` に直接コミットする。main の変更は `deploy-branch.yml` が push のたびに取り込む。`deploy` に書くのは `.github/actions/commit-to-deploy` だけで、deploy-branch・images・secrets の 3 つともこれを使う（main の取り込みは GitHub の Merges API、書き換えはそのあとの 1 ファイルのコミット）。
- そのため main の `deploy/compose.yaml` の image 行と `deploy/secrets.enc.env` は、移行した時点の値のまま古くなる。今の値は `deploy` ブランチを見る。
- 取り込みは Merges API（サーバー側の 3-way merge）なので、main で `deploy/compose.yaml` の backend・llm-gateway の image 行そのものか、その前後の行（同じ hunk に入る隣の行）を変えると衝突する。`deploy/secrets.enc.env` を main で変えても衝突する。衝突すると deploy-branch・images・secrets が失敗し、`deploy` は直前の状態のまま動き続ける（新しい変更が届かないだけ）。
- 衝突したときの直し方: main の Remote Control から、`deploy` を取って `git merge origin/main` し、衝突した箇所は image 行と secrets.enc.env を `deploy` 側、それ以外を main 側にして、`deploy` に push する。続けて失敗した run を `gh run rerun --failed` で流し直す。
- `deploy` に人が直接コミットしない（例外は下の「戻すとき」）。

## 日々の反映

- 何もしない。main に backend の変更が入ると images.yml がイメージを出し、`deploy` ブランチの `deploy/compose.yaml` を書き換えてコミットする。doco-cd が10秒以内にそれを見つけて入れ替え、使わなくなったイメージを消す。
- 書き換えのコミットは GITHUB_TOKEN で push するので、他のワークフローは起動しない。
- 戻すときは、`deploy` ブランチのその固定のコミットを `git revert` して `deploy` に push する。doco-cd が前のイメージに戻す。
- 声、LLM のモデル、タイムアウトなどの設定値は backend の既定値（`backend/app.py`）。compose.yaml には secret だけを渡す。
- doco-cd 自身の更新も `doco-cd/compose.yaml` の変更として入り、doco-cd が自分を入れ替える（scale_out で止めずに入れ替え、新しい方が healthy にならなければ元に戻る）。

## secret（SOPS + age）

- age の秘密鍵は LXC の `/opt/srdcompanion/age.key` にだけある。doco-cd は Docker の secret としてこれを読む。
- `secrets` ワークフローが GitHub の secret を `deploy/lxc-age.pub` 宛てに暗号化して、`deploy` ブランチの `deploy/secrets.enc.env` をコミットする。1時間ごとに動き、中身が変わったときだけコミットする。
- `APP_TOKEN`、`SHARED_TOKEN`、`LLM_GATEWAY_API_KEY`、`BUGSINK_SECRET_KEY` は既存の secret から secrets.yml の中で導出する。LXC 側で値を作らない。
- 暗号文は履歴に残るので、LXC の鍵が漏れたときは secret 自体を作り直す。

## LXC の作成（初回だけ）

LAN 内の機械から:

```sh
ssh root@misc-ve.local 'bash -s' < deploy/proxmox-create-lxc.sh
```

Debian 12 の非特権 CT（`nesting=1,keyctl=1`、DHCP、自動起動）を作り、`bootstrap.sh` を実行する。新しい CT では age 鍵も新しくなるので、表示された公開鍵を `deploy/lxc-age.pub` としてコミットする。`secrets` ワークフローが暗号化し直し、doco-cd が反映する。

## エラー収集（Bugsink）

アプリと backend のエラーは Sentry のプロトコルで `bugsink`（ポート 8000）に届き、名前付きボリューム `bugsink-data` の SQLite に残る。コンテナを作り直しても消えない。

初回だけ、CT の中で Bugsink 標準の手順で API トークンを作り、チームとプロジェクトを API で作る。トークンは CT の `/opt/srdcompanion/bugsink-token`（root だけ読める）にだけ置く。表示された DSN（LAN 内専用で秘密ではない）はアプリと backend の設定としてリポジトリに入れる。

```sh
c=$(docker ps -qf label=com.docker.compose.service=bugsink)
umask 077
docker exec "$c" bugsink-manage create_auth_token > /opt/srdcompanion/bugsink-token
T=$(cat /opt/srdcompanion/bugsink-token)
api=http://127.0.0.1:8000/api/canonical/0
team=$(curl -fsS -H "Authorization: Bearer $T" -H 'content-type: application/json' \
  -d '{"name":"srdcompanion"}' $api/teams/ | python3 -c 'import sys,json; print(json.load(sys.stdin)["id"])')
for name in srdcompanion-app srdcompanion-backend; do
  curl -fsS -H "Authorization: Bearer $T" -H 'content-type: application/json' \
    -d "{\"team\":\"$team\",\"name\":\"$name\"}" $api/projects/
done
curl -fsS -H "Authorization: Bearer $T" $api/projects/   # 各プロジェクトの dsn
```

いまの CT では 2026-12-12 に作成済み（app = プロジェクト 1、backend = プロジェクト 2）。

### エラーを読む

LAN の中から（Claude は main の Remote Control から `ssh root@misc-ve.local` して `pct exec 100`）:

```sh
T=$(cat /opt/srdcompanion/bugsink-token)
curl -fsS -H "Authorization: Bearer $T" http://127.0.0.1:8000/api/canonical/0/projects/
curl -fsS -H "Authorization: Bearer $T" http://127.0.0.1:8000/api/canonical/0/issues/   # 全プロジェクト、最後に起きた順
curl -fsS -H "Authorization: Bearer $T" "http://127.0.0.1:8000/api/canonical/0/events/?issue=<issue id>"
```

API の一覧は http://127.0.0.1:8000/api/canonical/0/schema/swagger-ui/ にある。

## 確認

```sh
docker ps                                 # doco-cd、srdcompanion-backend-1、srdcompanion-llm-gateway-1、srdcompanion-bugsink-1
curl -fsS http://127.0.0.1:8080/healthz
curl -fsS http://127.0.0.1:8000/health/ready
docker logs --tail 50 $(docker ps -qf label=com.docker.compose.project=doco-cd)
journalctl COM_DOCKER_COMPOSE_SERVICE=backend --since -1h   # ログは journald に残る（作り直しても消えない）。サービス名で引く
```

llm-gateway はホストにポートを出さず、backend からだけ届く。GHCR のイメージは公開で、秘密情報も素材も入っていない。
