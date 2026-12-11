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

## LXC の前提

- Debian 12 か Ubuntu 24.04、x86_64（イメージは `linux/amd64` だけ作っている）。
- Proxmox の非特権コンテナで Docker を動かすため、コンテナのオプションで `nesting=1` と `keyctl=1` を有効にする（`pct set <CTID> --features nesting=1,keyctl=1`）。
- 外向きに HTTPS（GHCR、raw.githubusercontent.com、Aniwaffle、Anthropic）へ出られること。
- 受け側は LAN から TCP 8080（`BACKEND_PORT`）だけ。インターネットには公開しない。

## 初回の導入

LXC の root で、秘密情報を環境変数で渡して実行する。

```sh
export ANIWAFFLE_API_KEY=...            # Aniwaffle の API キー
export CLAUDE_CODE_OAUTH_TOKEN=...      # `claude setup-token` で発行したトークン
curl -fsSL https://raw.githubusercontent.com/ymat19/SrdCompanion/main/deploy/install.sh | sh
```

`install.sh` がやること:

1. Docker と compose プラグインが無ければ入れる。
2. `/opt/srdcompanion` に `compose.yaml` と `env.example` を取る。
3. `.env` が無ければ作り、`SHARED_TOKEN` と `LLM_GATEWAY_API_KEY` を自動生成する（権限 600）。渡された環境変数のうち `env.example` にあるキーだけを書き込む。
4. `ASSETS_DEPLOY_KEY_FILE` と `ASSETS_SUBDIR` があれば `ymat19/SrdCompanion-assets` を取り、その中の VRM と `.vrma` を使う。無ければ `/opt/srdcompanion/assets/` に `avatar.vrm` と `motions/*.vrma` を置く。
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
