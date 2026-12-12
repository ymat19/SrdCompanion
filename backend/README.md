# 会話バックエンド

[AIAvatarKit](https://github.com/uezo/aiavatarkit)（Apache-2.0）の HTTP アダプターを組み立てるだけのサーバー（`app.py`）。独自の処理は持たない。

- `POST /chat`（SSE）: アプリ（ChatdollKit の `AIAvatarKitService`）が端末で認識したテキストを送り、返答を文ごとに受け取る。会話の続きは `context_id`、履歴は AIAvatarKit 標準の SQLite（`/data/aiavatar.db`）。
- `POST /synthesize`: アプリ（`AIAvatarKitSpeechSynthesizer`）が1文を送り、WAV を受け取る。Aniwaffle の同期 TTS（`POST /v1/tts`）を AIAvatarKit の Instant TTS で呼ぶ。声は Nagi（`builtin_voice_062`）。`/chat` では合成しない（`skip_tts_channels`）。
- 認証はどちらも `Authorization: Bearer <APP_TOKEN>`。
- 人格は `system_prompt.md`。`{faces}` `{animations}` `{outfits}` はアプリが `system_prompt_params` で埋める。
- LLM は llm-gateway（[claude-code-openai-wrapper](https://github.com/RichardAtCT/claude-code-openai-wrapper)）。

依存は `pyproject.toml` と `uv.lock`。torch は uv の index 指定（`[tool.uv.sources]`）で PyTorch 公式の CPU 版にする。Dockerfile は `uv sync --locked`。
配備は `deploy/`、初音声までの計測は `.github/workflows/backend.yml`。
