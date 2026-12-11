# llm-gateway

Claude Code（Pro プラン）を OpenAI 互換の `/v1/chat/completions` として出す小さなサーバー。
中身は Nous Research の Hermes 公式プラグイン [claude-subscription-directsdk](https://github.com/NousResearch/hermes-official-plugins/tree/main/claude-subscription-directsdk)（MIT、v0.5.2、コミット `b108680`）の `Client` で、1リクエストごとに `claude -p` を新しく起動する。このディレクトリは HTTP と SSE の変換だけを持つ。

- プラグインはリポジトリに入れず、`fetch-plugin.sh` がビルド時にコミット固定で取得する（LICENSE も一緒に置く）。
- 認証は `CLAUDE_CODE_OAUTH_TOKEN`（`claude setup-token` で発行する1年有効のトークン）。
- compose の内部ネットワークだけに開き、ホストにポートを出さない。`LLM_GATEWAY_API_KEY` を入れると Bearer で確かめる。
- プラグインが受け付けるキー（`model`、`messages`、`stream`、`stream_options`、`max_tokens`、`temperature`、`top_p`、`stop`）だけを渡す。
- モデルは `haiku`（Claude Code 2.1.293 以上）、`sonnet`、`opus`。

## テスト

```sh
./fetch-plugin.sh
python -m pytest tests   # 偽の claude と偽の上流で、Hermes 本体なしに通ることを確かめる
```
