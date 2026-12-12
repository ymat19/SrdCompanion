# llm-gateway

Claude（Pro のサブスクリプション）を OpenAI 互換 API にする [claude-code-openai-wrapper](https://github.com/RichardAtCT/claude-code-openai-wrapper)（MIT）。公開イメージが無いので、`prepare.sh` が固定したコミットの上流のソースを取り、`streaming.patch` を当て、上流の Dockerfile のままビルドする（images.yml、backend.yml）。

## streaming.patch
上流は Claude Agent SDK の `query()` を `include_partial_messages` 無しで回すので、`stream: true` でも返答はターンが終わってから1つの塊で届く。backend（AIAvatarKit）は返答を文ごとに読み上げに回すので、最初の音声が返答全体の生成を待つことになる。

この patch は、ストリームの要求のときだけ `include_partial_messages=True` にし、SDK の `StreamEvent` の `text_delta` をそのまま SSE の `delta.content` として流す。文字が流れた後に届く完全な `AssistantMessage` は、同じ文字の繰り返しなので流さない（履歴やトークンの見積もりには今までどおり使う）。ストリームでない要求は変えない。

あわせて、claude CLI の起動を前もって済ませておく。既製の手段を調べた: TypeScript の Agent SDK には `prewarm()` と `SpareProcess.claim()`（alpha）、`startup()` があるが、Python の claude-agent-sdk には最新の 0.2.193 でも無い（パッケージの中身で確かめた）。上流の wrapper にも、事前起動やクライアントの使い回しの機能・PR は無い。Python で 1 つの CLI プロセスを開いたまま持つ公式の手段は `ClaudeSDKClient`（connect してから query）なので、それを使う。上流は要求ごとに `query()` で claude CLI のプロセスを起こすので、毎回 API の要求までに約 0.8 秒かかる（ローカルの実測で 0.86 秒）。この patch は、ストリームの要求のとき、同じ設定（システムプロンプト、モデル、ツールの制限）で前もって起動した `ClaudeSDKClient` を使い、次の要求用をすぐ起動しておく。SDK は ClaudeSDKClient を connect したのと同じ非同期の文脈で使うよう求めているので、前もって起動するクライアントごとに 1 つのタスクを持たせ、その中で connect、要求の受け取り（キュー）、応答、disconnect までを行う（`_SpareClient`）。1 つのプロセスは 1 回の要求にだけ答えるので、会話の状態は持ち越さない（履歴は今までどおり要求の messages から作る）。`ClaudeAgentOptions` の全項目（repr）が同じときだけ使い、違えば捨てて新しく起動する。前もって起動したプロセスが死んでいた（connect に失敗した、または終了していて要求を書き込めない）ときは、要求を Claude に送る前に分かるので、warning を出して新しく起動し、その要求に答える。要求を送ったあとの失敗は、送り直さずにその要求のエラーとして返す（上流の `run_completion` がエラーの結果に変える）。disconnect の失敗は warning で出す。要求ごとに、前もって起動したプロセスを使ったかどうかと、要求の受付からの時間を info で出す（初音声の遅れの監視用）。時間を出すのは、CLI が API に要求を送った時（status requesting）、API のやり直し（api_retry）、API の最初のストリームのイベント、最初の文字の 4 つ。ストリームでない要求と、セッションを続ける要求は今までどおり `query()` を使う。

ツールは使わない設定（上流の既定。1 ターン）なので、流れるのは返答の文字だけ。上流が完全な返答に掛けている `filter_content`（ツールの呼び出しや思考の表示を消す）は、流す差分には掛けない。
