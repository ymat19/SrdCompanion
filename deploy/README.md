# 自宅 LXC へのデプロイ

backend と llm-gateway を自宅の LXC で動かす。イメージは GitHub Actions（`.github/workflows/images.yml`）が Linux ランナーで作って GHCR に出し、LXC 上の watchtower が自動で取り込む。LXC 側でビルドはしない。

```
push to main ──> images.yml ──> ghcr.io/ymat19/srdcompanion-backend:latest
                                ghcr.io/ymat19/srdcompanion-llm-gateway:latest
                                        │（5分ごとに確認）
自宅 LXC: watchtower ───────────────────┘ 新しければ pull して入れ替え
```

## ファイル

| ファイル | 役割 |
|---|---|
| `compose.yaml` | GHCR のイメージで backend、llm-gateway、watchtower を起動する |
| `env.example` | `.env` の雛形。実際の値は入れない |
| `install.sh` | LXC で Docker の導入から起動までを行う。何度実行してもよい |
| `proxmox-create-lxc.sh` | Proxmox ホストで LXC を作り、Docker とセルフホストランナーを入れる |

## LXC の前提

- Debian 12 か Ubuntu 24.04、x86_64（イメージは `linux/amd64` だけ作っている）。
- Proxmox の非特権コンテナで Docker を動かすため、コンテナのオプションで `nesting=1` と `keyctl=1` を有効にする（`pct set <CTID> --features nesting=1,keyctl=1`）。
- 外向きに HTTPS（GHCR、raw.githubusercontent.com、Aniwaffle、Anthropic）へ出られること。
- 受け側は LAN から TCP 8080（`BACKEND_PORT`）だけ。インターネットには公開しない。

## 本番の構成（misc-ve 上の LXC + セルフホストランナー）

秘密情報は誰も手で扱わない。LXC の中に GitHub Actions のセルフホストランナー（ラベル `srdc-lxc`）を置き、`.github/workflows/deploy-lxc.yml` が GitHub の secret（`ANIWAFFLE_API_KEY`、`CLAUDE_CODE_OAUTH_TOKEN`、`ASSETS_REPO_SSH_KEY`）を環境変数で `install.sh` に渡す。値は LXC の `/opt/srdcompanion/.env`（600）にだけ書かれる。

- LXC の作成: LAN 内の機械から `ssh root@misc-ve.local "RUNNER_TOKEN=<登録トークン> bash -s" < deploy/proxmox-create-lxc.sh`。Debian 12 の非特権 CT（`nesting=1,keyctl=1`、DHCP、起動時に自動起動）を作り、Docker とランナーを入れて登録する。何度実行してもよい。
- デプロイ: images が main で成功したとき、`deploy/` を変えたとき、手動実行のときに `deploy-lxc` が動く。ヘルスチェックに加えて、実際の Claude と Aniwaffle で初音声までを1回計測して確かめる。
- 公開リポジトリでセルフホストランナーを使うため、フォークからの PR のワークフローは承認制（外部の貢献者はすべて承認が要る）にし、`deploy-lxc` は main のイベントでしか動かない。

## 手動での導入（ランナーを使わない場合）

LXC の root で、秘密情報を環境変数で渡して実行する。

```sh
export ANIWAFFLE_API_KEY=...            # Aniwaffle の API キー
export CLAUDE_CODE_OAUTH_TOKEN=...      # `claude setup-token` で発行したトークン
export ASSETS_DEPLOY_KEY="$(cat key)"   # 任意。素材リポジトリのデプロイキー（秘密鍵）
curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sh
```

`install.sh` がやること:

1. Docker と compose プラグインが無ければ入れる。
2. `/opt/srdcompanion` に `compose.yaml` と `env.example` を取る。
3. `.env` が無ければ作り、`SHARED_TOKEN` と `LLM_GATEWAY_API_KEY` を自動生成する（権限 600）。渡された環境変数のうち `env.example` にあるキーだけを書き込む。
4. 素材リポジトリ `ymat19/SrdCompanion-assets` を読み取り専用のデプロイキーで取り（LFS 込み）、`vrm/IMERIS.vrm` と `motions/VRMA_*.vrma` をそのまま使う（`ASSETS_HOST_DIR=/opt/srdcompanion/assets-repo`、`VRM_FILE=vrm/IMERIS.vrm`）。
   - 鍵は `ASSETS_DEPLOY_KEY`（秘密鍵の中身。CI の `ASSETS_REPO_SSH_KEY` と同じでよい）か `ASSETS_DEPLOY_KEY_FILE`（パス）で渡す。
   - どちらも無く `/opt/srdcompanion/assets_deploy_key` も無ければ、新しく作って公開鍵を表示する。それを素材リポジトリの [Deploy keys](https://github.com/ymat19/SrdCompanion-assets/settings/keys/new) に読み取り専用で登録し、`install.sh` をもう一度実行する。登録までは素材なしで起動する。
   - 素材を更新したときも `install.sh` をもう一度実行すれば pull する。
5. `docker compose pull && up -d` をして、`/healthz` が返るまで待つ。

最後に表示される URL（`http://<LXC の IP>:8080`）と `/opt/srdcompanion/.env` の `SHARED_TOKEN` を Unity アプリの設定に入れる。

## 更新

- 普段は何もしない。main に backend、llm-gateway、agent の変更が入ると images.yml が `latest` を出し直し、watchtower が5分以内に入れ替えて古いイメージを消す。
- 特定のコミットに固定したいときは `.env` の `IMAGE_TAG=sha-<7桁>` にして `docker compose up -d`。
- `compose.yaml` 自体を変えたとき（サービスやポートの追加）は `install.sh` をもう一度実行する。`.env` は残る。
- 秘密情報を変えるときも、変える値だけ環境変数で渡して `install.sh` を実行する。

## GHCR のパッケージの公開範囲

リポジトリは公開なので、パッケージも公開にすれば LXC は認証なしで pull できる。非公開のままにする場合は `read:packages` だけを持つトークンを `.env` の `GHCR_USER` と `GHCR_TOKEN` に入れ、`docker login ghcr.io` も同じ値で行う。イメージには秘密情報も VRM も入っていない（VRM は VN3 ライセンスで再配布できないため、LXC のローカルにだけ置く）。

## 確認

```sh
cd /opt/srdcompanion
docker compose ps                       # 3つとも running / healthy
curl -fsS http://127.0.0.1:8080/healthz
docker compose logs --tail 50 watchtower
```

llm-gateway はホストにポートを出さず、backend からだけ届く。
