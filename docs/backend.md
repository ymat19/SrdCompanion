# バックエンド

フェーズ 2 で作った、話しかけた文に Claude で答え、Nagi の声にするバックエンド。全体の中での位置は [architecture.md](architecture.md) にある。

## 形

compose で api と relay の 2 つのサービスを動かす。どちらも同じイメージ（ghcr.io/ymat19/srdcompanion-backend）で、実行するコマンドだけが違う。イメージを分けないのは、GHCR に新しいパッケージを作ると非公開から始まり、自宅のバックエンド用ホストが認証なしで pull できなくなるためである。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  APP["アプリ（ChatdollKit）<br/>AIAvatarKitService<br/>ReportingSpeechSynthesizer（AIAvatarKitSpeechSynthesizer を継承）"]:::stock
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
| [backend/server.py](../backend/server.py) | api。AIAvatarKit の STSPipeline（ChatGPTService と OpenAISpeechSynthesizer）と AIAvatarHttpServer を組み、エンドポイント POST /chat、POST /synthesize、GET /health を出す |
| [backend/character.md](../backend/character.md) | キャラクター定義。api がシステムプロンプトとして relay に渡す |
| [backend/face_emotions.json](../backend/face_emotions.json) | アバターに固有の表情 [face:名前] から Aniwaffle の感情タグへの対応。VRM の標準のプリセット（Joy、Sorrow、Angry）の分は server.py にある |
| [backend/relay.py](../backend/relay.py) | relay。OpenAI 互換のエンドポイント POST /v1/chat/completions で受け、Claude Code の返答をトークン単位で流す |
| [backend/compose.yaml](../backend/compose.yaml) | 2 サービスとボリュームの定義。ホストの deploy.sh がこれを実行する |
| [backend/logging.json](../backend/logging.json) | uvicorn のログの形。api と relay のログの各行に、時差つきの時刻を付ける |
| [backend/sentry_setup.py](../backend/sentry_setup.py) | api と relay が起動時に呼ぶ、Sentry の Python SDK の初期化 |

/chat は文を音声にせず、文字だけを返す。ChatdollKit は受信した文ごとに /synthesize を呼ぶので、/chat の側でも合成すると同じ文を 2 回合成することになる。AIAvatarHttpServer はこの切り替えを受け取らないため、server.py で STSPipeline を自分で組み、skip_tts_channels に http を指定している。

/synthesize は、AIAvatarKit の SynthesizeRequest のとおり text、language、style_info を受ける。アプリは返答の [face:名前] を `{"styled_text": "[face:Joy]"}` の形で style_info に入れる。server.py の AniwaffleSpeechSynthesizer は、AIAvatarKit の OpenAISpeechSynthesizer を継承し、style_mapper（`[face:Joy]` → happy、`[face:Sorrow]` → sad、`[face:Angry]` → angry）を parse_style で引いて、文を `<happy>…</happy>` のように閉じタグまで付けて包む（Aniwaffle は閉じていないタグを 400 で断る）。style_info が無い要求（ビルド 349 以前。style_info を送るのは、e07ecd6 を含む最初のビルド 350 から）と、表に無い名前（Neutral、Fun、これから足す表情）はタグなしで合成する。合成のたびに `Aniwaffle input: <happy>…</happy>`（タグが無ければ `untagged`）を DEBUG で出す（logging.json で server のロガーだけ DEBUG まで出す）。会話の文は出さない。Sentry の LoggingIntegration は INFO 以上だけを Sentry のログとブレッドクラムにするので、この行は Sentry に送られず、ふだんの /synthesize はエラーが無ければ Sentry に何も残さない。server のロガーの ERROR と、合成の例外（Aniwaffle につながらない等）は、今までどおり Sentry に届く。2026-12-14 にローカルで Sentry のエンドポイントの代わりを立て、Aniwaffle の名前を 127.0.0.1 に向けて /synthesize を失敗させ、例外のイベント（httpx.ConnectError）と uvicorn.error の ERROR のログが届き、DEBUG の行と合成する文が届かないことを確認した。感情タグは声が voice_tags の capability を持つときだけ効き、GET /v1/voices では Nagi を含む 22 件すべてが持つ（2026-12-14）。

声は、/synthesize の要求ごとに選べる。アプリが style_info の `voice` に声の ID（例 `builtin_voice_053`）を入れると、その声で合成する。`voice` が無い、空、文字でない、一覧（server.py の VOICE_IDS。Aniwaffle の内蔵の声のうち、オーナーの求めで女性の声だけの 11 人: Nagi 062、Poppy 053、Shiho 069、Indie 063、Yukino 065、Reika 066、Kohana 068、Ritsuka 048、Chinatsu 070、Maki 051、Miharu 067。番号は builtin_voice_ の後ろ）に無い ID のときは、それまでと同じ Nagi（VOICE_ID）になる。声の ID を送らないアプリは、そのまま動く。AIAvatarKit の /synthesize の要求にも合成のクラスにも声の ID の欄が無く、声は合成のインスタンスごとに決まるので、声ごとに AniwaffleSpeechSynthesizer を 1 つずつ作り、AIAvatarKit の SpeechSynthesizerRouter に登録して、route 関数（style_info の `voice` を読み、一覧にある ID だけを返す数行）で要求ごとに選ばせている。声は、その要求の `voice` だけで決まり、サーバーは選んだ声を覚えない。感情タグは、どの声でも同じ対応で付く。声の ID と名前の一覧を返す口は AIAvatarKit に無いので、足していない。アプリは、一覧を自分の設定に持つ。2026-12-15 に、ローカルで、Aniwaffle への送信だけを記録に替えて /synthesize を通し、11 人それぞれの ID でその ID の voice が送られること、`voice` なし、知らない ID、一覧に無い男性の声の ID、空、数、配列、null では Nagi の voice が送られること、声を指定しても [face:Joy] で happy のタグが付くことを見た。本物の Aniwaffle でも、11 人とも 200 で音声が返った。

character.md は、返答に入れるタグ（表情の [face:名前] と身振りの [anim:名前]）の書き方と、使える名前の一覧を教える。タグの数の制約は無い。前は「1 つの返答に 1〜2 個」（f89a956）、「合わせて 2 個まで」（a5c5c55）という制約を書いていたが、了承も根拠も無く入れたものだったので、2026-12-15 に全部外した（4cf5847）。間のタグ（[pause:秒]）は、2026-12-15 に、オーナーの指示で character.md から外した（下）。api は character.md をそのまま system として relay に渡し、relay もそのまま Claude Code のシステムプロンプトにする。タグを数えたり落としたりする処理は、コードに無い。

数の制約を外した文面で、ローカルで 5 個の発言を新しい会話として送ると、タグの数は、表情を一通り見せてと頼んだ返答で 20 個（表情 14、身振り 6）、身振りを順番に見せてと頼んだ返答で 15 個（身振り 15）、あいさつとうれしい報告で 3 個ずつ（表情 2、身振り 1）、悲しい話で 2 個だった。出た名前は、どれも一覧にあるもので、閉じていない括弧は無く、api が返す chunk の中でタグが割れたものも無かった。返答の中に、出せる数の制約を口にする文は無かった。

以下は、数の制約があったあいだの記録である（いまの文面には当てはまらない）。2026-12-15 に、ローカルで、種類の違う 10 個の発言を新しい会話として送って数えた。それまでの文面（種類ごとに「入れたいときは入れる」と例があり、合計の決まりは末尾の「多くて 1〜2 個」の 1 行だけ）では、10 個のうち 8 個の返答が 3 個以上で、そのうち 7 個は、表情と身振りと間を 1 個ずつ入れた形だった。合計の決まりをタグの説明の先頭に置き、「3 種類を合わせて数える」「1 個ずつ入れると 3 個になるので、そうしない」「間を入れる返答では、ほかのタグは 1 個だけ」と書いた文面では、同じ 10 個で、3 個以上の返答は 0 個（合計は 28 個から 14 個）だった。この 10 個では、間のタグは 1 個も出なかった。そこで同じ日に、間が合う場面の発言（話題を切り替える、ためらってから言う、長めに語る、短いお話、落ち着かせる、言いにくいこと、なぞなぞ、考え込む）を 8 個送って数えた。いまの文面では、8 個のうち 6 個の返答に間が 1 個入り（残りの 2 個は表情と身振り）、3 個以上の返答は 0 個だった。それまでの文面では、8 個とも間が入ったが、7 個が 3 個以上だった。間は、合う場面では、2 個までの中で出ている。返答は毎回変わるので、どれも 10 個と 8 個の結果で、いつも守られることまでは見ていない。

そのあと同じ日に、オーナーの指示で、間のタグを外した（Item 32）。character.md から、間に関わる記述（タグの説明の「間」、間の所と例、数え方の「3 種類」）を全部消し、タグは表情と身振りの 2 種類で、合わせて 2 個まで、とした（この数の制約は、そのあと外した。上）。ChatdollKit が [pause:秒] を間にする処理は、アプリに残っている（アプリは変えていない）が、character.md が教えないので、返答に出なくなる。外したあと、ローカルで 8 個の発言（前の 10 個のうちの 5 個と、間が合う場面の 3 個）を新しい会話として送り、[pause: は 8 個とも 0 個、3 個以上の返答は 0 個（タグの合計は 15 個で、表情 9、身振り 6）だった。本番の DB には、外す前の、[pause:秒] を含む返答が履歴として残っている。その会話の続きで、履歴をまねて間のタグが出ることがあるかは、見ていない。

長い説明を求める発言（料理の作り方を順番に、など）では、返答が 5〜6 文になり、文のあいだに改行や空行が入る。character.md の「ふつうは 1〜3 文」より長い。同じ発言を 3 回ずつ流すと、いまの文面でも、それまでの文面でも、3 回とも改行が入ったので、タグの決まりを書き直したせいではなく、前からある動きである。行の頭に番号や記号は付いていなかった。改行が読み上げと画面にどう出るかは、実機では見ていない。

会話の履歴は、api が /data/aiavatar.db（ボリューム history）に、AIAvatarKit の SQLiteContextManager で持つ（テーブル chat_histories。1 メッセージが 1 行）。履歴の束は要求の context_id ごとで、context_id が付いていないか、サーバーに行が 1 つも無い context_id なら、新しい context_id を作って返す。session_id と user_id は、履歴を引くのには使わない。LLM に渡すのは、その context_id の新しい方から 100 行（1 往復で 2 行なので 50 往復）までで、それより古い分は DB に残るが渡らない。要約はしない。

履歴の期限は外している。AIAvatarKit の既定では、1 時間より古い行を LLM に渡さない（SQLiteContextManager の context_timeout=3600）。server.py は、context_timeout=0 の SQLiteContextManager を ChatGPTService に渡している（0 以下だと、期限の条件が付かない）。アプリを開き直しても前の話の続きができるようにするための変更の 1 つ目で、アプリが context_id を保存して次の起動で付けるのは、次の回に行う（[ロードマップ](roadmap.md)の 6）。それまでは、アプリを開き直すと新しい context_id になり、新しい話になる。2026-12-15 に、ローカルで、Claude を呼ばない代わりの relay（受け取った messages の件数を返す）を立てて確認した。行の時刻を 2 時間前にすると、変更前は system といまの発言の 2 件だけが渡り、変更後は履歴の全部が渡った。変更前のコードで作った DB も、そのまま読めた。

同じ DB のテーブル performance_records に、1 往復ごとの所要時間と、要求と返答の本文（request_text、response_text）が入る（AIAvatarKit の STSPipeline の既定の動き）。ログにも Sentry にも出ないが、会話の本文は、chat_histories とこのテーブルの 2 か所に残る。どちらのテーブルも、行を消す処理は無く、増え続ける。

履歴の DB は、Docker の名前つきボリュームの中にだけある。自宅のホストでは、deploy.sh が /var/lib/srdcompanion/repo/backend で compose を実行するので、ボリュームの名前は backend_history で、ホスト（LXC）の rootfs の中の、Docker の既定の場所に置かれる。ホストの外へ写す処理は、deploy/host のスクリプトにも compose.yaml にも無い。Proxmox の側でバックアップを取っているかは、このリポジトリからは分からない。操作ごとに、履歴が残るかは次のとおり。

| 操作 | 履歴 |
|---|---|
| ふだんのデプロイ（deploy.sh の `docker compose up -d --remove-orphans` と、そのあとのイメージの整理） | 残る |
| コンテナの作り直し、`docker compose down`（-v なし）、`docker volume prune`（-a なし） | 残る |
| ホスト（LXC）の再起動 | 残る（ボリュームは rootfs の上にあり、起動時に消す処理は無い。再起動そのものでは試していない） |
| 同じ VMID で create.sh や setup.sh をもう一度実行する | 残る（create.sh は LXC の作成を飛ばし、setup.sh はボリュームに触らない） |
| `docker compose down -v`、`docker volume rm backend_history`、`docker volume prune -a` | 消える |
| LXC を消して作り直す、別の VMID で作る、rootfs が壊れる | 消える（新しいホストには引き継がれない） |

コンテナの作り直し、down、volume prune、down -v の 4 つは、2026-12-15 に、ローカルの小さな compose（名前つきボリュームが 1 つ）で実際に見た。Docker の文書でも、`docker compose down` が既定で消すのはコンテナとネットワークで、名前つきボリュームを消すのは `-v` を付けたときであり、`docker volume prune` が既定で消すのは名前の無いボリュームだけである。履歴が消えたあと、アプリが前の context_id を付けて送ると、サーバーはそれを知らないので新しい context_id を作り、エラーにはならずに新しい話になる。

## relay の作り

Agent SDK は Claude Code のプロセスを起こして話す。プロセスを起こしてから最初のトークンまでは、2026-12-13 のローカルの実測で控えなしが 1.25〜1.40 秒、控えありが 0.61〜0.78 秒だった。1 つのプロセスは会話を 1 本しか持てないので、relay は起動済みのプロセスを 1 つ控えに置き、リクエストが来たらそれを渡して使い捨て、すぐ次の控えを起こす。控えはシステムプロンプトとモデルの組ごとに作るので、再起動直後の最初の 1 回だけは控えが合わず遅い。

| 項目 | 設定 | 理由 |
|---|---|---|
| システムプロンプト | リクエストの system をそのまま使う | Claude Code の既定のプロンプトを外し、character.md だけにする |
| ツール | なし（tools=[]、MCP なし） | 会話にしか使わない |
| 設定ファイル | 読まない（setting_sources=[]、空の作業ディレクトリ） | ホストやローカルマシンの CLAUDE.md や設定を拾わない |
| 思考 | 無効 | 最初のトークンが遅れる |
| 会話の保存 | しない（--no-session-persistence） | 履歴は api の SQLite が持つ |
| 発言の展開 | しない（verbatim_prompts） | 利用者の発言の @path がファイル読み込みにならないようにする |

Agent SDK の ClaudeSDKClient.query は発言を 1 つ受け取るだけで、過去の assistant の発言を渡す引数がない。relay は、最後のユーザー発言の前に、それまでのやり取りを `<history>` で囲んで書き起こし、1 つの発言として渡す。

## 設定とシークレット

| 名前 | 使う所 | 値の置き場 |
|---|---|---|
| ANIWAFFLE_API_KEY | api（音声合成と起動時の確認） | 1Password の SrdCompanion / Aniwaffle / api_key |
| CLAUDE_CODE_OAUTH_TOKEN | relay（Claude Code） | 1Password の SrdCompanion / Claude Code |
| APP_TOKEN | api（アプリとの Bearer）、アプリ | 1Password の SrdCompanion / Backend app token / password |
| LLM_MODEL | api が relay に頼むモデル。sonnet | compose.yaml |
| RELAY_CHECK_MODEL | relay の起動時の確認に使うモデル。haiku | compose.yaml |
| SENTRY_DSN_BACKEND | api と relay（Sentry のプロジェクト srdcompanion-backend） | 1Password の SrdCompanion / Sentry DSN backend / dsn |

シークレットは、サービスごとのファイル（`$SECRETS_DIR/api.env` と `relay.env`）に上の表の「使う所」の名前だけを書き、compose.yaml の env_file に format: raw で渡す。raw は値を展開も解釈もしないので、`$` や引用符を含む値もそのまま渡る（Compose 2.30 から）。APP_TOKEN が無いと、api は誰も知らない乱数で全てのリクエストを断り、/health に出す。AIAvatarHttpServer は鍵が空だと認証を外すためである。

## /health

api の `GET /health` は認証なしで開け、起動時の確認の結果を返す。relay の結果も api が中継するので、relay を外に出さずに見られる。

| キー | 確認していること |
|---|---|
| app_token | APP_TOKEN が渡っている |
| aniwaffle | 起動時に GET /v1/voices が通り、選べる声（server.py の VOICE_IDS の 11 人）が全部ある。無い声があれば、その ID を出す |
| claude | relay が起動時に haiku で 1 往復でき、返事があった |
| sentry | SENTRY_DSN_BACKEND が無ければ disabled、Sentry の SDK を初期化できれば ok、DSN の形が不正なら invalid DSN。ok は実際に送れることまでは確認していない |
| status | 全部 ok（sentry は disabled も可）なら ok、確認中なら checking、それ以外は error |
| revision | イメージを作ったコミット |

## ログ

ログは docker のログと Sentry の 2 か所に出る。

| 置き場 | 中身 | 読み方 |
|---|---|---|
| docker のログ（ドライバは local） | api と relay の uvicorn のログ。各行に時差つきの時刻が付く。1 つのコンテナにつき 20MB のファイルを 5 つまで、圧縮してローテーションする | ホストで `docker logs backend-api-1`、`docker logs backend-relay-1` |
| Sentry（組織 tmp-on、プロジェクト srdcompanion-backend、環境 home、リリースはイメージのコミット） | 500 系の例外をイベントとして。INFO 以上のログを Sentry のログとして。どちらにも service（api か relay）が付く。イベントでは札（tag）、ログでは属性 | Sentry の画面か、`mise exec npm:sentry -- sentry issue list tmp-on/srdcompanion-backend`、`mise exec npm:sentry -- sentry log list tmp-on/srdcompanion-backend` |

docker の既定のドライバ json-file はログをローテーションせず、ホストのディスクを埋めていくので、Docker の勧めに従って local にしている。

Sentry の Python SDK（sentry-sdk 3.1.0）は、既定では要求の本文、要求元の IP、例外が起きた所のローカル変数、LLM の入出力まで送る。どれも会話の中身か個人の情報になるので、sentry_setup.py の data_collection で送らないようにしている。ヘッダは、名前に auth や token を含むもの（Authorization など）を SDK が `[Filtered]` に置き換える。アクセスログ（uvicorn.access）の行には要求元の IP が入るので、Sentry のログにもイベントの履歴（breadcrumb）にも含めない。AIAvatarKit は会話の文を INFO のログに出すが、そのロガーはルートの WARNING に従って INFO を記録しないので、Sentry にも行かない。ルートのレベルを INFO に上げると会話が Sentry に流れる。

アプリが送る sentry-trace と baggage のヘッダは、SDK の FastAPI の連携が受け取り、api のイベントとログに同じ trace_id を付ける。api が relay を呼ぶときはそのヘッダを付け直すので、relay の分も同じ trace_id になる。トレースのヘッダを付けるのは relay への呼び出しだけで、Aniwaffle には付けない。アプリの記録とは、trace_id で突き合わせる（`mise exec npm:sentry -- sentry log list tmp-on/<trace_id>`）。

2026-12-13 に、2 通りで確認した。ローカルでは Sentry のエンドポイントの代わりを立て、アプリ役が送った trace_id が relay の例外のイベントと api のエラーのログに付くこと、受け取ったイベントに APP_TOKEN、会話の文、要求元の IP が入っていないことを見た。本物の Sentry では、自宅のホストの起動時のログが記録され、ローカルから同じ設定の SDK で送った例外とエラーのログ（環境 dev-check）が、受け継いだ trace_id のまま記録された。ふだんの /chat と /synthesize は、エラーが無ければ Sentry に何も残さない（アクセスログは送らず、AIAvatarKit の INFO は記録されない）。区間（スパン）は、アプリがそのトレースを記録すると決めていれば SDK が送るが、本物の Sentry では、ホストの分もローカルの分も 3 分待ってトレースの一覧に出なかった。SDK 3.x は区間を span という新しい形で送り、このプロジェクトではそれがインジェストされていないと見ている（推測）。そのため、アプリのトレースの流れの図には、バックエンドの区間は出ない。

## 実測（2026-12-13）

音声会話の体感を決める 2 つの秒数を、ローカルマシンの docker と、自宅のバックエンド用ホストに LAN 越しにつないだ場合の両方で測った。最初の文はアプリが /chat を送ってから 1 文目の SSE を受信するまで、合成は 1 文目を /synthesize に送って WAV を受け取り終えるまでである。どちらも自宅の回線で Claude と Aniwaffle を呼ぶので、回線の条件は同じである。

| 測ったもの | ローカルマシンの docker | 自宅のホスト（LAN 越し） | 内訳と理由 |
|---|---|---|---|
| 最初の文を受信するまで | 14 回で 0.77〜3.14 秒、中央値 1.25 秒 | 11 回で 1.09〜3.95 秒、中央値 1.51 秒 | relay 単体の最初のトークンが 0.78〜1.28 秒（ローカルで 4 回）で、大半はここ。残りは 1 文目が「。」で閉じるまでの生成。どちらでも 1 回だけ 3 秒を超えたが、原因は突き止めていない |
| 1 文の音声合成 | 13 回で 0.64〜1.62 秒、中央値 0.82 秒 | 11 回で 0.61〜1.35 秒、中央値 0.77 秒 | 文の長さにほぼ比例する。1.4 秒の音声で 0.89 秒、6.4 秒の音声で 1.58 秒 |
| Aniwaffle の地域とモデル | 日本リージョン（jp.aniwaffle.com）の Waffle Mono | 同じ | 同じ文で、米国は 1.11 秒、日本は 0.80〜1.60 秒。Flash は日本で 1.37〜1.53 秒で、Mono より速くはなかった |

### Aniwaffle の呼び方の比較

Aniwaffle には、全文を送って音声を一括で受け取るエンドポイントが 2 つ（OpenAI 互換の `/v1/audio/speech` と独自の `/v1/tts`）と、文を送りながら音声の塊を順に受け取る WebSocket のエンドポイント `/v1/tts/stream` がある。`/v1/tts` は `"realtime": true` で処理の順番を先にでき（料金は 1.2 倍）、WebSocket はいつも realtime 扱いになる。いまの OpenAI 互換のエンドポイントを含む 4 通りを、api と同じイメージの中から呼んで比べた。日本リージョン、Nagi、Waffle Mono、48 kHz の 16 bit モノラルにそろえた。

一括の 3 通りは AIAvatarKit の音声合成クラスから呼んだ。`/v1/audio/speech` は api と同じ OpenAISpeechSynthesizer で、独自の `/v1/tts` は `create_instant_synthesizer` で包み、返ってくる PCM に `AudioConverter.pcm_to_wave` で WAV の頭を付け、3 通りとも同じ大きさの WAV が返った。接続を作る最初の 1 回は捨て、10 回とも毎回順番を入れ替えて交互に呼んだ。WebSocket は Python の websockets で直接つなぎ、毎回新しい接続で start、text、stop を送った。WebSocket の「再生を始められるまで」は、start を送ってから最初の塊を受信するまでである。接続にかかる時間（下の表の別の行）は、接続を先に開けておけば応答の外に出せる。

| 文 | 呼び方 | 再生を始められるまで（10 回） | 全部を受信するまで（中央値） |
|---|---|---|---|
| 短い文（音声 3.2 秒） | OpenAI 互換（いま） | 中央値 0.62 秒、0.57〜0.91 秒 | 0.62 秒 |
| 短い文 | /v1/tts、realtime なし | 中央値 0.76 秒、0.61〜1.21 秒 | 0.76 秒 |
| 短い文 | /v1/tts、realtime あり | 中央値 0.63 秒、0.58〜0.91 秒 | 0.63 秒 |
| 短い文 | WebSocket | 中央値 0.47 秒、0.42〜0.48 秒 | 2.24 秒 |
| 短い文 | WebSocket、接続から数えた場合 | 中央値 0.59 秒、0.55〜5.56 秒 | — |
| 長い文（音声 14.8 秒） | OpenAI 互換（いま） | 中央値 1.59 秒、1.13〜2.06 秒 | 1.59 秒 |
| 長い文 | /v1/tts、realtime なし | 中央値 1.49 秒、1.13〜2.04 秒 | 1.49 秒 |
| 長い文 | /v1/tts、realtime あり | 中央値 1.45 秒、1.08〜2.10 秒 | 1.45 秒 |
| 長い文 | WebSocket | 中央値 0.55 秒、0.52〜0.64 秒 | 12.99 秒 |
| 長い文 | WebSocket、接続から数えた場合 | 中央値 0.69 秒、0.61〜0.75 秒 | — |

一括の 3 通りの差は揺れの幅に収まり、realtime を付けても速くならなかった。同じ回どうしで比べても、realtime ありと OpenAI 互換の差の中央値は、短い文で 0.00 秒、長い文で −0.08 秒（realtime ありが速かったのは 10 回中 4 回と 6 回）だった。Aniwaffle が応答を返し始めるまでの時間は 3 通りでほぼ同じで、短い文で 0.52〜0.62 秒、長い文で 0.98〜1.12 秒だった。残りは WAV の本文を受け取る時間で、長い文では 0.4〜0.6 秒かかり、ここが揺れの大半を占める。realtime は混んでいるときに順番を先にする仕組みなので、測った時間帯の Aniwaffle は空いていて差が出なかったと見ている（推測）。

WebSocket は、最初の塊が文の長さによらず 0.4〜0.6 秒で受信でき、揺れも小さい。代わりに、全部を受信するまでは音声の長さに近い時間がかかる。塊は音声の 1.44 倍（短い文）、1.14 倍（長い文）の速さで受信できるので、平均では再生に追い越されないが、塊ごとの間隔は測っておらず、途中で音が途切れないかは確認していない。接続は 22 回中 20 回が 0.08〜0.17 秒で、0.50 秒と 5.09 秒が 1 回ずつあった。接続を開けたまま 5 秒、30 秒待ってから start を送っても通ったので、次の文のために接続を先に開けておける。ただし 1 本の接続で受けられる要求は 1 回だけで、finish のあとはサーバーが閉じる。

会話の 1 文目は、ここまでの /chat の実測では音声 1.3〜6.7 秒の長さだった。いまの形との差は、短い文（音声 3.2 秒）で 0.15 秒、長い文（音声 14.8 秒）で 1.04 秒（どちらも中央値どうし、接続を先に開けた場合）で、ふだんの 1 文目では 0.2〜0.5 秒ほど縮むと見ている（間の長さは測っておらず、推測）。

## ローカルで確認する手順

シークレットは、[development.md の「シークレットを読む」](development.md#シークレットを読む)の手順で、APP_TOKEN と ANIWAFFLE_API_KEY を `$r/api.env` に、CLAUDE_CODE_OAUTH_TOKEN を `$r/relay.env` に読んでから（grep の名前と出力先を変えて 2 回）、次を実行する。SENTRY_DSN_BACKEND は読まない。ローカルから送ったものが、自宅のホストの記録（環境 home）と混ざるためである。

```sh
sed -n 's/^APP_TOKEN=\(.*\)/Authorization: Bearer \1/p' $r/api.env > $r/auth.h

cd backend
SECRETS_DIR=$r nice -n 19 docker compose -p srdc-dev up -d --build
curl -s localhost:8000/health    # status が ok になるまで数秒
```

Bearer なしと誤った Bearer は 401 になる。

```sh
curl -s -w ' %{http_code}\n' -X POST localhost:8000/chat -H 'Content-Type: application/json' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"こんにちは"}'
curl -s -w ' %{http_code}\n' -X POST localhost:8000/synthesize -H 'Authorization: Bearer wrong' \
  -H 'Content-Type: application/json' -d '{"text":"こんにちは"}'
```

/chat は SSE で、start、文ごとの chunk、final の順に受信する。chunk の audio_data は空である。final の context_id を次の /chat に付けると、前の話を覚えている。

```sh
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -w '\n最初のバイト %{time_starttransfer}s 全体 %{time_total}s\n' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"私の好きな食べ物はカレーだよ。覚えておいてね。"}'
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","context_id":"<前の context_id>","text":"私の好きな食べ物、覚えてる？"}'
```

/synthesize は 1 文を WAV（16 bit、48 kHz、モノラル）で返す。声色を付けるなら、`"style_info":{"styled_text":"[face:Joy]"}` を足す（docker logs で `Aniwaffle input: <happy>…</happy>` が出る）。

```sh
curl -s -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/synthesize \
  -d '{"text":"そっか、雨の日って、なんだか気持ちまで重くなるよね。","language":"ja-JP"}' \
  -o /tmp/voice.wav -w '%{http_code} %{time_total}s %{size_download}B %{content_type}\n'
```

最初の文を受信するまでの秒数は、curl の time_starttransfer では測れない（start のイベントがすぐ返るため）。1 文目の chunk を受信した時刻を見る。

```sh
t0=$(date +%s%N); curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"ただいま。"}' \
  | while IFS= read -r line; do case "$line" in *'"type":"chunk"'*)
      echo "1 文目まで $(( ($(date +%s%N) - t0) / 1000000 )) ms"; break;; esac; done
```

終わったら止めて、シークレットを消す。

```sh
docker compose -p srdc-dev down
rm -r $r
```

## 自宅のホストで確認する

上の curl は、`localhost:8000` を `<ホスト名>.local:8000` に変えれば、自宅の LAN の中からそのまま使える。iPhone では、自宅の Wi-Fi につないだまま Safari で `http://<ホスト名>.local:8000/health` を開き、status、app_token、aniwaffle、claude がすべて ok で、revision が main で backend/ を最後に変えたコミットになっていれば、api と relay が動いていてシークレットも通っている（backend/ の変わらない push では、ホストのイメージは切り替わらず、revision もそのまま）。

ホストが新しいイメージに切り替わる間は、api と relay のコンテナが入れ替わるので、要求が通らない時間がある。2026-12-15 に /health を 1 秒おきに見たときは、約 7 秒だった（relay に届かない error が 1 回、応答なしが約 4 秒、新しいイメージの checking が 1 回）。その間に話しかけると、返答はエラーになる。
