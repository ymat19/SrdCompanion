# 制御バックエンド

Unity アプリと WebSocket（`/ws`）でつなぐ Node.js サーバー。会話の実装は `CONVERSATION_BACKEND` で選ぶ。

- `local`: 端末で認識したテキストを OpenAI 互換 LLM に渡し、返答を文ごとに Aniwaffle TTS（`/v1/tts/stream`）で読み上げる。Waffle タグから Cue を作る。
- `aniwaffle-agents`: Agents が有効になった後に実装する（今は `start` に `backend_unavailable` を返す）。

## 起動

リポジトリ直下で `.env.example` を `.env` にコピーして値を入れ、`docker compose up -d --build`。
バックエンドは素材を持たない。アバターの VRM と身振りの .vrma はアプリにビルド時に入る。

## メッセージ

JSON は `{"v": 1, "type": ...}`。TTS 音声だけバイナリで、先頭4バイトが `replyId`（uint32 little-endian）、続きが 48 kHz モノラル 16bit little-endian PCM。型は `src/protocol.ts`。

| 向き | type | 中身 |
| --- | --- | --- |
| Unity → BE | `hello` | `token`、`endUserId`（UUID）、`appVersion`、`outfits`（アバターが着られる服 `{id, label}` の配列。2着以上なら LLM が `[outfit:<id>]` のタグで着替え、Cue の `outfit` になる。タグは声に出さない） |
| Unity → BE | `start` / `stop` | セッションの開始と終了 |
| Unity → BE | `user_speech_start` | 利用者が話し始めた（返答中なら割り込み） |
| Unity → BE | `user_text` | `utteranceId`、`text`、`final` |
| Unity → BE | `played` | `replyId`、`ms`、`interrupted`（履歴を話したところまでに切る） |
| BE → Unity | `ready` | `vocabularyVersion` |
| BE → Unity | `session` | `transport`（`{"kind":"native"}` か LiveKit の接続情報） |
| BE → Unity | `reply_start` → 音声・`cues` → `cues`(`final: true`) → `reply_end` | 返答1件の順序（契約テスト `test/contract.test.ts`）。Cue は語彙から `expression`（VRM の表情）、`clip`（.vrma）、`pose` を付ける |
| BE → Unity | `transcript` | 吹き出し用。返事は文ができるたびに途中経過（final=false）、最後に確定 |
| BE → Unity | `session_end` | `reason`（`client_stop`、`replaced`、`server_shutdown` など） |
| BE → Unity | `error` | `code`、`message` |


## 開発

```sh
npm ci
npm test            # 偽の LLM と偽の Waffle を相手にした契約テスト
npm run build && LLM_BASE_URL=... ANIWAFFLE_API_KEY=... node dist/scripts/latency.js 5   # 初音声までの計測
```
