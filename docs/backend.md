# バックエンド

段 2 で作った、話しかけた文に Claude で答え、Nagi の声にするバックエンド。全体の中での位置は [architecture.md](architecture.md) にある。

## 形

compose で api と relay の 2 つのサービスを動かす。どちらも同じイメージ（ghcr.io/ymat19/srdcompanion-backend）で、起動するコマンドだけが違う。イメージを分けないのは、GHCR に新しいパッケージを作ると非公開から始まり、自宅のバックエンド用ホストが認証なしで pull できなくなるためである。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  APP["アプリ（ChatdollKit）<br/>AIAvatarKitService<br/>AIAvatarKitSpeechSynthesizer"]:::stock
  subgraph compose["docker compose（自宅のバックエンド用ホスト）"]
    API["api :8000<br/>server.py（AIAvatarHttpServer）<br/>character.md・会話履歴（SQLite）"]:::config
    RELAY["relay :8001（外に出さない）<br/>relay.py（Claude Agent SDK）"]:::custom
    VOL[("ボリューム history<br/>/data/aiavatar.db")]:::stock
  end
  CL["Claude（サブスクの OAuth トークン）"]:::stock
  AW["Aniwaffle 日本リージョン<br/>OpenAI 互換の /v1/audio/speech"]:::stock
  APP -->|"POST /chat（SSE、文ごと）<br/>Bearer APP_TOKEN"| API
  APP -->|"POST /synthesize（1 文 → WAV）"| API
  API -->|"OpenAI 互換の /v1/chat/completions<br/>トークン単位のストリーム"| RELAY
  RELAY --> CL
  API --> AW
  API --- VOL
```

| ファイル | 中身 |
|---|---|
| [backend/server.py](../backend/server.py) | api。AIAvatarKit の部品を組み、/chat、/synthesize、/health を出す |
| [backend/character.md](../backend/character.md) | キャラクター定義。api がシステムプロンプトとして relay に渡す |
| [backend/relay.py](../backend/relay.py) | relay。OpenAI 互換の口で受け、Claude Code の返答をトークン単位で流す |
| [backend/compose.yaml](../backend/compose.yaml) | 2 サービスとボリュームの定義。ホストの deploy.sh がこれを起動する |

/chat は文を音声にせず、文字だけを返す。ChatdollKit は届いた文ごとに /synthesize を呼ぶので、/chat の側でも合成すると同じ文を 2 回合成することになる。AIAvatarHttpServer はこの切り替えを受け取らないため、server.py で STSPipeline を自分で組み、skip_tts_channels に http を入れている。

## relay の作り

Agent SDK は Claude Code のプロセスを起こして話す。プロセスを起こしてから最初のトークンまでは、2026-12-13 の手元の実測で控えなしが 1.25〜1.40 秒、控えありが 0.61〜0.78 秒だった。1 つのプロセスは会話を 1 本しか持てないので、relay は起動済みのプロセスを 1 つ控えに置き、リクエストが来たらそれを渡して使い捨て、すぐ次の控えを起こす。控えはシステムプロンプトとモデルの組ごとに作るので、再起動直後の最初の 1 回だけは控えが合わず遅い。

| 項目 | 設定 | 理由 |
|---|---|---|
| システムプロンプト | リクエストの system をそのまま使う | Claude Code の既定のプロンプトを外し、character.md だけにする |
| ツール | なし（tools=[]、MCP なし） | 会話にしか使わない |
| 設定ファイル | 読まない（setting_sources=[]、空の作業ディレクトリ） | ホストや開発機の CLAUDE.md や設定を拾わない |
| 思考 | 無効 | 最初のトークンが遅れる |
| 会話の保存 | しない（--no-session-persistence） | 履歴は api の SQLite が持つ |
| 発言の展開 | しない（verbatim_prompts） | 利用者の発言の @path がファイル読み込みにならないようにする |

Agent SDK には過去の assistant の発言を渡す口がない。relay は、最後のユーザー発言の前に、それまでのやり取りを `<history>` で囲んで書き起こし、1 つの発言として渡す。

## 設定と秘密

| 名前 | 使う所 | 値の置き場 |
|---|---|---|
| ANIWAFFLE_API_KEY | api（音声合成と起動時の確認） | 1Password の SrdCompanion / Aniwaffle / api_key |
| CLAUDE_CODE_OAUTH_TOKEN | relay（Claude Code） | 1Password の SrdCompanion / Claude Code |
| APP_TOKEN | api（アプリとの Bearer）、アプリ | 1Password の SrdCompanion / Backend app token / password |
| LLM_MODEL | api が relay に頼むモデル。sonnet | compose.yaml |
| RELAY_CHECK_MODEL | relay の起動時の確認に使うモデル。haiku | compose.yaml |

APP_TOKEN が無いと、api は誰も知らない乱数で全てのリクエストを断り、/health に出す。AIAvatarHttpServer は鍵が空だと認証を外すためである。

## /health

api の `GET /health` は認証なしで開け、起動時の確認の結果を返す。relay の結果も api が中継するので、relay を外に出さずに見られる。

| キー | 確かめていること |
|---|---|
| app_token | APP_TOKEN が渡っている |
| aniwaffle | 起動時に GET /v1/voices が通り、Nagi（builtin_voice_062）がある |
| claude | relay が起動時に haiku で 1 往復でき、返事があった |
| status | 全部 ok なら ok、確認中なら checking、それ以外は error |
| revision | イメージを作ったコミット |

## 実測（2026-12-13、開発機の docker）

音声会話の体感を決める 2 つの秒数を測った。どちらも開発機から自宅の回線で Claude と Aniwaffle を呼んだ値で、自宅のバックエンド用ホストでも回線は同じだが、CPU が 2 コアなので少し変わりうる。最初の文はアプリが /chat を送ってから 1 文目の SSE が届くまで、合成は 1 文目を /synthesize に送って WAV を受け取り終えるまでである。

| 測ったもの | 結果 | 内訳と理由 |
|---|---|---|
| 最初の文が届くまで | 14 回で 0.77〜3.14 秒、中央値 1.25 秒 | relay 単体の最初のトークンが 0.78〜1.28 秒（4 回）で、大半はここ。残りは 1 文目が「。」で閉じるまでの生成 |
| 1 文の音声合成 | 13 回で 0.64〜1.62 秒、中央値 0.82 秒 | 文の長さにほぼ比例する。1.4 秒の音声で 0.89 秒、6.4 秒の音声で 1.58 秒 |
| Aniwaffle の地域とモデル | 日本リージョン（jp.aniwaffle.com）の Waffle Mono | 同じ文で、米国は 1.11 秒、日本は 0.80〜1.60 秒。Flash は日本で 1.37〜1.53 秒で、Mono より速くはなかった |

合成をもっと縮めるなら、Aniwaffle の `/v1/tts` に `"realtime": true` を付ける手がある（料金は 1.2 倍）。OpenAI 互換の口では付けられないので、AIAvatarKit の instant synthesizer で `/v1/tts` を呼ぶことになる。

## 手元で確かめる手順

秘密を復号した結果は、メモリ上の /run/user に置き、終わったら消す。

```sh
r=/run/user/$(id -u)/srdc; install -d -m 700 $r; umask 077
{ nix shell nixpkgs#sops nixpkgs#age -c sops --input-type dotenv --output-type dotenv \
    -d /home/ymat19/repos/SrdCompanion/deploy/secrets.enc.env \
    | grep -E '^(ANIWAFFLE_API_KEY|CLAUDE_CODE_OAUTH_TOKEN)='
  printf 'APP_TOKEN=%s\n' "$(OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) \
    NIXPKGS_ALLOW_UNFREE=1 nix shell --impure nixpkgs#_1password-cli -c op read 'op://SrdCompanion/Backend app token/password')"
} > $r/secrets.env
sed -n 's/^APP_TOKEN=\(.*\)/Authorization: Bearer \1/p' $r/secrets.env > $r/auth.h

cd backend
SECRETS_ENV=$r/secrets.env nice -n 19 docker compose -p srdc-dev up -d --build
curl -s localhost:8000/health    # status が ok になるまで数秒
```

Bearer なしと誤った Bearer は 401 になる。

```sh
curl -s -w ' %{http_code}\n' -X POST localhost:8000/chat -H 'Content-Type: application/json' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"こんにちは"}'
curl -s -w ' %{http_code}\n' -X POST localhost:8000/synthesize -H 'Authorization: Bearer wrong' \
  -H 'Content-Type: application/json' -d '{"text":"こんにちは"}'
```

/chat は SSE で、start、文ごとの chunk、final の順に届く。chunk の audio_data は空である。final の context_id を次の /chat に付けると、前の話を覚えている。

```sh
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -w '\n最初のバイト %{time_starttransfer}s 全体 %{time_total}s\n' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"私の好きな食べ物はカレーだよ。覚えておいてね。"}'
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","context_id":"<前の context_id>","text":"私の好きな食べ物、覚えてる？"}'
```

/synthesize は 1 文を WAV（16 bit、48 kHz、モノラル）で返す。

```sh
curl -s -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/synthesize \
  -d '{"text":"そっか、雨の日って、なんだか気持ちまで重くなるよね。","language":"ja-JP"}' \
  -o /tmp/voice.wav -w '%{http_code} %{time_total}s %{size_download}B %{content_type}\n'
```

最初の文が届くまでの秒数は、curl の time_starttransfer では測れない（start のイベントがすぐ返るため）。1 文目の chunk が届いた時刻を見る。

```sh
t0=$(date +%s%N); curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"ただいま。"}' \
  | while IFS= read -r line; do case "$line" in *'"type":"chunk"'*)
      echo "1 文目まで $(( ($(date +%s%N) - t0) / 1000000 )) ms"; break;; esac; done
```

終わったら止めて、秘密を消す。

```sh
docker compose -p srdc-dev down
rm -r $r
```
