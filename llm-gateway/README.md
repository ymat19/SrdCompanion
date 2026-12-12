# llm-gateway

Claude（Pro のサブスクリプション）を OpenAI 互換 API にする [claude-code-openai-wrapper](https://github.com/RichardAtCT/claude-code-openai-wrapper)（MIT）。公開イメージが無いので、`prepare.sh` が固定したコミットの上流のソースを取り、`streaming.patch` を当て、上流の Dockerfile のままビルドする（images.yml、backend.yml）。

## streaming.patch
上流は Claude Agent SDK の `query()` を `include_partial_messages` 無しで回すので、`stream: true` でも返答はターンが終わってから1つの塊で届く。backend（AIAvatarKit）は返答を文ごとに読み上げに回すので、最初の音声が返答全体の生成を待つことになる。

この patch は、ストリームの要求のときだけ `include_partial_messages=True` にし、SDK の `StreamEvent` の `text_delta` をそのまま SSE の `delta.content` として流す。文字が流れた後に届く完全な `AssistantMessage` は、同じ文字の繰り返しなので流さない（履歴やトークンの見積もりには今までどおり使う）。ストリームでない要求は変えない。

ツールは使わない設定（上流の既定。1 ターン）なので、流れるのは返答の文字だけ。上流が完全な返答に掛けている `filter_content`（ツールの呼び出しや思考の表示を消す）は、流す差分には掛けない。
