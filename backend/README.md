# 会話バックエンド

[AIAvatarKit](https://github.com/uezo/aiavatarkit)（Apache-2.0）の HTTP アダプターを組み立てたサーバー（`app.py`）。独自の処理は AIAvatarKit のクラスを継承した2つだけ（下の最初の読点での区切りと `/interrupted`）。

- `POST /chat`（SSE）: アプリ（ChatdollKit の `AIAvatarKitService`）が端末で認識したテキストを送り、返答を文ごとに受け取る。会話の続きは `context_id`、履歴は AIAvatarKit 標準の SQLite（`/data/aiavatar.db`。時間で切らず、直近 100 件）。返答は文末で区切るが、最初の1文だけは読点（、）でも区切って最初の音声を早く出す（Waffle の囲みタグの中では切らない。AIAvatarKit の非公開メソッドの差し替えなので、AIAvatarKit を上げるときは `app.py` の前提を見直す）。履歴を時間で切らないのはサーバー側で、アプリ（ChatdollKit）の `contextTimeout` と再起動で `context_id` を捨てると、そこで会話は新しくなる。
- `POST /interrupted`: 利用者が返答を遮ったとき、アプリが `{context_id, reply_text, spoken_text}`（受け取った返答の text と、そのうち読み上げ終えた文の text）を送る。履歴の最後の返答が `reply_text` と同じなら `spoken_text` までに切る。次の返答が、話していない内容を前提にしないため。アプリはこの応答を待ってから次の `/chat` を送る。
- `POST /synthesize`: アプリ（`AIAvatarKitSpeechSynthesizer`）が1文を送り、WAV を受け取る。Aniwaffle の同期 TTS（`POST /v1/tts`）を AIAvatarKit の Instant TTS で呼ぶ。声は Nagi（`builtin_voice_062`）。`/chat` では合成しない（`skip_tts_channels`）。
- 認証はどちらも `Authorization: Bearer <APP_TOKEN>`。
- 人格は `system_prompt.md`。`{faces}` `{animations}` `{outfits}` はアプリが `system_prompt_params` で埋める。
- LLM は llm-gateway（[claude-code-openai-wrapper](https://github.com/RichardAtCT/claude-code-openai-wrapper)）。

依存は `pyproject.toml` と `uv.lock`。torch は uv の index 指定（`[tool.uv.sources]`）で PyTorch 公式の CPU 版にする。Dockerfile は `uv sync --locked`。
配備は `deploy/`、初音声までの計測は `.github/workflows/backend.yml`。
