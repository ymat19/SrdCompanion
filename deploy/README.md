# 自宅 LXC へのデプロイ

backend と llm-gateway を自宅の LXC で動かす。イメージは GitHub Actions（`.github/workflows/images.yml`）が Linux ランナーで作って GHCR に出し、LXC 上の `srdc-sync.timer` が5分ごとに取り込む。LXC 側でビルドはしない。

```
push to main ──> images.yml ──> ghcr.io/ymat19/srdcompanion-backend:latest
                                ghcr.io/ymat19/srdcompanion-llm-gateway:latest
                                        │（5分ごとに確認）
自宅 LXC: srdc-sync.timer ─────────────┘ 新しければ pull して入れ替え
```

## ファイル

| ファイル | 役割 |
|---|---|
| `compose.yaml` | GHCR のイメージで backend と llm-gateway を起動する |
| `env.example` | `.env` の雛形。実際の値は入れない |
| `install.sh` | LXC で Docker・SOPS の導入、age 鍵の生成、取り込みタイマーの設定、起動までを行う。何度実行してもよい |
| `srdc-sync.sh` | LXC のタイマーが5分ごとに実行。deploy/ を取り、変わっていれば復号して install.sh を実行する |
| `secrets.enc.env` | SOPS で暗号化した secret（CI が作る） |
| `lxc-age.pub` | LXC の age 公開鍵 |
| `proxmox-create-lxc.sh` | Proxmox ホストで LXC を作り install.sh を実行する（初回だけ） |

## LXC の前提

- Debian 12 か Ubuntu 24.04、x86_64（イメージは `linux/amd64` だけ作っている）。
- Proxmox の非特権コンテナで Docker を動かすため、コンテナのオプションで `nesting=1` と `keyctl=1` を有効にする（`pct set <CTID> --features nesting=1,keyctl=1`）。
- 外向きに HTTPS（GHCR、raw.githubusercontent.com、Aniwaffle、Anthropic）へ出られること。
- 受け側は LAN から TCP 8080（`BACKEND_PORT`）だけ。インターネットには公開しない。

## secret の渡し方（SOPS + age、LXC から取りに行く）

CI/CD は GitHub のホストランナーだけで完結し、自宅の機械には依存しない。LXC は取りに行くだけで、外から LXC には入らない。

```
GitHub secret ──(secrets.yml, ホストランナー)── SOPS で LXC の age 公開鍵宛てに暗号化
                                               └─> deploy/secrets.enc.env をコミット
自宅 LXC: srdc-sync.timer（5分ごと）── git で deploy/ を取得 → 自分の age 秘密鍵で復号 → .env（600）→ install.sh
（同じタイマーが毎回 GHCR の新しいイメージも pull する。compose を操作するのはこのタイマーだけで、並行実行は flock で防ぐ）
```

- age の秘密鍵は LXC の `/opt/srdcompanion/age.key` にだけある。公開鍵は `deploy/lxc-age.pub`。
- `deploy/secrets.enc.env` は公開リポジトリにあるが、値は暗号化されていて LXC 以外は読めない（キー名は見える）。暗号文は履歴に残るので、LXC の鍵が漏れたときは secret 自体を作り直す。
- secret を変えたら、GitHub の Actions 画面（スマホの GitHub アプリでも可）で `secrets` ワークフローを Run する。5分以内に LXC に反映される。
- LXC の作成は初回だけ、LAN 内の機械から `ssh root@misc-ve.local 'bash -s' < deploy/proxmox-create-lxc.sh`（Debian 12 の非特権 CT、`nesting=1,keyctl=1`、DHCP、自動起動）。最後に表示される age 公開鍵を `deploy/lxc-age.pub` としてコミットすると、`secrets` ワークフローが動く。

## 手動での導入

LXC の root で、秘密情報を環境変数で渡して実行する。

```sh
export ANIWAFFLE_API_KEY=...            # Aniwaffle の API キー
export CLAUDE_CODE_OAUTH_TOKEN=...      # `claude setup-token` で発行したトークン
export ASSETS_DEPLOY_KEY="$(cat key)"   # 任意。素材リポジトリのデプロイキー（秘密鍵）
curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sh
```

`install.sh` がやること:

1. Docker、age、git、SOPS（チェックサム確認つき）が無ければ入れる。age の鍵を作り、`srdc-sync.timer` を有効にする。
2. `/opt/srdcompanion` に `compose.yaml` と `env.example` を取る。
3. `.env` が無ければ作り、`SHARED_TOKEN` と `LLM_GATEWAY_API_KEY` を自動生成する（権限 600）。渡された環境変数のうち `env.example` にあるキーだけを書き込む。
4. 素材リポジトリ `ymat19/SrdCompanion-assets` を読み取り専用のデプロイキーで取り（LFS 込み）、`vrm/IMERIS.vrm` と `motions/VRMA_*.vrma` をそのまま使う（`ASSETS_HOST_DIR=/opt/srdcompanion/assets-repo`、`VRM_FILE=vrm/IMERIS.vrm`）。
   - 鍵は `ASSETS_DEPLOY_KEY`（秘密鍵の中身。CI の `ASSETS_REPO_SSH_KEY` と同じでよい）か `ASSETS_DEPLOY_KEY_FILE`（パス）で渡す。
   - どちらも無く `/opt/srdcompanion/assets_deploy_key` も無ければ、新しく作って公開鍵を表示する。それを素材リポジトリの [Deploy keys](https://github.com/ymat19/SrdCompanion-assets/settings/keys/new) に読み取り専用で登録し、`install.sh` をもう一度実行する。登録までは素材なしで起動する。
   - 素材を更新したときも `install.sh` をもう一度実行すれば pull する。
5. `docker compose pull && up -d` をして、`/healthz` が返るまで待つ。

最後に表示される URL（`http://<LXC の IP>:8080`）と `/opt/srdcompanion/.env` の `SHARED_TOKEN` を Unity アプリの設定に入れる。

## 更新

- 普段は何もしない。main に backend、llm-gateway、agent の変更が入ると images.yml が `latest` を出し直し、`srdc-sync.timer` が5分以内に入れ替えて古いイメージを消す。
- 特定のコミットに固定したいときは `.env` の `IMAGE_TAG=sha-<7桁>` にして `docker compose up -d`。
- `compose.yaml` 自体を変えたとき（サービスやポートの追加）は `install.sh` をもう一度実行する。`.env` は残る。
- 秘密情報を変えるときも、変える値だけ環境変数で渡して `install.sh` を実行する。

## GHCR のパッケージの公開範囲

リポジトリは公開なので、パッケージも公開にすれば LXC は認証なしで pull できる。非公開のままにする場合は `read:packages` だけを持つトークンを `.env` の `GHCR_USER` と `GHCR_TOKEN` に入れ、`docker login ghcr.io` も同じ値で行う。イメージには秘密情報も VRM も入っていない（VRM は VN3 ライセンスで再配布できないため、LXC のローカルにだけ置く）。

## 確認

```sh
cd /opt/srdcompanion
docker compose ps                       # 2つとも running / healthy
curl -fsS http://127.0.0.1:8080/healthz
journalctl -u srdc-sync -n 50
```

llm-gateway はホストにポートを出さず、backend からだけ届く。
