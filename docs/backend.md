# バックエンド

フェーズ 2 で実装したバックエンドで、利用者が話しかけた文に Claude で返答し、Nagi の声で音声合成する。システム全体での位置付けは [architecture.md](architecture.md) に書いている。

## 形

compose で、api と relay の 2 つのサービスを動かす。どちらも同じイメージ（ghcr.io/ymat19/srdcompanion-backend）を使い、実行するコマンドだけが異なる。イメージを分けない理由は、次のとおりである。GHCR に新しいパッケージを作成すると、最初は非公開になる。そうなると、自宅のバックエンド用ホストが、認証なしで pull できなくなる。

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

| ファイル | 役割 |
|---|---|
| [backend/server.py](../backend/server.py) | api。AIAvatarKit の STSPipeline（ChatGPTService と OpenAISpeechSynthesizer）と AIAvatarHttpServer を組み合わせ、エンドポイント POST /chat、POST /synthesize、GET /health を提供する。AIAvatarKit の StreamSpeechRecognitionServer で、WebSocket のエンドポイント /ws/stt も提供する（後述の「/ws/stt」） |
| [backend/Dockerfile](../backend/Dockerfile) | イメージのビルド。/ws/stt が使う 3 つのモデルを、ビルド時に /models に取得する |
| [backend/character.md](../backend/character.md) | キャラクター定義。api がシステムプロンプトとして relay に渡す |
| [backend/face_emotions.json](../backend/face_emotions.json) | アバターに固有の表情 [face:名前] と、Aniwaffle の感情タグとの対応表。VRM の標準プリセット（Joy、Sorrow、Angry）の対応は、server.py に定義している |
| [backend/relay.py](../backend/relay.py) | relay。OpenAI 互換のエンドポイント POST /v1/chat/completions で要求を受け、Claude Code の返答をトークン単位でストリーミングする |
| [backend/compose.yaml](../backend/compose.yaml) | 2 サービスとボリュームの定義。ホストの deploy.sh がこれを実行する |
| [backend/logging.json](../backend/logging.json) | uvicorn のログの書式。api と relay のログの各行に、タイムゾーン付きの時刻を付ける |
| [backend/sentry_setup.py](../backend/sentry_setup.py) | api と relay が起動時に呼び出す、Sentry の Python SDK の初期化処理 |

/chat は、文を音声合成せず、テキストだけを返す。ChatdollKit は受信した文ごとに /synthesize を呼ぶため、/chat でも合成すると、同じ文を 2 回合成することになる。AIAvatarHttpServer は、この切り替えの指定を受け付けない。そのため、server.py で STSPipeline を直接構築し、skip_tts_channels に http を指定している。

/synthesize は、AIAvatarKit の SynthesizeRequest の定義どおり、text、language、style_info を受け取る。アプリは、返答の [face:名前] を `{"styled_text": "[face:Joy]"}` の形式で style_info に設定する。server.py の AniwaffleSpeechSynthesizer は、AIAvatarKit の OpenAISpeechSynthesizer を継承している。parse_style で style_mapper（`[face:Joy]` → happy、`[face:Sorrow]` → sad、`[face:Angry]` → angry）を参照し、文を `<happy>…</happy>` のように、閉じタグまで付けて囲む（Aniwaffle は、閉じていないタグを 400 で拒否する）。次の 2 つの場合は、タグなしで合成する。1 つは、style_info が無い要求である（ビルド 349 以前。style_info を送るのは、e07ecd6 を含む最初のビルド 350 からである）。もう 1 つは、対応表に無い名前である（Neutral、Fun、今後追加する表情）。

合成のたびに、`Aniwaffle input: <happy>…</happy>`（タグが無ければ `untagged`）を DEBUG レベルで出力する（logging.json で、server のロガーだけを DEBUG まで出力する設定にしている）。会話の文は出力しない。Sentry の LoggingIntegration は、INFO 以上だけを Sentry のログとブレッドクラムにする。そのため、この行は Sentry に送信されず、通常の /synthesize は、エラーが無ければ Sentry に何も残さない。server のロガーの ERROR と、合成時の例外（Aniwaffle に接続できない、など）は、従来どおり Sentry に送信される。

2026-12-14 に、ローカルで次の確認をした。Sentry のエンドポイントのスタブを起動し、Aniwaffle のホスト名を 127.0.0.1 に向けて、/synthesize を失敗させた。その結果、例外のイベント（httpx.ConnectError）と、uvicorn.error の ERROR ログは、スタブに届いた。DEBUG の行と、合成する文は届かなかった。

感情タグは、声が voice_tags の capability を持つときにだけ有効である。GET /v1/voices では、Nagi を含む 22 件すべてが、この capability を持っていた（2026-12-14）。

声は、/synthesize の要求ごとに選択できる。アプリが style_info の `voice` に声の ID（例 `builtin_voice_053`）を設定すると、その声で合成する。`voice` が無い場合、空の場合、文字列でない場合、一覧に無い ID の場合は、従来と同じ Nagi（VOICE_ID）で合成する。一覧は server.py の VOICE_IDS である。Aniwaffle に内蔵された声のうち、オーナーの要望により、女性の声の 11 人だけを登録している（Nagi 062、Poppy 053、Shiho 069、Indie 063、Yukino 065、Reika 066、Kohana 068、Ritsuka 048、Chinatsu 070、Maki 051、Miharu 067。番号は、builtin_voice_ に続く部分である）。声の ID を送らないアプリも、そのまま動作する。

AIAvatarKit には、/synthesize の要求にも、音声合成クラスにも、声の ID を指定する項目が無い。声は、音声合成クラスのインスタンスごとに決まる。そこで、声ごとに AniwaffleSpeechSynthesizer のインスタンスを 1 つずつ生成し、AIAvatarKit の SpeechSynthesizerRouter に登録している。要求ごとの選択は、route 関数（style_info の `voice` を読み、一覧にある ID だけを返す数行）で行う。声は、その要求の `voice` だけで決まり、サーバーは選択された声を保持しない。感情タグは、どの声でも同じ対応で付く。声の ID と名前の一覧を返すエンドポイントは AIAvatarKit に無いため、追加していない。アプリは、一覧を自身の設定として保持する。

2026-12-15 に、ローカルで、Aniwaffle への送信だけを、送信内容を記録する処理に置き換えて、/synthesize を呼び出した。次のことを確認した。11 人それぞれの ID を指定すると、その ID の voice が送信される。`voice` なし、未知の ID、一覧に無い男性の声の ID、空、数値、配列、null では、Nagi の voice が送信される。声を指定しても、[face:Joy] で happy のタグが付く。実際の Aniwaffle でも、11 人とも 200 で音声が返った。

character.md には、返答に付けるタグ（表情の [face:名前] と身振りの [anim:名前]）の書式と、使用できる名前の一覧を書いている。タグの数に制約は無い。以前は、「1 つの返答に 1〜2 個」（f89a956）、「合わせて 2 個まで」（a5c5c55）という制約を書いていた。これらは、了承も根拠も無いまま追加したものだったため、2026-12-15 にすべて削除した（4cf5847）。間のタグ（[pause:秒]）は、2026-12-15 に、オーナーの指示で character.md から削除した（後述）。api は、character.md をそのまま system として relay に渡す。relay も、それをそのまま Claude Code のシステムプロンプトにする。タグを数える処理も、タグを取り除く処理も、コードには無い。

数の制約を削除した文面で、ローカルで 5 個の発言を、それぞれ新しい会話として送信した。タグの数は、次のとおりだった。表情をひととおり見せるよう頼んだ返答で 20 個（表情 14、身振り 6）。身振りを順番に見せるよう頼んだ返答で 15 個（身振り 15）。あいさつと、うれしい報告で 3 個ずつ（表情 2、身振り 1）。悲しい話で 2 個。出力された名前は、すべて一覧にあるものだった。閉じていない括弧は無く、api が返す chunk の途中でタグが分割されたものも無かった。返答の中に、使用できる数の制約に言及する文は無かった。

以下は、数の制約があった期間の測定結果である（現在の文面には当てはまらない）。2026-12-15 に、ローカルで、種類の異なる 10 個の発言を、それぞれ新しい会話として送信して数えた。

それまでの文面には、タグの種類ごとに「入れたいときは入れる」という説明と例があり、合計についての規定は、末尾の「多くて 1〜2 個」の 1 行だけだった。この文面では、10 個のうち 8 個の返答でタグが 3 個以上になり、そのうち 7 個は、表情、身振り、間を 1 個ずつ付けていた。

そこで、文面を次のように変更した。合計についての規定を、タグの説明の先頭に置く。そして、「3 種類を合わせて数える」「1 個ずつ入れると 3 個になるので、そうしない」「間を入れる返答では、ほかのタグは 1 個だけ」と書く。変更後の文面では、同じ 10 個の発言で、3 個以上の返答は 0 個だった（合計は 28 個から 14 個に減った）。

この 10 個では、間のタグは 1 個も出力されなかった。そこで同じ日に、間が合う場面の発言（話題を切り替える、ためらってから言う、長めに語る、短いお話、落ち着かせる、言いにくいこと、なぞなぞ、考え込む）を 8 個送信して数えた。変更後の文面では、8 個のうち 6 個の返答に間が 1 個入り（残りの 2 個は表情と身振り）、3 個以上の返答は 0 個だった。それまでの文面では、8 個すべてに間が入ったが、7 個が 3 個以上だった。間は、合う場面では、2 個までという制約の範囲内で出力されている。返答は毎回変わる。いずれの結果も、10 個と 8 個の発言から得たものであり、常に守られることまでは確認していない。

その後、同じ日に、オーナーの指示で、間のタグを削除した（Item 32）。character.md から、間に関する記述（タグの説明の「間」、間の項目と例、数え方の「3 種類」）をすべて削除した。タグは表情と身振りの 2 種類とし、合わせて 2 個までとした（この数の制約は、その後に削除した。前述）。ChatdollKit が [pause:秒] を間として処理する実装は、アプリに残っている（アプリは変更していない）。ただし、character.md に書いていないため、返答には出力されなくなる。削除後、ローカルで 8 個の発言（先の 10 個に含まれる 5 個と、間が合う場面の 3 個）を、それぞれ新しい会話として送信した。[pause: は 8 個とも 0 個で、3 個以上の返答は 0 個だった（タグの合計は 15 個で、表情 9、身振り 6）。本番の DB には、削除前の、[pause:秒] を含む返答が履歴として残っている。その会話の続きで、履歴にならって間のタグが出力されることがあるかは、確認していない。

長い説明を求める発言（料理の作り方を順番に、など）では、返答が 5〜6 文になり、文の間に改行や空行が入る。これは、character.md の「ふつうは 1〜3 文」より長い。同じ発言を 3 回ずつ送信すると、現在の文面でも、それまでの文面でも、3 回とも改行が入った。したがって、タグの規定を書き直したことが原因ではなく、以前からの動作である。行頭に番号や記号は付いていなかった。改行が、読み上げと画面にどう反映されるかは、実機では確認していない。

会話履歴は、api が AIAvatarKit の SQLiteContextManager を使って、/data/aiavatar.db（ボリューム history）に保存する（テーブル chat_histories。1 メッセージが 1 行）。履歴は、要求の context_id ごとに分かれる。context_id が付いていない場合と、その context_id の行がサーバーに 1 つも無い場合は、新しい context_id を生成して返す。session_id と user_id は、履歴の検索には使わない。api は、その context_id の行を新しい順に 100 行（50 往復）まで relay に送るが、relay は最後のユーザー発言だけを使う。LLM が見る履歴は、Claude Code のセッション（後述の「relay の作り」）が持つ。

履歴の有効期限は、無効にしている。AIAvatarKit の既定では、1 時間より古い行を LLM に渡さない（SQLiteContextManager の context_timeout=3600）。server.py は、context_timeout=0 を指定した SQLiteContextManager を ChatGPTService に渡している（0 以下を指定すると、期限の条件が付かない）。これは、アプリを開き直しても前の会話を続けられるようにする変更の 1 つ目である。アプリが context_id を保存し、次回の起動時に付与する変更は、1aa1335 の ConversationContextStore で行った（[architecture.md](architecture.md)）。

2026-12-15 に、ローカルで、Claude を呼び出さないスタブの relay（受け取った messages の件数を返す）を起動して確認した。行の時刻を 2 時間前にすると、変更前は、system と今回の発言の 2 件だけが渡った。変更後は、履歴のすべてが渡った。変更前のコードで作成した DB も、そのまま読み込めた。

同じ DB のテーブル performance_records には、1 往復ごとの所要時間と、要求と返答の本文（request_text、response_text）が保存される（AIAvatarKit の STSPipeline が既定で行う動作）。本文は、ログにも Sentry にも出力されない。ただし、会話の本文は、chat_histories とこのテーブルの 2 か所に残る。どちらのテーブルにも、行を削除する処理は無く、行は増え続ける。

履歴の DB は、Docker の名前付きボリュームの中にだけ存在する。自宅のホストでは、deploy.sh が /var/lib/srdcompanion/repo/backend で compose を実行する。そのため、ボリューム名は backend_history になり、ホスト（LXC）の rootfs 内にある、Docker の既定のディレクトリに保存される。ホストの外部へコピーする処理は、deploy/host のスクリプトにも compose.yaml にも無い。Proxmox 側でバックアップを取得しているかどうかは、このリポジトリからは分からない。操作ごとに履歴が残るかどうかは、次の表のとおりである。

| 操作 | 履歴 |
|---|---|
| 通常のデプロイ（deploy.sh の `docker compose up -d --remove-orphans` と、それに続くイメージの整理） | 残る |
| コンテナの再作成、`docker compose down`（-v なし）、`docker volume prune`（-a なし） | 残る |
| ホスト（LXC）の再起動 | 残る（ボリュームは rootfs 上にあり、起動時に削除する処理は無い。実際の再起動では確認していない） |
| 同じ VMID で、create.sh や setup.sh を再実行する | 残る（create.sh は LXC の作成をスキップし、setup.sh はボリュームを変更しない） |
| `docker compose down -v`、`docker volume rm backend_history`、`docker volume prune -a` | 消える |
| LXC を削除して再作成する、別の VMID で作成する、rootfs が破損する | 消える（新しいホストには引き継がれない） |

コンテナの再作成、down、volume prune、down -v の 4 つは、2026-12-15 に、ローカルの小規模な compose（名前付きボリュームが 1 つ）で実際に確認した。Docker の文書にも、次のように書かれている。`docker compose down` が既定で削除するのはコンテナとネットワークで、名前付きボリュームを削除するのは `-v` を付けたときである。`docker volume prune` が既定で削除するのは、名前の無いボリュームだけである。履歴が消えたあとに、アプリが以前の context_id を付けて送信した場合、サーバーにはその context_id の行が無いため、新しい context_id を生成する。エラーにはならず、新しい会話になる。

## relay の作り

Agent SDK は、Claude Code のプロセスを起動して通信する。プロセスを起動してから最初のトークンまでの時間は、2026-12-13 のローカルでの実測で、予備のプロセスが無い場合が 1.25〜1.40 秒、ある場合が 0.61〜0.78 秒だった。1 つのプロセスは、会話を 1 つしか扱えない。

会話の履歴は、Claude Code のセッションに持たせる（Item 49）。api は、aiavatar の ChatGPTService.edit_chat_completion_params で、会話の context_id を OpenAI の metadata に入れて relay に送る。relay は、最後のユーザー発言だけを渡す。会話と Claude Code のセッションの対応は、SDK の tag_session でセッションに付けた context_id のタグで持つ（自前の表は作らない）。

| 要求の状態 | relay の処理 |
|---|---|
| 同じ会話のプロセスが残っている | そのプロセスに続けて query する（relay.py の Conversations。残すのは直近の 1 つだけ）。残るのは、答え終えたプロセス、relay の起動時に直近のセッション（list_sessions）を resume で接続しておいたもの、途中で切れた要求のプロセス（interrupt で生成を止めたもの）である |
| 会話のセッションがある | resume で接続する。探す順は、ID が context_id のセッション（get_session_info。b63b3b2〜b4339e6 で、セッション ID を context_id にして始めたもの）、次に list_sessions でタグが context_id のセッション |
| 会話のセッションが無い（新しい会話） | 起動しておいた予備のプロセス（Pool の spare。保存する）で答える |
| context_id が無い（起動時の確認） | 保存しない Claude Code で答える。予備を使うと、確認のセッションが保存され、探す対象と直近のセッションに混ざるため |

答え終えるたびに、そのセッションに tag_session で context_id のタグを付け直す。list_sessions は、タグを transcript の末尾 64KB（SDK の LITE_READ_BUF_SIZE）からしか読まないので、最初の 1 回だけでは、会話が長くなるとタグを読めなくなる。tag_session は、ファイルを O_WRONLY | O_APPEND で開いて追記する。relay がタグを付けるのは、ResultMessage を受け取ったあと（そのプロセスが次の query まで書かない間）だけである。

resume は、接続するときにしか指定できない。新しい context_id は、api の aiavatar が要求を受けてから uuid4 で作るので（STSPipeline。作り方を差し替えるフックは無い）、前もってその ID でプロセスを用意できない。そのため、新しい会話は、会話を決めずに起動しておいた予備のプロセスで答え、あとからタグで対応を付ける。SDK の fork_session は、移し先の ID を指定できないので、セッションを context_id の名前に移す方法は無い。

ほかに、次の 2 つの場面で、次の要求の前にプロセスを用意しておく。

- relay の起動時: 予備のプロセスと、直近のセッションを resume したプロセスを、character.md と LLM_MODEL（api と同じ値）で接続しておく。アプリは context_id を保存して同じ会話を続けるので、再起動の直後の要求は、たいてい直近のセッションの続きになる。要求のシステムプロンプトかモデルが違えば、使わずに接続し直す。
- 途中で切れた要求（アプリの取り消し）のあと: SDK の interrupt で生成を止め、同じプロセスを残す。止めずに閉じると、SDK の disconnect は、プロセスが応答を書き終えて終了するのを最長 5 秒待つ（ローカルで 4.4〜4.6 秒かかった）。ResultMessage を受け取ったあとの失敗では、閉じてから resume で接続しておく。

resume が失敗した場合は、予備のプロセスで新しいセッションとして答え直す。対象は、resume の接続の例外と、resume したプロセスが最初の文を返す前に出した例外（ResultMessage の is_error を含む）である。答え直したセッションにも context_id のタグを付けるので、list_sessions（新しい順）で次から先に見つかる。アプリは、起動してから最初の返事を受け取るまで、保存した context_id を毎回付けるので、答え直さないと、同じセッションを探して同じ失敗を繰り返す。

2026-12-16 に、ローカルで、transcript を壊して resume を試した（会話ごとに 2 回送った）。どの場合も、要求は失敗しなかった。

| 壊し方 | 結果 |
|---|---|
| 末尾に JSON でない行を足した | Claude Code が読み飛ばして resume した。前の内容を答えた |
| 末尾の行を途中で切った | 同上（1 回目は 2.69 秒、2 回目は 0.86 秒） |
| 最初の発言の行とタグの行を残し、間を形の合わない JSON（message が null の assistant の行）にした | 同上 |
| 全部の行を JSON でない行にした、空にした、タグの行だけを残してほかの行を壊した | list_sessions がセッションを返さなかった（要約を取り出せないセッションは一覧に出ない）。予備のプロセスで新しく始めて答え、タグを付け直した。前の内容は覚えていなかった |

resume そのものが失敗する条件は、作れなかった。そのため、答え直す処理は、relay のコンテナの中で relay.py を読み込み、connect と query を例外にする差し替えで確認した。resume の接続の失敗と、resume したプロセスのクエリーの失敗のどちらでも、予備のプロセスで答え直し（返答 44 文字）、そのあと find_session が見つけるセッションは、答え直した新しいセッションに変わった。

| 項目 | 設定 | 理由 |
|---|---|---|
| システムプロンプト | リクエストの system をそのまま使う | Claude Code の既定のプロンプトを使わず、character.md だけにする |
| ツール | なし（tools=[]、MCP なし） | 会話にしか使わない |
| 設定ファイル | 読まない（setting_sources=[]、空の作業ディレクトリ） | ホストやローカルマシンの CLAUDE.md や設定を読み込まない |
| 思考 | 無効 | 有効にすると、最初のトークンが遅れる |
| 会話の保存 | する（CLAUDE_CONFIG_DIR=/data/claude、作業ディレクトリ RELAY_WORKDIR=/data/workdir。ボリューム sessions） | 次の要求で resume する。transcript の名前は作業ディレクトリから決まるので、再起動しても同じ場所にする |
| 発言の展開 | しない（verbatim_prompts） | 利用者の発言の @path がファイル読み込みにならないようにする |

以前は、過去のやり取りを `<history>` の中に `<user>…</user>` と `<assistant>…</assistant>` で書き起こして、1 つの発言として渡していた。ビルド 414 で、LLM がこの書式をまねて返答の末尾に「</assistant>」を書き、それが音声合成に渡った（2026-12-15 23:40 UTC。FMOD のエラー）。Agent SDK のストリーミング入力が受けるのは user のメッセージだけで、役割つきの履歴を渡す方法は無い。そのため、セッションの resume に替えた。

2026-12-16 に、ローカルで、同じ 17 個の発言を main（書き起こし）と resume の両方に送り、1 文目の chunk を受信するまでの秒を測った（/chat の呼び出しは、main と resume の比較の 34 回、再起動の確認の 5 回。起動時の接続、interrupt、長い会話の計測で、さらに 143 回。ほかに、relay の起動時の確認（haiku）が 16 回）。

| 場面 | main | resume |
|---|---|---|
| 同じ会話の続き（7 回） | 中央値 0.83 秒（0.76〜0.96） | 中央値 0.83 秒（0.79〜1.18） |
| 新しい会話の 1 回目（3 回） | 0.79 秒（0.76〜0.85） | 1.39 秒（1.38〜1.42） |
| 別の会話に切り替えた直後（6 回） | 0.80 秒（0.75〜0.94） | 1.44 秒（1.39〜1.61） |
| relay を再起動した直後、直近の会話の続き（3 回） | 測っていない | 起動時に接続しておく前 1.87 秒（1.39〜1.98）、あと 0.91 秒（0.87〜1.03） |
| 途中で切れた要求の次（3 回） | 測っていない | interrupt を使う前 1.82〜2.26 秒、あと 0.93 秒（0.88〜0.94） |

長い会話では、短い発言で 100 往復して測った。同じ会話の続きの 1 文目は、2〜10 往復目、41〜50 往復目、91〜100 往復目のどれも中央値 0.94 秒で、遅くならなかった。別の会話をはさんで resume したときは、50 往復（transcript 236KB）で 1.48〜1.60 秒、100 往復（491KB）で 1.59〜1.80 秒だった。100 往復でも、最初に伝えた内容を答えた。

返答に「</」が出た回数は、どちらも 0 回だった。会話の最初に伝えた内容を、別の会話に切り替えたあとと、relay を再起動したあとでも、答えに含めた。resume で遅くなる約 0.6 秒は、プロセスを要求のあとに起動するためで、新しい会話（resume しない）でも同じだけ遅い。直近でない会話に切り替えた直後は、前もってプロセスを用意できないので、この遅れが残る。新しい会話の 1 回目は、このあとの実装（予備のプロセスで始め、タグで対応を付ける）で、遅れを無くした（次の表）。

2026-12-16 に、タグで探す実装（新しい会話を予備のプロセスで始める）を、ローカルで測った（/chat の呼び出し 43 回、relay の起動時の確認（haiku）4 回。壊した transcript、答え直す処理、main との 12 回ずつの比較で、さらに /chat 56 回、haiku 3 回）。

| 場面 | 1 文目まで | relay の処理 |
|---|---|---|
| 新しい会話の 1 回目（3 回） | 0.87〜1.05 秒（resume だけの実装では 1.38〜1.42 秒） | 予備のプロセスで始めた |
| 新しい会話の 1 回目、main と同じ条件で 12 回ずつ（6 秒あけて「ただいま。」を送った） | 中央値 0.820 秒（0.787〜0.888）。main（c366d91）は中央値 0.817 秒（0.779〜1.602。1.602 秒は、起動の直後で予備が無かった 1 回目） | 予備のプロセスで始めた。探索は 0.005〜0.009 秒 |
| 同じ会話の続き（5 回） | 中央値 0.80 秒（0.73〜1.07） | 残したプロセスを使った |
| relay を再起動した直後、直近の会話の続き（3 回。予備で始めた会話） | 0.80〜0.92 秒 | 起動時に用意したプロセスを使った |
| 別の会話からの切り替え（6 回） | 1.37〜1.90 秒 | タグで探して resume した |
| 22 往復（transcript 122KB）のあと、別の会話をはさんで戻った | 1.76 秒 | タグで探して resume した。最初に伝えた内容を答えた |

list_sessions でタグを探す時間は、セッション数に比例した（見つからない context_id を探した、全件を読む場合。122KB の transcript をコピーして数を増やした）。3 件で 0.002 秒、10 件で 0.007 秒、100 件で 0.05 秒、1,000 件で 0.49〜0.50 秒。新しい会話は、全件を探してから予備のプロセスで始めるので、この時間が 1 文目までの秒に足される。アプリが新しい会話を始めるのは、アプリを開いたまま 10 分以上話さなかったあとの最初の発話で（ChatdollKit の contextTimeout 600 秒）、2026-12-09〜16 の 7 日間で 5 回だった。

既存の会話の履歴（api の SQLite）は、Claude Code のセッションに移せない（Agent SDK に、メッセージの列からセッションを作る関数が無い）。この変更を入れたあと、既存の context_id の最初の要求は新しいセッションで始まり、それより前の履歴は LLM に渡らない。

## /ws/stt

api は、WebSocket のエンドポイント /ws/stt で、マイクの音声を受信し、音声認識と、発話の終わりの判定を行う（Item 47）。AIAvatarKit の StreamSpeechRecognitionServer が提供するルーターを、server.py が FastAPI に登録している。アプリは、ChatdollKit の AIAvatarKitStreamSpeechListener で、マイクの音声をここに送信する（[architecture.md](architecture.md) の「1 回の会話で起きること」）。/ws/stt を追加する前と比べて、api のメモリ（後述）と、イメージのサイズ（1.58GB から 2.55GB）が増えた。

無音の長さだけで発話の終わりを決めると、発話の途中で間が空いたときに、そこで発話が確定する。AIAvatarKit には、認識した文から発話の終わりを判定する turn end gate があるので、判定をバックエンドに移した。

| 項目 | 内容 |
|---|---|
| 認証 | APP_TOKEN。`Authorization: Bearer <APP_TOKEN>` か、Sec-WebSocket-Protocol の `Authorization.<base64 にした APP_TOKEN>`。一致しなければ、接続を 403 で拒否する |
| アプリが送信する電文 | `{"type":"start","session_id":…}`、`{"type":"data","session_id":…,"audio_data":<base64>}`（16 kHz、16 bit、モノラルの PCM）、`{"type":"stop","session_id":…}` |
| api が送信する電文 | connected、voiced（VAD が声を検出したチャンクごと）、partial（途中の認識結果）、final（確定した文）、error |

server.py が組み合わせているクラスと値は、次のとおりである。値は、AIAvatarKit 0.9.2 の既定値か、AIAvatarKit の組み込みアプリ（aiavatar/cli/config.py）の既定値である。そうでないものには、理由を書く。

| クラス | 値 | リファレンスと理由 |
|---|---|---|
| StreamSpeechRecognitionServer | api_key=APP_TOKEN、voice_recorder_enabled=False | 会話の音声をファイルに保存しない |
| AGCFilter | 既定（目標 -20 dBFS、最大 +18 dB） | ELF-MN1 のマイクは、声が -41 dBFS と小さい（ビルド 414 の実測） |
| SileroStreamSpeechDetector | silence_duration_threshold 0.5 秒 | 既定 |
| 同上 | segment_silence_threshold 0.05 秒、use_vad_iterator=True | aiavatar/cli/config.py の既定 |
| 同上 | max_duration 20 秒 | 既定は 10 秒。AIAvatarKit の文書の例の値。20 秒より長くすると、認識中のメモリがホストに収まらなくなる（後述の「発話の長さとメモリ」） |
| 同上 | preroll_buffer_count 32（1.02 秒） | 既定は 5（0.16 秒）。録音の先頭に含める、声を検出する前の音声のチャンクの数。既定では、ReazonSpeech が文の一部を落とした（後述の「録音の先頭に含める音声」） |
| 同上 | hub_cache_path=/models/silero-vad | 指定しないと、torch.hub が GitHub から取得し、リポジトリを信頼するかの入力を待って停止する |
| FillerOnlyTurnEndGate | timeout 3.0 秒 | aiavatar/cli/config.py の既定 |
| NamoTurnEndGate | language="ja"、threshold 0.5、timeout 1.0 秒 | threshold は既定、timeout は aiavatar/cli/config.py の既定 |
| 同上 | session に、/models/namo/model.onnx を読み込んだ onnxruntime の InferenceSession を渡す | 既定の model_quant.onnx は、どの文にも同じ確率（0.44）を返し、常に「待つ」になった。セッションを server.py で作るのは、スレッドの数を指定するためである（後述の「onnxruntime のスレッドの数」） |
| ReazonSpeechRecognizer（server.py） | sherpa-onnx の OfflineRecognizer.from_transducer、num_threads=2 | AIAvatarKit の音声認識クラス（Azure、Google、OpenAI、AmiVoice）は、どれもクラウドの API を呼ぶ。利用者の声を LAN の外に送信しないために、AIAvatarKit の SpeechRecognizer を継承して、sherpa-onnx の ReazonSpeech を呼ぶ |

aiavatar/cli の組み込みアプリが既定で使う NearFieldAudioGate は、使っていない。遠い声を弱めるフィルターで、ELF-MN1 のマイクのレベルに合わせた音声では、30 文のうち 22 文しか検出しなかった。

モデルは、Dockerfile がビルド時に /models に取得する。起動時に取得する実装にすると、Hugging Face か GitHub に接続できないときに、api が起動しない。

| モデル | 取得元と固定の方法 | サイズ |
|---|---|---|
| Silero VAD | GitHub の snakers4/silero-vad のタグ v6.3（torch.hub 用のリポジトリ）。requirements.txt の silero-vad==6.3 と同じバージョン | 小さい |
| ReazonSpeech | Hugging Face の reazon-research/reazonspeech-k2-v2 のリビジョン 291488c。encoder と joiner は int8 | 約 169MB |
| Namo Turn Detector（日本語） | Hugging Face の videosdk-live/Namo-Turn-Detector-v1-Japanese のリビジョン 4094c3c。model.onnx | 541MB |

### 発話が確定する条件

SileroStreamSpeechDetector（aiavatar/sts/vad/stream.py）の動作は、次のとおりである。

| 条件 | 動作 |
|---|---|
| 声が 0.05 秒とぎれた | 録音の先頭からそこまでの音声を認識し、partial を送信する。声がとぎれるたびに、先頭から認識し直す |
| 無音が 0.5 秒続いた | turn end gate に、認識した文を渡す。どの gate も「終わり」と判定すれば、final を送信する。gate が「待つ」と判定した場合は、その gate の timeout（Namo は 1.0 秒、Filler は 3.0 秒）まで、後続の声を待つ。timeout は、無音が 0.5 秒に達した時点から数える。声が始まれば同じ発話として続け、始まらなければ final を送信する（aiavatar/sts/vad/turn_end_gates/manager.py） |
| 録音の開始から 20 秒（max_duration）に達した | 最後に声がとぎれた時点までの認識結果を final として送信し、それより後の音声を破棄する。20 秒は、途中の間を含めて数える。20 秒の間に声が一度もとぎれなかった場合は、認識結果が無いので、何も送信せずに破棄する |

### ログ

server のロガーが、INFO で次の 4 種類の行を出力する（docker のログと Sentry のログ）。実機の音声を VAD が検出したかどうかを、ログだけで判定するためである。会話の文、session_id、要求元の IP は出力しない。時刻は、各行の時刻（docker のログの先頭と、Sentry のログの timestamp）で読む。

```
stt: connected conn=2
recording: started conn=2 agc_rms=-45.9dB agc_gain=3.2dB
turn: conn=2 speech=1.92s chars=10 silence=0.512s stt=0.0s gate=0.01s held=False agc_rms=-55.3dB agc_gain=17.9dB
stt: disconnected conn=2 connected=15.0s received=13.5s voiced=4.1s recordings=2 turns=2 turn_speech=4.1s
```

| 行 | 出力する時点 | 使っている AIAvatarKit のフック |
|---|---|---|
| stt: connected | アプリが start を送信した | StreamSpeechRecognitionServer.on_connect |
| recording: started | VAD が声を検出して、録音を始めた（最初のチャンク） | SileroStreamSpeechDetector.on_recording_started。既定では、声が 1.5 秒続くか、2 文字を認識してから呼ばれるので、should_trigger_recording_started で、最初のチャンクで呼ばれるようにしている |
| turn: | 発話が確定した（final を送信する） | on_speech_detected |
| stt: disconnected | 接続が終わった | StreamSpeechRecognitionServer.on_disconnect |

| 項目 | 内容 |
|---|---|
| conn | 接続ごとに api が付ける通し番号（api の起動から 1、2、…）。同じ接続の行を対応づける |
| speech | 録音の開始から、最後の声までの秒 |
| chars | final の文字数 |
| silence | 最後の声から、無音が 0.5 秒に達したと判定するまでの秒（AIAvatarKit の vad_performance の silence_threshold_time） |
| stt | 無音に達したあと、認識の完了を待った秒（stt_after_threshold_time）。認識が無音の間に終わっていれば 0 |
| gate | turn end gate の判定にかかった秒（turn_end_gate_time） |
| held | gate が「待つ」と判定して、timeout まで待ったか（turn_end_gate_held） |
| agc_rms、agc_gain | AGCFilter の診断（get_diagnostics）。その時点の、最後のチャンクの入力の RMS と、かけたゲイン |
| connected | start から切断までの秒 |
| received | その接続で受信した音声の秒 |
| voiced | VAD が声と判定した秒（on_voiced が呼ばれたチャンクの数に、チャンクの平均の秒を掛けた値） |
| recordings、turns | 録音を始めた回数と、確定した回数 |
| turn_speech | 確定した発話の speech の合計 |

received に対して、voiced と recordings が 0 のままなら、音声は届いているが、VAD が検出していない。recordings が turns より多ければ、検出したが確定しなかった録音がある（短すぎる、認識結果が無い、など）。

受信した音声の秒は、AIAvatarKit の検出器と AGCFilter の診断からは取得できない。そのため、AIAvatarKit の AudioFilter を継承した ReceivedAudioMeter（server.py。音声を変えずに、長さだけを数える）を、audio_filters の先頭に入れている。

max_duration で確定した発話では、無音に達した時点が無いので、silence、stt、gate は None になる。

2026-12-16 に、ローカルで、Sentry のエンドポイントのスタブに向けて api を起動し、2 本の接続で発話を 3 件流した。上の 4 種類の行は、docker のログとスタブの両方に出力された。1 本目は、received 11.2 秒（流した WAV の長さと同じ）、voiced 2.6 秒、recordings 1、turns 1 だった。スタブが受信した内容に、要求元の IP とポートは 0 件だった。

### 実測（2026-12-16）

計測は、ローカルマシンの docker で、`--cpus 2` と `--memory` を指定したコンテナで行った。このマシンの docker は `--cpuset-cpus` を受け付けないので、ホストと同じ 2 コアにする計測では、`taskset` でプロセスを 2 コアに限定した。音声は、FLEURS の日本語 30 文のレベルを、ELF-MN1 のマイクの実測（声 -41 dBFS、ピンク雑音 -49 dBFS）に合わせたものである。アプリと同じ電文で、実時間で /ws/stt に送信した。メモリは、ホスト側から、コンテナの cgroup（memory.stat、memory.peak、memory.events）と、プロセスの /proc/PID/status を読んだ。anon は、ファイルに戻せない（回収できない）メモリである。

#### ホストのメモリに収まるか

自宅のホスト（2 コア、2,048MB、swap 512MB）に収まる。ローカルの計測からは「swap は使わない」と判定したが、本番への反映では、swap を 119MB 使った（後述の「本番のホストでの計測」）。ローカルの計測は、次の 4 つである。

1 つ目は、本番のホストの現在の使用量である（2026-12-16 15:07 JST。このときのイメージは、/ws/stt を含まない）。

| 項目 | 値 |
|---|---|
| free | used 452MB、available 1,575MB、swap 9MB |
| AnonPages の内訳 | 449MB（api 226、relay 139、そのほか 84） |
| Slab | 116MB |
| relay の Claude Code のプロセス | 2 個（予備と、直近の会話） |

2 つ目は、api の anon である。

| イメージ | 時点 | anon | RSS |
|---|---|---|---|
| /ws/stt を含まない（fcc494a） | 起動後 | 196MB | 271MB |
| /ws/stt を含む | 起動後（3 つのモデルを読み込み済み） | 1,085〜1,112MB | 1,209〜1,230MB |
| 同上 | 起動中の最大 | 約 1,370MB | 1,469〜1,498MB |
| 同上 | 発話 5 件のあと | 1,142〜1,183MB | — |
| 同上 | 発話 30 件のあと | 1,174〜1,192MB | 1,296〜1,315MB |
| 同上 | 発話 90 件のあと | 1,221MB | 1,343MB |

NamoTurnEndGate は、生成時に model.onnx を読み込むので、起動後の値は、モデルを読み込んだあとの値である。内訳は、モデルを 1 つずつ読み込んで測った。import のあとが RSS 308MB、ReazonSpeech を読み込むと +244MB、Namo の model.onnx を読み込むと +579MB（読み込み中は一時的に +900MB）だった。Namo の判定は、1 回で +1〜2MB だった。発話を続けて流すと、anon は 5 件目までに 50〜84MB 増え、そのあとの増加は小さくなった（90 件の計測では、60 件目から 90 件目までで +6MB）。増加が 0 になることは、確認していない。

3 つ目は、relay の anon である（main の実装。--memory 2g）。予備のプロセスだけがある状態で 85MB、予備と会話のプロセスがある状態で 112〜116MB、別の会話に切り替える間の最大が 143MB（Claude Code のプロセス 3 個）だった。

4 つ目は、api と relay を同時に動かした確認である。ホストの 2,048MB から、api と relay 以外の使用量（そのほかの anon 84MB と Slab 116MB）を引くと、約 1,848MB になる。そこで、api と relay を 1 つのコンテナ（2 コア、メモリ 1,800MB、swap 512MB）で同時に起動し、/chat を 4 回と、/ws/stt の発話 6 件を流した。

| 項目 | 値 |
|---|---|
| oom_kill | 0 |
| anon の最大 | 1,302MB |
| RSS の最大 | api 1,322MB、relay 79MB、Claude Code 3 個の合計 379MB |
| メモリの上限に達した回数 | 起動中に 161 回。ページキャッシュ（モデルのファイル）が回収され、そのあとは 0 回 |
| swap の最大 | 24MB。上限に達した回数が増えていない時点で発生した。ローカルマシン全体のメモリの回収が原因と見ている（仮説） |
| /health の応答 | 発話を流していないとき、中央値 20ms（最大 43ms、40 回）。流している間、中央値 21ms（最大 46ms、120 回） |
| /chat の 1 文目まで | 発話を流していないとき 0.90、1.03 秒。流している間 0.76、0.93 秒 |

合計は、api と relay 以外が約 200MB、relay が最大 143MB、api が 1,221MB（発話 90 件のあと）で、約 1,564MB である。起動中は、api が約 1,370MB まで増えるので、約 1,713MB である。どちらも 2,048MB より小さい。api だけを、メモリ 1,500MB、swap なしのコンテナで起動した確認でも、oom_kill は 0 で、発話 6 件を処理した（cgroup のピーク 1,474MB）。

#### 本番のホストでの計測

1ff6b29 は、2026-12-16 15:58 JST に本番に反映された。oom_kill は 0 で、コンテナの再起動は無かった。

| 項目 | 反映前（15:07） | 反映後（15:59） | 30 文を流している間（16:04〜16:10） |
|---|---|---|---|
| free の used | 452MB | 1,298MB | 1,298〜1,382MB |
| free の available | 1,575MB | 749MB | 667〜750MB |
| swap | 9MB | 119MB | 119〜122MB |
| api（docker stats） | 282MiB | 1.08GiB | 1.09〜1.18GiB |
| relay（docker stats） | 226MiB | 188MiB | 186〜202MiB |

swap は、反映の直後に 9MB から 119MB に増え、そのあとは増えなかった。ローカルの計測では、同じ使用量で swap を使わなかった。api のプロセスの VmSwap は 75MB だった。反映の間は、イメージの取得と展開、モデルのファイルの読み込みで、ページキャッシュが増える。そのときに、カーネルが anon の一部を swap に移したと見ている（仮説）。

同じ日に、ローカルマシンから LAN 経由で、本番の /ws/stt に、言い終えた 30 文を流した（ローカルの「言い終えてから final までの秒」と同じ 30 文）。/ws/stt は、会話の履歴と performance_records に書き込まない（AIAvatarKit の adapter/stt/server.py は、DB のクラスを使わない。書き込みは VoiceRecorder だけで、voice_recorder_enabled=False にしている）。

| 項目 | 本番のホスト | ローカル（2 コア、--memory 2g） |
|---|---|---|
| 声の終わりから final まで | 中央値 0.79 秒（0.64〜0.96） | 中央値 0.64 秒（0.51〜0.83） |
| final の数 | 30 文とも 1 個 | 30 文とも 1 個 |
| ログの gate の秒 | 中央値 0.173 秒（0.080〜0.288） | 最大 0.026 秒 |
| ログの stt の秒 | 30 文とも 0 | 30 文とも 0 |
| 流している間の /health | 中央値 11ms（最大 131ms、420 回、失敗 0）。流す前は中央値 11ms（最大 47ms、15 回） | — |

本番のホストでは、gate の判定が約 0.15 秒長い。原因は、次の「onnxruntime のスレッドの数」である。

#### onnxruntime のスレッドの数

1ff6b29 の api は、本番のホストで、起動時に onnxruntime の error を 14 行出力した（`pthread_setaffinity_np failed for thread: …, index: 1〜14, mask: {2}〜{15}, error code: 22`）。ホストは LXC で、2 コア（cpuset 0-1）を割り当てている。api のスレッドは 26 個だった（ローカルの 2 コアの計測では 13〜15 個）。

原因は、NamoTurnEndGate が作る onnxruntime のセッションである。NamoTurnEndGate._build_session は inter_op_num_threads だけを指定し、intra_op_num_threads を指定しない。onnxruntime は、指定が無いと、物理コアの数だけスレッドを作り、コアに 1 つずつ割り当てる。LXC の中では、割り当てられていないコア（2〜15）への割り当てが失敗する。ほかの 2 つのモデルは、スレッドの数を指定している（Silero は silero-vad の utils_vad.py が 1、ReazonSpeech は server.py が num_threads=2）。

ローカルの 2 コアに限定したコンテナで、スレッドの数だけを変えて、Namo の判定を 30 回ずつ測った（各 2 回）。

| intra_op_num_threads | 判定の秒（中央値） | 範囲 |
|---|---|---|
| 15（本番のホストで onnxruntime が作った数） | 116ms、128ms | 39〜384ms |
| 2 | 13ms、14ms | 9〜30ms |

判定の確率は、どちらも同じだった。本番のホストのログの gate の秒（中央値 0.173 秒）は、15 個の場合の値に近い。

そこで、server.py の namo_session が、intra_op_num_threads=2 のセッションを作り、NamoTurnEndGate の引数 session に渡している。ほかの値（ORT_SEQUENTIAL、inter_op_num_threads=1、ORT_ENABLE_ALL）は、NamoTurnEndGate._build_session と同じである。変更後のイメージを、ローカルの 2 コアに限定したコンテナで起動して発話 6 件を流すと、起動後のスレッドは 13 個から 9 個に減り、gate の秒は 0.012〜0.025 秒だった。この変更（c28e72c）は、2026-12-16 16:15 JST に本番に反映された。反映後は、onnxruntime の error が 0 行、api のスレッドが 12 個になった（croaker の確認）。本番の /ws/stt に同じ 30 文を流すと、声の終わりから final までが中央値 0.64 秒（0.51〜0.83）、gate の秒が中央値 0.019 秒で、ローカルの値と同じになった（burrfish の計測）。

#### 発話の長さとメモリ

ReazonSpeech の認識中のメモリは、認識に渡す音声が長いほど、急に増える。SileroStreamSpeechDetector は、声がとぎれるたびに録音の先頭から認識し直すので、認識に渡す音声の長さは、最大で max_duration になる。上の「ホストのメモリに収まるか」の計測は、7 秒以下の発話で行った値である。

30 文の声の区間を、0.3 秒の間をあけてつなげ、長い発話を作った（各 3 本）。次の表は、server.py の ReazonSpeechRecognizer と同じ引数の認識だけを行うプロセスで、録音の先頭から声の終わりまでを、1 回で認識した値である（2 コア、--memory 2g）。

| 認識に渡した長さ | 認識の秒（中央値） | 文字誤り率 | プロセスの RSS の最大 |
|---|---|---|---|
| 6〜10 秒（1 文。前の無音 3.3 秒を含む。30 本） | 0.31 秒 | 4.5% | 391MB |
| 19〜21 秒 | 0.78 秒 | 2.7% | 524MB |
| 29〜30 秒 | 1.18 秒 | 3.3% | 707MB |
| 38〜41 秒 | 1.80 秒 | 4.4% | 1,016MB |
| 43〜46 秒 | 2.00 秒 | 4.4% | 1,220MB |
| 47〜51 秒 | 2.27 秒 | 3.9% | 1,247MB |
| 57〜61 秒 | 2.88 秒 | 14.2%（3 本のうち 1 本が 31.9%） | 1,990MB |
| 約 120 秒 | — | — | コンテナが OOM で終了した |

1 文のときからの増加は、20 秒で約 +130MB、30 秒で約 +320MB、40 秒で約 +630MB である。

api を通した確認も行った。api だけを、ホストから api 以外の使用量を引いた条件（2 コア、メモリ 1,500MB、swap 512MB）で起動し、max_duration だけを計測用に 130 秒に変えて、長い発話を短い順に 1 本ずつ流した。

| 発話の長さ | swap の最大 | 無音に達したあと、認識の完了を待った秒（ログの stt） |
|---|---|---|
| 17〜19 秒（3 本） | 0MB | 0.18〜0.46 秒 |
| 27〜28 秒（3 本） | 0、0、83MB | 0.67〜0.98 秒 |
| 37〜39 秒（3 本） | 92〜105MB | 1.10〜1.26 秒 |
| 42〜45 秒 | 1 本目 294MB、2 本目 511MB。3 本目の途中で、コンテナが OOM で終了した | 1 本目 2.51 秒 |

20 秒までは、swap を使わずに処理できた。30 秒では swap を使い始め、45 秒では収まらなかった。本番のホストは、起動の時点で swap を 119〜154MB 使っている（「本番のホストでの計測」）。そのため、max_duration は 20 秒にしている。

この計測では、長い発話で、final の文が途中の partial より短くなる例があった（final の文字数と原稿の文字数が、18 秒の発話で 27 と 124、28 秒の発話で 69 と 161、42 秒の発話で 40 と 268）。原因と対処は、次の「録音の先頭に含める音声」に書く。

#### 録音の先頭に含める音声

ReazonSpeech は、認識に渡す音声が、声の始まりの直前から始まっていると、文の一部を落とす。発話が長いほど、落とす量が多い。SileroStreamSpeechDetector の録音は、声を検出する前の preroll_buffer_count チャンクから始まる。既定は 5 チャンク（アプリが送信する 512 サンプルのチャンクで 0.16 秒）である。そこで、preroll_buffer_count を 32（1.02 秒）にしている。

原因は、次の順に切り分けた。音声は、文と文の間を 0.3 秒にしてつなげた、10、15、20、30 秒の発話（各 6 本）である。値は、原稿に対する文字誤り率である。各 6 本と本数が少ないので、傾向として読む値である。

| 確認したこと | 結果 |
|---|---|
| api を通した認識と、認識だけのプロセス | api を通すと 16.4、13.0、30.1、47.3%（10、15、20、30 秒の順）。認識だけのプロセスに、前に 1 秒の雑音が付いた同じ音声を渡すと 8.5、5.9、9.6、4.2% |
| AGCFilter の有無（認識だけのプロセス） | AGCFilter を通すと 8.5、8.8、14.1、6.3%。3〜5 ポイント悪くなるが、api を通した値との差は説明できない |
| 認識の同時実行（同じ recognizer を 2 つのスレッドから呼ぶ） | 12 本とも、1 つずつ認識した結果と同じだった |
| 音声の末尾の無音（0.05 秒、0.5 秒、ゼロを 0.5 秒足す） | 差が無かった |
| 声の前の音声の長さ（AGCFilter あり、認識だけのプロセス） | 0.16 秒で 10.7、17.4、38.6、44.8%。0.48 秒で 15.1、10.5、28.4、25.1%。0.7 秒で 7.5、8.2、17.5、9.0%。1.02 秒で 9.7、8.4、17.3、8.2% |

api を通した値は、次のとおりである（2 コア、--memory 2g。max_duration だけを、計測用に 130 秒に変えた）。

| preroll_buffer_count | 10 秒 | 15 秒 | 20 秒 | 30 秒 | 文字誤り率が 30% 以上の発話 | final が partial より短い発話 |
|---|---|---|---|---|---|---|
| 5（0.16 秒、既定） | 16.4% | 13.0% | 30.1% | 47.3% | 24 本中 9 本 | 4 本 |
| 22（0.70 秒） | 7.5% | 10.3% | 26.3% | 22.7% | 3 本 | 2 本 |
| 32（1.02 秒） | 8.5% | 8.0% | 16.5% | 8.6% | 0 本 | 0 本 |

短い発話でも、効果があった。0.8 秒と 1.2 秒の間を含む 30 本（1 文。発話の長さは 3〜8 秒）を流し、final をつなげた文の文字誤り率を比べた。

| preroll_buffer_count | 文字誤り率 | 2 個に確定した発話 | 声の終わりから最後の final まで |
|---|---|---|---|
| 5 | 16.9% | 10 本 | 中央値 0.61 秒（0.50〜0.88） |
| 22 | 9.0% | 7 本 | 同じ |
| 32 | 9.7% | 9 本 | 同じ |

既定の 5 では、発話が間で 2 個に確定したときに、2 個目の final が、後続の発話の先頭を落としていた（「ドアベルを作ったそうです」が「そうです」だけになる、など）。32 では、先頭が残った。声の終わりから final までの秒は、変わらなかった（長い発話でも、10 秒で 0.64 と 0.65 秒、20 秒で 0.92 と 0.96 秒）。

preroll は、発話が確定しても破棄されない。そのため、確定の直後に次の声が始まると、次の録音の先頭に、前の発話の末尾が含まれる可能性がある（無音が 0.5 秒続いてから確定するので、1.02 秒の preroll には、最大で約 0.5 秒が含まれる）。この 30 本では、final の合計が原稿より 3 文字以上長い発話は、どの値でも 0 本だった。1 個目の末尾と 2 個目の先頭が重複した発話は、22 で 2 本、32 で 1 本あった（どれも同じ文で、「三十分」と「十分ほど」）。この文は、計測用の間が「30分」の語の途中に入っていて、間のあとの音声だけを認識しても「十分ほど散策する」になった。preroll による重複ではない。間が 0.8 秒より短い場合の重複は、確認していない。

#### 認識の秒と、num_threads

sherpa-onnx の num_threads は、既定の 1 ではなく、ホストのコア数と同じ 2 にしている。2 コアに限定したコンテナで、30 文の WAV の全体（11〜15 秒。声の前の無音 3.3 秒と、後ろの無音 5 秒を含む）を、1 回ずつ認識した。num_threads=2 では中央値 0.47 秒と 0.49 秒（0.40〜0.60）、num_threads=1 では中央値 0.59 秒と 0.60 秒（0.51〜0.84）だった（交互に 2 回ずつ）。api の中で認識に渡る音声は、録音した区間だけなので、これより短い。発話を流している間の /health と /chat の値は、上の「ホストのメモリに収まるか」の表のとおりで、遅れなかった。

#### 言い終えてから final までの秒

api だけを、2 コア、--memory 2g のコンテナで起動し、言い終えた 30 文（発話の長さは 2.6〜6.6 秒）を流した。

| 項目 | 値 |
|---|---|
| 声の終わりから final まで | 中央値 0.64 秒（0.51〜0.83）。1 秒を超えた文は 0 |
| final の数 | 30 文とも 1 個。声の終わりより前に final が出た文は 0 |
| partial の数 | 1 文あたり中央値 1 回（1〜4 回）。0 回の文は 0 |
| 発話の開始から最初の partial まで | 中央値 3.98 秒（0.12〜5.34）。partial は、声が 0.05 秒とぎれたときにだけ出るので、とぎれずに言い終える文では、言い終えたあとに 1 回だけ出る |
| ログの gate の秒 | 最大 0.026 秒。held=True は 0 件 |

NamoTurnEndGate が「待つ」と判定した発話（held=True）は、この 30 文には無かった。待った場合は、Namo の timeout の 1.0 秒が加わる（設定からの計算で、実測ではない）。文字だけを Namo に渡した確認では、言い終えた会話の文 30 件のうち、6 件を「待つ」と判定した（「今日の天気を教えて」など、て形の依頼が多い）。

## 設定とシークレット

| 名前 | 使う所 | 値の置き場 |
|---|---|---|
| ANIWAFFLE_API_KEY | api（音声合成と起動時の確認） | 1Password の SrdCompanion / Aniwaffle / api_key |
| CLAUDE_CODE_OAUTH_TOKEN | relay（Claude Code） | 1Password の SrdCompanion / Claude Code |
| APP_TOKEN | api（アプリとの Bearer）、アプリ | 1Password の SrdCompanion / Backend app token / password |
| LLM_MODEL | api が relay に指定するモデル。sonnet | compose.yaml |
| RELAY_CHECK_MODEL | relay の起動時の確認に使うモデル。haiku | compose.yaml |
| SENTRY_DSN_BACKEND | api と relay（Sentry のプロジェクト srdcompanion-backend） | 1Password の SrdCompanion / Sentry DSN backend / dsn |

シークレットは、サービスごとのファイル（`$SECRETS_DIR/api.env` と `relay.env`）に書く。各ファイルには、上の表の「使う所」でそのサービスが使うとした名前だけを書き、compose.yaml の env_file に format: raw で渡す。raw は、値を展開も解釈もしないため、`$` や引用符を含む値もそのまま渡る（Compose 2.30 から）。APP_TOKEN が無い場合、api は、誰にも知らせない乱数をトークンにして、すべてのリクエストを拒否し、その状態を /health に出力する。AIAvatarHttpServer は、キーが空だと認証を無効にするためである。

## /health

api の `GET /health` は、認証なしで呼び出せ、起動時の確認結果を返す。relay の結果も api が中継するため、relay を外部に公開しなくても確認できる。

| キー | 確認していること |
|---|---|
| app_token | APP_TOKEN が渡されている |
| aniwaffle | 起動時に GET /v1/voices が成功し、選択できる声（server.py の VOICE_IDS の 11 人）がすべて存在する。存在しない声があれば、その ID を出力する |
| claude | relay が起動時に haiku で 1 往復でき、返答があった |
| sentry | SENTRY_DSN_BACKEND が無ければ disabled、Sentry の SDK を初期化できれば ok、DSN の形式が不正なら invalid DSN。ok は、実際に送信できることまでは確認していない |
| status | 全部 ok（sentry は disabled も可）なら ok、確認中なら checking、それ以外は error |
| revision | イメージをビルドしたコミット |

## ログ

ログは、docker のログと Sentry の 2 か所に出力する。

| 置き場 | 出力される内容 | 読み方 |
|---|---|---|
| docker のログ（ドライバは local） | api と relay の uvicorn のログ。各行に、タイムゾーン付きの時刻が付く。コンテナ 1 つにつき、20MB のファイルを 5 つまで保持し、圧縮してローテーションする | ホストで `docker logs backend-api-1`、`docker logs backend-relay-1` |
| Sentry（組織 tmp-on、プロジェクト srdcompanion-backend、環境 home、リリースはイメージのコミット） | 500 系の例外をイベントとして、INFO 以上のログを Sentry のログとして送信する。どちらにも service（api か relay）が付く。イベントではタグ（tag）として、ログでは属性として付く | Sentry の画面か、`mise exec npm:sentry -- sentry issue list tmp-on/srdcompanion-backend`、`mise exec npm:sentry -- sentry log list tmp-on/srdcompanion-backend` |

docker の既定のドライバ json-file は、ログをローテーションしないため、ホストのディスクを消費し続ける。そこで、Docker の推奨に従って local にしている。

Sentry の Python SDK（sentry-sdk 3.1.0）は、既定では、要求の本文、要求元の IP、例外が発生した箇所のローカル変数、LLM の入出力まで送信する。どれも会話の内容か個人情報に当たるため、sentry_setup.py の data_collection で送信しないようにしている。ヘッダーは、名前に auth や token を含むもの（Authorization など）を、SDK が `[Filtered]` に置き換える。アクセスログ（uvicorn.access）の行には要求元の IP が含まれるため、Sentry のログにも、イベントのブレッドクラム（breadcrumb）にも含めない。uvicorn は、WebSocket の接続の行（`<IP>:<ポート> - "WebSocket /ws/stt" [accepted]` と、拒否したときの `403`）を、uvicorn.access ではなく uvicorn.error に出力する。この行は、本文と引数（Sentry のログの sentry.message.parameter.0）に要求元の IP を含むので、sentry_setup.py が、Sentry の SDK の before_send_log と before_breadcrumb で、この書式（`%s - "WebSocket %s"` で始まるテンプレート）の行だけを破棄する。uvicorn.error を ignore_logger の対象にすると、relay のログと起動時のログも送信されなくなるため、そうしていない。docker のログには、この行がそのまま残る。AIAvatarKit は、会話の文を INFO のログに出力する。ただし、そのロガーはルートロガーの WARNING に従うため、INFO は出力されず、Sentry にも送信されない。ルートロガーのレベルを INFO に変更すると、会話が Sentry に送信される。

アプリが送る sentry-trace と baggage のヘッダーは、SDK の FastAPI 連携が受け取り、api のイベントとログに同じ trace_id を付ける。api は、relay を呼び出すときにこのヘッダーを付け直すため、relay のイベントとログも同じ trace_id になる。トレース用のヘッダーを付けるのは、relay への呼び出しだけで、Aniwaffle への呼び出しには付けない。アプリのログとは、trace_id で照合する（`mise exec npm:sentry -- sentry log list tmp-on/<trace_id>`）。

2026-12-13 に、2 通りの方法で確認した。

ローカルでは、Sentry のエンドポイントのスタブを起動し、次のことを確認した。アプリ役が送った trace_id が、relay の例外のイベントと、api のエラーのログに付く。受信したイベントに、APP_TOKEN、会話の文、要求元の IP が含まれていない。

2026-12-16 に、ローカルで、同じスタブに向けて api を起動し、/ws/stt に、正しいトークンでの接続（[accepted]）と、誤ったトークンでの接続（403）を 1 回ずつ行った。変更前は、スタブが受信したログに、要求元の IP とポートが 2 件（本文と引数に 1 か所ずつ）含まれていた。変更後は、0 件だった。ほかのログ（connection open、connection rejected (403 Forbidden)、turn: の行、起動と終了の行）と、/synthesize を失敗させた例外のイベントは、変更後もスタブに届いた。ブレッドクラムは、この書式の行を uvicorn.error のロガーに直接出力して確認した。変更前は 2 行ともブレッドクラムに残り、変更後は残らなかった。

実際の Sentry では、自宅のホストが起動時に出力したログが保存された。また、ローカルから同じ設定の SDK で送信した例外とエラーのログ（環境 dev-check）が、引き継いだ trace_id のまま保存された。

通常の /chat と /synthesize は、エラーが無ければ Sentry に何も残さない（アクセスログは送信せず、AIAvatarKit の INFO は出力されない）。スパンは、アプリがそのトレースを記録すると決定していれば、SDK が送信する。しかし、実際の Sentry では、ホストの分もローカルの分も、3 分待ってもトレースの一覧に表示されなかった。SDK 3.x はスパンを span という新しい形式で送信しており、このプロジェクトではそれがインジェストされていないと見ている（推測）。そのため、アプリのトレースを表示する図には、バックエンドのスパンは表示されない。

## 実測（2026-12-13）

音声会話の体感速度を左右する 2 つの時間を、ローカルマシンの docker と、自宅のバックエンド用ホストに LAN 経由で接続した場合の両方で測定した。「最初の文」は、アプリが /chat を送信してから、1 文目の SSE を受信するまでの時間である。「合成」は、1 文目を /synthesize に送信してから、WAV を受信し終えるまでの時間である。どちらの環境でも、自宅の回線から Claude と Aniwaffle を呼び出すため、回線の条件は同じである。

| 測定項目 | ローカルマシンの docker | 自宅のホスト（LAN 越し） | 内訳と理由 |
|---|---|---|---|
| 最初の文を受信するまで | 14 回で 0.77〜3.14 秒、中央値 1.25 秒 | 11 回で 1.09〜3.95 秒、中央値 1.51 秒 | relay 単体で最初のトークンまでが 0.78〜1.28 秒（ローカルで 4 回）かかり、大半をこれが占める。残りは、1 文目が「。」で終わるまでの生成時間である。どちらの環境でも 1 回だけ 3 秒を超えたが、原因は特定していない |
| 1 文の音声合成 | 13 回で 0.64〜1.62 秒、中央値 0.82 秒 | 11 回で 0.61〜1.35 秒、中央値 0.77 秒 | 文の長さにほぼ比例する。1.4 秒の音声で 0.89 秒、6.4 秒の音声で 1.58 秒 |
| Aniwaffle の地域とモデル | 日本リージョン（jp.aniwaffle.com）の Waffle Mono | 同じ | 同じ文で、米国は 1.11 秒、日本は 0.80〜1.60 秒。Flash は日本で 1.37〜1.53 秒で、Mono より速くはなかった |

### Aniwaffle の呼び方の比較

Aniwaffle には、全文を送信して音声を一括で受信するエンドポイントが 2 つある（OpenAI 互換の `/v1/audio/speech` と、独自の `/v1/tts`）。このほかに、文を送信しながら音声のチャンクを順に受信する、WebSocket のエンドポイント `/v1/tts/stream` がある。`/v1/tts` は、`"realtime": true` を指定すると、処理の優先度を上げられる（料金は 1.2 倍）。WebSocket は、常に realtime として扱われる。現在使っている OpenAI 互換のエンドポイントを含む 4 通りを、api と同じイメージの中から呼び出して比較した。条件は、日本リージョン、Nagi、Waffle Mono、48 kHz の 16 bit モノラルにそろえた。

一括の 3 通りは、AIAvatarKit の音声合成クラスから呼び出した。`/v1/audio/speech` は、api と同じ OpenAISpeechSynthesizer で呼び出した。独自の `/v1/tts` は、`create_instant_synthesizer` でラップし、返ってくる PCM に `AudioConverter.pcm_to_wave` で WAV ヘッダーを付けた。3 通りとも、同じサイズの WAV が返った。接続を確立する最初の 1 回は結果から除外し、10 回とも、毎回順番を入れ替えて交互に呼び出した。WebSocket は、Python の websockets で直接接続し、毎回新しい接続で start、text、stop を送信した。WebSocket の「再生を始められるまで」は、start を送信してから、最初のチャンクを受信するまでの時間である。接続にかかる時間（下の表では、別の行に示す）は、あらかじめ接続しておけば、応答時間から除外できる。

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

一括の 3 通りの差は、ばらつきの範囲に収まり、realtime を指定しても速くならなかった。同じ回どうしで比較しても、realtime ありと OpenAI 互換との差の中央値は、短い文で 0.00 秒、長い文で −0.08 秒だった（realtime ありが速かったのは、10 回中 4 回と 6 回）。Aniwaffle が応答を返し始めるまでの時間は、3 通りでほぼ同じで、短い文で 0.52〜0.62 秒、長い文で 0.98〜1.12 秒だった。残りは WAV の本体を受信する時間で、長い文では 0.4〜0.6 秒かかり、ばらつきの大半をこれが占める。realtime は、混雑時に処理の優先度を上げる機能である。測定した時間帯は Aniwaffle が混雑しておらず、そのために差が出なかったと見ている（推測）。

WebSocket では、最初のチャンクを、文の長さによらず 0.4〜0.6 秒で受信でき、ばらつきも小さい。その代わり、全体を受信し終えるまでには、音声の長さに近い時間がかかる。チャンクは、音声の 1.44 倍（短い文）、1.14 倍（長い文）の速度で受信できるため、平均では再生に追い越されない。ただし、チャンクごとの間隔は測定しておらず、途中で音声が途切れないかは確認していない。接続は、22 回中 20 回が 0.08〜0.17 秒で、0.50 秒と 5.09 秒が 1 回ずつあった。接続したまま 5 秒、30 秒待ってから start を送信しても成功したため、次の文のために、あらかじめ接続しておける。ただし、1 つの接続で処理できる要求は 1 回だけで、finish のあとはサーバーが接続を閉じる。

会話の 1 文目は、ここまでの /chat の実測では、音声にして 1.3〜6.7 秒の長さだった。現在の方式との差は、短い文（音声 3.2 秒）で 0.15 秒、長い文（音声 14.8 秒）で 1.04 秒である（どちらも中央値どうしの差で、あらかじめ接続しておいた場合）。通常の 1 文目では、0.2〜0.5 秒ほど短縮されると見ている（中間の長さは測定しておらず、推測である）。

## ローカルで確認する手順

シークレットは、[development.md の「シークレットを読む」](development.md#シークレットを読む)の手順で取得する。APP_TOKEN と ANIWAFFLE_API_KEY を `$r/api.env` に、CLAUDE_CODE_OAUTH_TOKEN を `$r/relay.env` に書き込んでから（grep の名前と出力先を変えて、2 回実行する）、次を実行する。SENTRY_DSN_BACKEND は取得しない。ローカルから送信したものが、自宅のホストのログ（環境 home）と混在するためである。

```sh
sed -n 's/^APP_TOKEN=\(.*\)/Authorization: Bearer \1/p' $r/api.env > $r/auth.h

cd backend
SECRETS_DIR=$r nice -n 19 docker compose -p srdc-dev up -d --build
curl -s localhost:8000/health    # status が ok になるまで数秒
```

Bearer なしの要求と、誤った Bearer を付けた要求は、401 になる。

```sh
curl -s -w ' %{http_code}\n' -X POST localhost:8000/chat -H 'Content-Type: application/json' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"こんにちは"}'
curl -s -w ' %{http_code}\n' -X POST localhost:8000/synthesize -H 'Authorization: Bearer wrong' \
  -H 'Content-Type: application/json' -d '{"text":"こんにちは"}'
```

/chat は SSE で、start、文ごとの chunk、final の順に受信する。chunk の audio_data は空である。final の context_id を次の /chat に付与すると、前の会話の内容を引き継ぐ。

```sh
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -w '\n最初のバイト %{time_starttransfer}s 全体 %{time_total}s\n' \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"私の好きな食べ物はカレーだよ。覚えておいてね。"}'
curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","context_id":"<前の context_id>","text":"私の好きな食べ物、覚えてる？"}'
```

/synthesize は、1 文を WAV（16 bit、48 kHz、モノラル）で返す。感情タグを付ける場合は、`"style_info":{"styled_text":"[face:Joy]"}` を追加する（docker logs に `Aniwaffle input: <happy>…</happy>` が出力される）。

```sh
curl -s -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/synthesize \
  -d '{"text":"そっか、雨の日って、なんだか気持ちまで重くなるよね。","language":"ja-JP"}' \
  -o /tmp/voice.wav -w '%{http_code} %{time_total}s %{size_download}B %{content_type}\n'
```

最初の文を受信するまでの時間は、curl の time_starttransfer では測定できない（start のイベントがすぐに返るため）。1 文目の chunk を受信した時刻で測定する。

```sh
t0=$(date +%s%N); curl -sN -H @$r/auth.h -H 'Content-Type: application/json' -X POST localhost:8000/chat \
  -d '{"type":"start","session_id":"s1","user_id":"u1","text":"ただいま。"}' \
  | while IFS= read -r line; do case "$line" in *'"type":"chunk"'*)
      echo "1 文目まで $(( ($(date +%s%N) - t0) / 1000000 )) ms"; break;; esac; done
```

終了したら、コンテナを停止し、シークレットを削除する。

```sh
docker compose -p srdc-dev down
rm -r $r
```

## 自宅のホストで確認する

上の curl は、`localhost:8000` を `<ホスト名>.local:8000` に置き換えれば、自宅の LAN 内からそのまま使える。iPhone では、自宅の Wi-Fi に接続した状態で、Safari で `http://<ホスト名>.local:8000/health` を開く。status、app_token、aniwaffle、claude がすべて ok で、revision が、main で backend/ を最後に変更したコミットになっていれば、api と relay が動作しており、シークレットも正しく渡っている（backend/ に変更の無いプッシュでは、ホストのイメージは切り替わらず、revision も変わらない）。

ホストが新しいイメージに切り替わる間は、api と relay のコンテナが入れ替わるため、要求を処理できない時間がある。2026-12-15 に /health を 1 秒おきに呼び出したときは、約 7 秒だった（relay に接続できない error が 1 回、応答なしが約 4 秒、新しいイメージの checking が 1 回）。/ws/stt を追加した 1ff6b29 の反映（2026-12-16）では、コンテナの入れ替えから api の起動完了までが約 13 秒だった（15:58:08〜15:58:21）。api が起動時に 3 つのモデルを読み込むためである（ローカルでは、起動完了まで、/ws/stt を含まないイメージが 4 秒、含むイメージが 6〜8 秒だった）。その間に話しかけると、返答はエラーになる。
