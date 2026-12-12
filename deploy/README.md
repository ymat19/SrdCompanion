# 自宅 LXC へのデプロイ

backend と llm-gateway を自宅の LXC（Proxmox misc-ve の CT 100）で動かす。反映は [doco-cd](https://doco.cd/)（Docker Compose 用の GitOps ツール）が main をポーリングして行う。LXC 側でビルドはせず、外から LXC には入らない。CI は GitHub のホストランナーだけで完結し、LXC に依存しない。

```
push to main ─> images.yml ─> ghcr.io/ymat19/srdcompanion-{backend,llm-gateway}:sha-xxxxxxx
                     └─> deploy/compose.yaml の image を sha-xxxxxxx@sha256:... に書き換えてコミット
GitHub secret ─> secrets.yml ─> deploy/secrets.enc.env（SOPS + age、LXC の公開鍵宛て）をコミット

自宅 LXC: doco-cd（10秒ごとに main を確認）─> 変わったスタックだけ docker compose up
          secrets.enc.env は doco-cd が LXC の age 鍵で復号して compose.yaml に展開する
```

## ファイル

| ファイル | 役割 |
|---|---|
| `../.doco-cd.yml` | doco-cd の設定。`doco-cd`（doco-cd 自身）と `srdcompanion`（backend と llm-gateway）の2つのスタック |
| `compose.yaml` | backend と llm-gateway。image は images.yml が固定する。渡すのは secret だけ |
| `secrets.enc.env` | SOPS で暗号化した secret（secrets.yml が作る）。キー名は見えるが値は LXC 以外読めない |
| `doco-cd/compose.yaml` | doco-cd 自身。tag と digest で固定し、Dependabot の PR で上げる（自己更新） |
| `lxc-age.pub` | LXC の age 公開鍵 |
| `bootstrap.sh` | LXC の初期構築（Docker、avahi、age 鍵、doco-cd の bootstrap）。初回の1回だけ |
| `install.sh` | 移行専用。稼働中の CT の古い srdc-sync が実行し、SHARED_TOKEN 入りの secret が届いたら `bootstrap.sh` で doco-cd に移る。切り替えを確認したら消す |
| `proxmox-create-lxc.sh` | Proxmox ホストで LXC を作り、中で `bootstrap.sh` を実行する。初回の1回だけ |

## 日々の反映

- 何もしない。main に backend、llm-gateway、agent の変更が入ると images.yml がイメージを出し、`deploy/compose.yaml` を書き換えてコミットする。doco-cd が10秒以内にそれを見つけて入れ替え、使わなくなったイメージを消す。
- 書き換えのコミットは GITHUB_TOKEN で push するので、他のワークフローは起動しない。
- 戻すときは、そのコミットを `git revert` して main に入れる。doco-cd が前のイメージに戻す。
- 声、LLM のモデル、タイムアウトなどの設定値は backend のコードの既定値（`backend/src/index.ts`）。compose.yaml には secret だけを渡す。
- doco-cd 自身の更新も `doco-cd/compose.yaml` の変更として入り、doco-cd が自分を入れ替える（scale_out で止めずに入れ替え、新しい方が healthy にならなければ元に戻る）。

## secret（SOPS + age）

- age の秘密鍵は LXC の `/opt/srdcompanion/age.key` にだけある。doco-cd は Docker の secret としてこれを読む。
- `secrets` ワークフローが GitHub の secret を `deploy/lxc-age.pub` 宛てに暗号化して `deploy/secrets.enc.env` をコミットする。1時間ごとに動き、中身が変わったときだけコミットする。
- `APP_TOKEN`、`SHARED_TOKEN`、`LLM_GATEWAY_API_KEY` は既存の secret から secrets.yml の中で導出する。LXC 側で値を作らない。
- 暗号文は履歴に残るので、LXC の鍵が漏れたときは secret 自体を作り直す。

## LXC の作成（初回だけ）

LAN 内の機械から:

```sh
ssh root@misc-ve.local 'bash -s' < deploy/proxmox-create-lxc.sh
```

Debian 12 の非特権 CT（`nesting=1,keyctl=1`、DHCP、自動起動）を作り、`bootstrap.sh` を実行する。新しい CT では age 鍵も新しくなるので、表示された公開鍵を `deploy/lxc-age.pub` としてコミットする。`secrets` ワークフローが暗号化し直し、doco-cd が反映する。

## 確認

```sh
docker ps                                 # doco-cd、srdcompanion-backend-1、srdcompanion-llm-gateway-1
curl -fsS http://127.0.0.1:8080/healthz
docker logs --tail 50 $(docker ps -qf label=com.docker.compose.project=doco-cd)
```

llm-gateway はホストにポートを出さず、backend からだけ届く。GHCR のイメージは公開で、秘密情報も素材も入っていない。
