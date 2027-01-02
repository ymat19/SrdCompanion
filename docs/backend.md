# バックエンド

フェーズ 2 で実装したバックエンドで、利用者が話しかけた文に Claude で返答し、Nagi の声で音声合成する。システム全体での位置付けは [architecture.md](architecture.md) に書いている。

## 形

compose で、api、relay、searxng の 3 つのサービスを動かす。searxng は、relay の検索のツールが使うメタ検索エンジンで、公開されているイメージ（searxng/searxng）をバージョンを固定して使う（「費用のかからない検索」）。api と relay は同じイメージ（ghcr.io/ymat19/srdcompanion-backend）を使い、実行するコマンドだけが異なる。イメージを分けない理由は、次のとおりである。GHCR に新しいパッケージを作成すると、最初は非公開になる。そうなると、自宅のバックエンド用ホストが、認証なしで pull できなくなる。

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
    SES[("ボリューム sessions<br/>/data/claude（Claude Code のセッション）")]:::stock
  end
  CL["Claude（サブスクの OAuth トークン）"]:::stock
  AW["Aniwaffle 日本リージョン<br/>/v1/tts（realtime）"]:::stock
  APP -->|"POST /chat（SSE、文ごと）<br/>Bearer APP_TOKEN"| API
  APP -->|"POST /synthesize（1 文 → WAV）"| API
  API -->|"OpenAI 互換の /v1/chat/completions<br/>トークン単位のストリーム"| RELAY
  RELAY --> CL
  API --> AW
  API --- VOL
  RELAY --- SES
```

| ファイル | 役割 |
|---|---|
| [backend/server.py](../backend/server.py) | api。AIAvatarKit の STSPipeline（ChatGPTService と、create_instant_synthesizer で作る Aniwaffle の音声合成）と AIAvatarHttpServer を組み合わせ、エンドポイント POST /chat、POST /synthesize、GET /health を提供する |
| [backend/character.md](../backend/character.md) | キャラクター定義。api がシステムプロンプトとして relay に渡す |
| [backend/character_aside.md](../backend/character_aside.md) | 自発的な発話に共通の決まり。relay が、自発的な発話を作るセッションのシステムプロンプトにだけ足す |
| [backend/face_emotions.json](../backend/face_emotions.json) | アバターに固有の表情 [face:名前] と、Aniwaffle の感情タグとの対応表。VRM の標準プリセット（Joy、Sorrow、Angry）の対応は、server.py に定義している |
| [backend/relay.py](../backend/relay.py) | relay。OpenAI 互換のエンドポイント POST /v1/chat/completions で要求を受け、Claude Code の返答をトークン単位でストリーミングする |
| [backend/diary.py](../backend/diary.py)、[backend/diary.md](../backend/diary.md)、[backend/diary_check.md](../backend/diary_check.md) | 日記の生成と保存、日記を書かせるプロンプト、会話と照らすプロンプト。relay が使う（「日記」） |
| [backend/limits.py](../backend/limits.py) | Claude の利用上限に達している間の状態と、代わりに話す文（「Claude の利用上限」） |
| [backend/wishes.py](../backend/wishes.py) | 自分から話すことへの利用者の頼みの保存（「自分から話すことへの頼み」） |
| [backend/work.py](../backend/work.py)、[backend/todo_done.md](../backend/todo_done.md) | やることリストと集中した時間の保存、項目を終えたときの合図の本文（「やることリストと集中した時間」） |
| [backend/compose.yaml](../backend/compose.yaml) | 3 サービスとボリュームの定義。searxng の設定も書いている。ホストの deploy.sh がこれを実行する |
| [backend/logging.json](../backend/logging.json) | uvicorn のログの書式。api と relay のログの各行に、タイムゾーン付きの時刻を付ける |
| [backend/sentry_setup.py](../backend/sentry_setup.py) | api と relay が起動時に呼び出す、Sentry の Python SDK の初期化処理 |

/chat は、文を音声合成せず、テキストだけを返す。ChatdollKit は受信した文ごとに /synthesize を呼ぶため、/chat でも合成すると、同じ文を 2 回合成することになる。AIAvatarHttpServer は、この切り替えの指定を受け付けない。そのため、server.py で STSPipeline を直接構築し、skip_tts_channels に http を指定している。

STSPipeline には、merge_request_threshold=3.0 を渡す（Item 47）。同じ session_id の要求が、前の要求から 3.0 秒以内に届くと、AIAvatarKit は、前の要求の文と後の要求の文を改行でつなぎ、merge_request_prefix の既定の文（`$Previous user's request and your response have been canceled. Please respond again to the following request:`）を先頭に付けて LLM に渡す（aiavatar/sts/pipeline.py の「Merge consecutive requests」）。進行中の返答は、後の要求の _invoke_direct が stop_response で止める。アプリが要求を送ったあとに利用者が続けて話した場合に、後続の発話を前の要求とまとめるためである。ChatdollKit の AIAvatarKitService は、アプリの起動中は同じ session_id を送る。3.0 秒は、AIAvatarKit 0.9.2 の CLI（cli/config.py の AIAVATAR_MERGE_REQUEST_THRESHOLD）の既定値である。STSPipeline の既定値は 0.0（無効）である。

同じ CLI が既定で有効にする use_invoke_queue と mute_on_barge_in は、使わない。理由は server.py のコメントに書いた。use_invoke_queue を有効にすると、後続の要求は、取り消された前の要求の生成が終わるまでキューで待つ。mute_on_barge_in は AIAvatarWebSocketServer の引数で、AIAvatarHttpServer には無い。

2026-12-17 に、ローカルで次を確認した。api のイメージを Item 47 の server.py でビルドし、relay の代わりに OpenAI 互換のスタブ（固定の 1 文を返す）を置いた。同じ session_id で /chat を 1 秒おいて 2 回、5 秒おいて 1 回送ると、2 回目の start の request_text だけに既定の文が付いた。

server.py は、STSPipeline の session_state_manager に、MergeStateInMemorySessionStateManager を渡す（Item 47）。このクラスは、AIAvatarKit の SQLiteSessionStateManager を継承し、update_previous_request だけを上書きする。上書きしたメソッドは、直前の要求の時刻、文、ファイルを SQLiteSessionStateManager.cache にだけ書き、SQLite には書かない。cache の更新は元のメソッドと同じである（行が無ければ作り、updated_at を更新する）。

AIAvatarKit 0.9.2 の update_previous_request は、要求ごとに /data/aiavatar.db にコミットする。2026-12-17 にローカルで計測すると、1be64c7 の server.py では、このコミットに中央値 5.16 ms かかった。そのため、stt_time から stop_response_time までの区間が、abb1735 の 6.88 ms から 9.53 ms に延びた（80 要求の中央値。対にしていない計測）。上書きしたあとも、要求ごとに実行する SQLite のコミットは、abb1735 と同じく update_transaction の 1 回である。

この変更で、次の 2 点が変わる。

- session_states の previous_request_timestamp、previous_request_text、previous_request_files は更新されず、デプロイ前の値が残る。cache が期限切れ（cache_ttl の既定値 60 秒）になると、get_session_state はこの古い値を読む。古い値は 3.0 秒より前の時刻なので、要求はまとめない。
- 直前の要求は、api の再起動で消える。再起動の前後の要求は、まとめない。

aiavatar を更新するときは、update_previous_request の引数と、SQLiteSessionStateManager.cache の型が変わっていないかを確認する。

2026-12-17 に、変更後の server.py で次を確認した。ghcr.io/ymat19/srdcompanion-backend:burrfish-item47（aiavatar 0.9.2）に server.py をマウントし、relay の代わりに OpenAI 互換のスタブを置いた。同じ session_id で /chat を 1 秒おいて 2 回、5 秒おいて 1 回送ると、2 回目の start の request_text だけに既定の文が付いた。30 回の要求のどれでも、update_previous_request は sqlite3.connect を呼ばなかった。session_states の 31 行は、すべて previous_request_timestamp が NULL だった。

まとめた回数は、api のログでは数えられない。「Merge consecutive requests」の行は aiavatar.sts.pipeline の INFO で、ルートロガーの WARNING に従うので出力されない（上の確認でも 0 行だった）。同じロガーは、要求の文も INFO で出力する（「Use text in request」）ので、このロガーを INFO にすると、会話の文が docker のログと Sentry に出る。そこで、chat_histories で既定の文を含む行の数を数える（文は出力しない。performance_records の request_text は、まとめる前の文なので数えられない）。

```sh
docker exec backend-api-1 python -c "import sqlite3; print(sqlite3.connect('/data/aiavatar.db').execute(\"select count(*), sum(serialized_data like '%\$Previous user''s request and your response have been canceled%') from chat_histories where created_at >= '<デプロイの時刻（UTC。例 2026-12-17 09:00:00）>'\").fetchone())"
```

/synthesize は、AIAvatarKit の SynthesizeRequest の定義どおり、text、language、style_info を受け取る。アプリは、返答の [face:名前] を `{"styled_text": "[face:Joy]"}` の形式で style_info に設定する。server.py の aniwaffle_synthesizer は、AIAvatarKit の create_instant_synthesizer で、Aniwaffle の `POST /v1/tts` を `"realtime": true` を付けて呼び出す（選んだ理由は「realtime の料金と採否」）。応答は 48 kHz の 16 bit モノラルの PCM なので、AIAvatarKit の `AudioConverter.pcm_to_wave` で WAV ヘッダーを付けて返す。文には感情タグを付ける。parse_style で style_mapper（`[face:Joy]` → happy、`[face:Sorrow]` → sad、`[face:Angry]` → angry）を参照し、文を `<happy>…</happy>` のように、閉じタグまで付けて囲む（Aniwaffle は、閉じていないタグを 400 で拒否する）。次の 2 つの場合は、タグなしで合成する。1 つは、style_info が無い要求である（ビルド 349 以前。style_info を送るのは、e07ecd6 を含む最初のビルド 350 からである）。もう 1 つは、対応表に無い名前である（Neutral、Fun、今後追加する表情）。

server.py の make_request が、/synthesize の要求ごとにモデルを選ぶ。感情タグを付ける要求は Waffle Mono（`waffle:0.1-preview`）、タグなしの要求は Waffle Flash（`waffle:0.1-flash-preview`）で合成する（選んだ理由は「Mono と Flash の使い分け」）。アプリは、返答を「。」「！」「？」「!」「?」、改行、「、」で区切って 1 つずつ /synthesize に送信し、style_info の styled_text には、その区切りの中にある [face:名前] だけを設定する。同じ文の後続の区切りには、アプリの ReportingSpeechSynthesizer が、その表情を style_info の `sentence_styled_text`（例 `"[face:Joy]"`）で設定する。make_request は、styled_text か sentence_styled_text のどちらかが対応表の感情タグになる要求を Mono で合成する。感情タグで文を囲むのは、従来どおり styled_text の分だけである。sentence_styled_text を送信しないビルド（PR 224 を含まないビルド）では、[face:名前] が入っている区切りだけが Mono になる。

Aniwaffle は、Waffle のタグではない `<名前>` や `</名前>` が 1 つでも文にあると、その要求を 400 で拒否する（code は invalid_request、retryable は false）。2027-01-02 11:28 JST に、自発的な発話の返答の末尾に Claude が書いた `</result>` を、アプリが 1 つの区切りとして送信し、/synthesize が 2 回 500 になった。同じ日に本物の Aniwaffle で、`</result>`、`<result>`、`</assistant>` を含む文が Flash でも Mono でも 400 になり、`<` だけの文は 200 になることを確認した。対応は 2 つある。relay.py の MARKUP が、文の終わりか行の先頭にある閉じタグ（名前が小文字と「:」「_」の 24 文字以内）を、返答から除く。server.py の aniwaffle_synthesizer は、AIAvatarKit の PatternMatchPreprocessor で、届いた文にある山括弧のタグ（閉じないまま文が終わる閉じタグを含む）を除いてから合成する。タグを除いた文が空になる場合は、Aniwaffle を呼び出さずに、0.1 秒の無音の WAV を返す。Aniwaffle は、空の文、空白だけの文、`<happy></happy>` も 400 で拒否するためである（同じ日に確認した）。「a<bでb>c」のように不等号 2 つに挟まれた部分も、山括弧のタグとして除く。

合成のたびに、`Aniwaffle input: <happy>…</happy> model=waffle:0.1-preview`（タグが無ければ `untagged model=waffle:0.1-flash-preview`。感情タグのある文の後続の区切りは、タグを付けずに Mono で合成するので `untagged(sentence) model=waffle:0.1-preview`）を DEBUG レベルで出力する（logging.json で、server のロガーだけを DEBUG まで出力する設定にしている）。会話の文は出力しない。Sentry の LoggingIntegration は、INFO 以上だけを Sentry のログとブレッドクラムにする。そのため、この行は Sentry に送信されない。server のロガーの ERROR と、合成時の例外（Aniwaffle に接続できない、など）は、従来どおり Sentry に送信される。

合成が成功するたびに、`Aniwaffle cost: usd=0.000462 billed_ms=4160 model=waffle:0.1-preview` を INFO レベルで出力する。値は、Aniwaffle の応答のヘッダー X-Cost-Usd（その合成の料金、米ドル）と X-Billed-Audio-Ms（課金の対象になった音声の長さ、ミリ秒）で、ヘッダーが無ければ `None` になる。model は、要求に指定したモデルである。Aniwaffle にはアカウント全体の残高や利用量を返す API が無いため（2027-01-02 に [openapi.json](https://aniwaffle.com/openapi.json) 1.16.0 で確認）、消費の増加は、この行を合計して調べる。コンテナのログはデプロイで消えるので、Sentry に残す。会話の文は含まない。直近の行は、次のコマンドで読む。このコマンドは、行が欠けても成功で終わるので、合計には使わない。合計するときは、[device-health.py](../.github/scripts/ios/device-health.py) の fetch と同じく、Sentry の events API で期間を固定して全部の行を読む。

```sh
mise exec -- sentry log list tmp-on/srdcompanion-backend --limit 50 -q '"Aniwaffle cost"'
```

2026-12-14 に、ローカルで次の確認をした。Sentry のエンドポイントのスタブを起動し、Aniwaffle のホスト名を 127.0.0.1 に向けて、/synthesize を失敗させた。その結果、例外のイベント（httpx.ConnectError）と、uvicorn.error の ERROR ログは、スタブに届いた。DEBUG の行と、合成する文は届かなかった。

Aniwaffle が 2xx 以外（400、429、500 など）を返した場合、/synthesize は 500 を返す。create_instant_synthesizer の generate が、応答に httpx の raise_for_status を呼ぶためである。raise_for_status は 2xx 以外のすべてで例外を送出するので、3xx も 500 になる（http_client は follow_redirects=False）。アプリの画面には「声を作れませんでした。…」が表示される。アプリのログには、ChatdollKit の `Error occured while processing AIAvatarKit text-to-speech` が出力され、api の Sentry には HTTPStatusError のイベント（ステータスと URL）が届く。

2027-01-01 までは、OpenAISpeechSynthesizer を継承したクラスで `/v1/audio/speech` を呼び出していた。OpenAISpeechSynthesizer.generate はステータスを確認しないので、2026-12-16 までの /synthesize は、Aniwaffle のエラーの JSON を 200 の audio/wav として返していた。アプリの ChatdollKit は、その JSON を WAV として読もうとして、FMOD のエラーを出力していた（Sentry の SRDCOMPANION-APP-A。返答の文が `</assistant>` で終わり、Aniwaffle が 400 を返した）。2026-12-16 に httpx の Event Hooks で例外にするよう直し、14:25 UTC に `sentry issue resolve` で APP-A を Resolved にした。create_instant_synthesizer には raise_for_status があるので、Event Hooks は削除した。

2026-12-16 に、ローカルで次の確認をした。ghcr.io/ymat19/srdcompanion-backend:latest（aiavatar 0.9.2、httpx 0.29.0、sentry-sdk 3.1.0）に当時の server.py をマウントし、ネットワークを切ったコンテナで実行した。Aniwaffle のスタブを 127.0.0.1 で起動し、当時の AniwaffleSpeechSynthesizer の 11 個のインスタンスについて、base_url をスタブに向けて、uvicorn を logging.json で起動した。

| スタブが返したステータス | /synthesize |
|---|---|
| 200（WAV） | 200、audio/wav、本文はスタブの WAV と同じ |
| 400、429、500、302 | 500、text/plain（`Internal Server Error`） |

失敗した 4 回とも、uvicorn.error に `Exception in ASGI application` と `httpx.HTTPStatusError: Client error '400 Bad Request' for url '…/v1/audio/speech'` の形の行が出力された。Sentry のエンドポイントのスタブには、例外のイベントが 4 件と、ログの envelope が 1 件届いた。要求の text、API キー、スタブが返したエラーの本文は、uvicorn のログにも、Sentry のスタブにも届かなかった（それぞれに入れた目印の文字列が 0 件）。

感情タグは、声が voice_tags の capability を持つときにだけ有効である。GET /v1/voices では、Nagi を含む 22 件すべてが、この capability を持っていた（2026-12-14）。

声は、/synthesize の要求ごとに選択できる。アプリが style_info の `voice` に声の ID（例 `builtin_voice_053`）を設定すると、その声で合成する。`voice` が無い場合、空の場合、文字列でない場合、一覧に無い ID の場合は、従来と同じ Nagi（VOICE_ID）で合成する。一覧は server.py の VOICE_IDS である。Aniwaffle に内蔵された声のうち、オーナーの要望により、女性の声の 11 人だけを登録している（Nagi 062、Poppy 053、Shiho 069、Indie 063、Yukino 065、Reika 066、Kohana 068、Ritsuka 048、Chinatsu 070、Maki 051、Miharu 067。番号は、builtin_voice_ に続く部分である）。声の ID を送らないアプリも、そのまま動作する。

AIAvatarKit には、/synthesize の要求にも、音声合成クラスにも、声の ID を指定する項目が無い。声は、音声合成クラスのインスタンスごとに決まる。そこで、aniwaffle_synthesizer で、声ごとに音声合成クラスのインスタンスを 1 つずつ生成し、AIAvatarKit の SpeechSynthesizerRouter に登録している。要求ごとの選択は、route 関数（style_info の `voice` を読み、一覧にある ID だけを返す数行）で行う。声は、その要求の `voice` だけで決まり、サーバーは選択された声を保持しない。感情タグは、どの声でも同じ対応で付く。声の ID と名前の一覧を返すエンドポイントは AIAvatarKit に無いため、追加していない。アプリは、一覧を自身の設定として保持する。

2026-12-15 に、ローカルで、Aniwaffle への送信だけを、送信内容をログに出す処理に置き換えて、/synthesize を呼び出した。次のことを確認した。11 人それぞれの ID を指定すると、その ID の voice が送信される。`voice` なし、未知の ID、一覧に無い男性の声の ID、空、数値、配列、null では、Nagi の voice が送信される。声を指定しても、[face:Joy] で happy のタグが付く。実際の Aniwaffle でも、11 人とも 200 で音声が返った。

character.md には、返答に付けるタグ（表情の [face:名前] と身振りの [anim:名前]）の書式と、使用できる名前の一覧を書いている。タグの数に制約は無い。以前は、「1 つの返答に 1〜2 個」（f89a956）、「合わせて 2 個まで」（a5c5c55）という制約を書いていた。これらは、了承も根拠も無いまま追加したものだったため、2026-12-15 にすべて削除した（4cf5847）。間のタグ（[pause:秒]）は、2026-12-15 に、オーナーの指示で character.md から削除した（後述）。api は、character.md をそのまま system として relay に渡す。relay も、それをそのまま Claude Code のシステムプロンプトにする。タグを数える処理も、タグを取り除く処理も、コードには無い。

数の制約を削除した文面で、ローカルで 5 個の発言を、それぞれ新しい会話として送信した。タグの数は、次のとおりだった。表情をひととおり見せるよう頼んだ返答で 20 個（表情 14、身振り 6）。身振りを順番に見せるよう頼んだ返答で 15 個（身振り 15）。あいさつと、うれしい報告で 3 個ずつ（表情 2、身振り 1）。悲しい話で 2 個。出力された名前は、すべて一覧にあるものだった。閉じていない括弧は無く、api が返す chunk の途中でタグが分割されたものも無かった。返答の中に、使用できる数の制約に言及する文は無かった。

以下は、数の制約があった期間の測定結果である（現在の文面には当てはまらない）。2026-12-15 に、ローカルで、種類の異なる 10 個の発言を、それぞれ新しい会話として送信して数えた。

それまでの文面には、タグの種類ごとに「入れたいときは入れる」という説明と例があり、合計についての規定は、末尾の「多くて 1〜2 個」の 1 行だけだった。この文面では、10 個のうち 8 個の返答でタグが 3 個以上になり、そのうち 7 個は、表情、身振り、間を 1 個ずつ付けていた。

そこで、文面を次のように変更した。合計についての規定を、タグの説明の先頭に置く。そして、「3 種類を合わせて数える」「1 個ずつ入れると 3 個になるので、そうしない」「間を入れる返答では、ほかのタグは 1 個だけ」と書く。変更後の文面では、同じ 10 個の発言で、3 個以上の返答は 0 個だった（合計は 28 個から 14 個に減った）。

この 10 個では、間のタグは 1 個も出力されなかった。そこで同じ日に、間が合う場面の発言（話題を切り替える、ためらってから言う、長めに語る、短いお話、落ち着かせる、言いにくいこと、なぞなぞ、考え込む）を 8 個送信して数えた。変更後の文面では、8 個のうち 6 個の返答に間が 1 個入り（残りの 2 個は表情と身振り）、3 個以上の返答は 0 個だった。それまでの文面では、8 個すべてに間が入ったが、7 個が 3 個以上だった。間は、合う場面では、2 個までという制約の範囲内で出力されている。返答は毎回変わる。いずれの結果も、10 個と 8 個の発言から得たものであり、常に守られることまでは確認していない。

その後、同じ日に、オーナーの指示で、間のタグを削除した（Item 32）。character.md から、間に関する記述（タグの説明の「間」、間の項目と例、数え方の「3 種類」）をすべて削除した。タグは表情と身振りの 2 種類とし、合わせて 2 個までとした（この数の制約は、その後に削除した。前述）。ChatdollKit が [pause:秒] を間として処理する実装は、アプリに残っている（アプリは変更していない）。ただし、character.md に書いていないため、返答には出力されなくなる。削除後、ローカルで 8 個の発言（先の 10 個に含まれる 5 個と、間が合う場面の 3 個）を、それぞれ新しい会話として送信した。[pause: は 8 個とも 0 個で、3 個以上の返答は 0 個だった（タグの合計は 15 個で、表情 9、身振り 6）。本番の DB には、削除前の、[pause:秒] を含む返答が履歴として残っている。その会話の続きで、履歴にならって間のタグが出力されることがあるかは、確認していない。

長い説明を求める発言（料理の作り方を順番に、など）では、返答が 5〜6 文になり、文の間に改行や空行が入る。これは、character.md の「ふつうは 1〜3 文」より長い。同じ発言を 3 回ずつ送信すると、現在の文面でも、それまでの文面でも、3 回とも改行が入った。したがって、タグの規定を書き直したことが原因ではなく、以前からの動作である。行頭に番号や記号は付いていなかった。改行が、読み上げと画面にどう反映されるかは、実機では確認していない。

会話履歴は、api が AIAvatarKit の SQLiteContextManager を使って、/data/aiavatar.db（ボリューム history）に保存する（テーブル chat_histories。1 メッセージが 1 行）。履歴は、要求の context_id ごとに分かれる。context_id が付いていない場合と、その context_id の行がサーバーに 1 つも無い場合は、新しい context_id を生成して返す。session_id と user_id は、履歴の検索には使わない。api は、その context_id の行を新しい順に 100 行（50 往復）まで relay に送るが、relay は最後のユーザー発言だけを使う。LLM が見る履歴は、Claude Code のセッション（後述の「relay の作り」）が持つ。

利用者が返答を遮ったときは、アプリが次の要求の metadata で、利用者が聞いた範囲（`heard_reply`）と、返答を聞く前に取り消した発言（`unanswered_request`）を知らせる。api は、取り消した発言を次の発言と 1 つの要求にし、聞いた範囲を要求の先頭の注記にして、Claude に渡す。aiavatar.db の chat_histories は、聞いた範囲に切り詰めない。

Claude の文もツールも出ないうちに取り消された発言は、relay が会話から外す（relay.py の `Unanswered`）。残すと、その発言が、会話の履歴と次の要求の両方に入る。2026-12-16 から 2027-01-02 までの本番の記録では、答えの無い発言か合図が残ったあとの返事は、12 件中 12 件で思考していた（ほかの要求も含めた 260 件では 81 件）。

| 状況 | relay の動作 |
|---|---|
| 次の要求に、取り消した発言が入っている | そのまま送る。AIAvatarKit の `merge_request_prefix` は除く |
| 次の要求に、取り消した発言が入っていない | 取り消した発言を、次の要求の前に足す |
| 取り消した発言に、自発的な発話の写しか記憶を添えていた | 次の要求に、もう一度添える |
| 文かツールが出たあとに取り消された | 会話から外さない |
| 静かにする頼みの登録など、その発言だけに添えた知らせがある | 会話から外さない |
| 接続し直すのを待つ間に、次の要求も取り消された | 接続は止めず、Claude に送っていない発言も、その次の要求の前に足す |
| 次の要求が合図 | 外す前の会話で接続し直す。Claude に送っていない発言は、そのあとの利用者の発言の前に足す。接続を待っている発言を合図が引き継いだときは、接続し直さず、外した発言も、そのあとの利用者の発言の前に足す |
| 別の会話に替わった | 待っていたプロセスと一緒に、Claude に送っていない発言も破棄する |

会話から外すには、`resume_session_at` で接続し直す必要がある。本番のログでは、閉じてから接続し終えるまで中央値 0.89 秒かかったので、取り消した直後に次の要求が届くと、その分だけ待つ。

履歴の有効期限は、無効にしている。AIAvatarKit の既定では、1 時間より古い行を LLM に渡さない（SQLiteContextManager の context_timeout=3600）。server.py は、context_timeout=0 を指定した SQLiteContextManager を ChatGPTService に渡している（0 以下を指定すると、期限の条件が付かない）。これは、アプリを開き直しても前の会話を続けられるようにする変更の 1 つ目である。アプリが context_id を保存し、次回の起動時に付与する変更は、1aa1335 の ConversationContextStore で行った（[architecture.md](architecture.md)）。

2026-12-15 に、ローカルで、Claude を呼び出さないスタブの relay（受け取った messages の件数を返す）を起動して確認した。行の時刻を 2 時間前にすると、変更前は、system と今回の発言の 2 件だけが渡った。変更後は、履歴のすべてが渡った。変更前のコードで作成した DB も、そのまま読み込めた。

同じ DB のテーブル performance_records には、1 往復ごとの所要時間と、要求と返答の本文（request_text、response_text）が保存される（AIAvatarKit の STSPipeline が既定で行う動作）。本文は、ログにも Sentry にも出力されない。ただし、会話の本文は、chat_histories とこのテーブルの 2 か所に残る。どちらのテーブルにも、行を削除する処理は無く、行は増え続ける。

履歴の DB は、Docker の名前付きボリュームの中にだけ存在する。自宅のホストでは、deploy.sh が /var/lib/srdcompanion/repo/backend で compose を実行する。そのため、ボリューム名は backend_history になり、ホスト（LXC）の rootfs 内にある、Docker の既定のディレクトリに保存される。create.sh が登録する Proxmox の vzdump のジョブが、LXC の rootfs 全体を毎日 Proxmox の local にバックアップする（[delivery.md の「ホストのバックアップ」](delivery.md#ホストのバックアップ)）。それ以外に、ホストの外部へコピーする処理は無い。この変更より前の create.sh で作成したホストでは、同じ VMID で create.sh をもう一度実行するまで、ジョブは登録されていない。操作ごとに履歴が残るかどうかは、次の表のとおりである。

| 操作 | 履歴 |
|---|---|
| 通常のデプロイ（deploy.sh の `docker compose up -d --remove-orphans` と、それに続くイメージの整理） | 残る |
| コンテナの再作成、`docker compose down`（-v なし）、`docker volume prune`（-a なし） | 残る |
| ホスト（LXC）の再起動 | 残る（ボリュームは rootfs 上にあり、起動時に削除する処理は無い。実際の再起動では確認していない） |
| 同じ VMID で、create.sh や setup.sh を再実行する | 残る（create.sh は LXC の作成をスキップし、setup.sh はボリュームを変更しない） |
| `docker compose down -v`、`docker volume rm backend_history`、`docker volume prune -a` | 消える |
| LXC を削除して再作成する、別の VMID で作成する、rootfs が破損する | 消える（新しいホストには引き継がれない）。vzdump のアーカイブから `pct restore` で復元すれば、最後のバックアップ（毎日 04:00）の時点まで戻る |

コンテナの再作成、down、volume prune、down -v の 4 つは、2026-12-15 に、ローカルの小規模な compose（名前付きボリュームが 1 つ）で実際に確認した。Docker の文書にも、次のように書かれている。`docker compose down` が既定で削除するのはコンテナとネットワークで、名前付きボリュームを削除するのは `-v` を付けたときである。`docker volume prune` が既定で削除するのは、名前の無いボリュームだけである。履歴が消えたあとに、アプリが以前の context_id を付けて送信した場合、サーバーにはその context_id の行が無いため、新しい context_id を生成する。エラーにはならず、新しい会話になる。

relay のボリューム sessions（ホストでのボリューム名は、同じ規則で backend_sessions になる）も、上の表と同じ操作で残り、同じ操作で消える。ただし、`docker volume rm` の対象は backend_sessions に読み替える。sessions が消えると、api の SQLite に履歴が残っていても、relay の find_session は context_id のタグが付いたセッションを見つけられない。relay は予備のプロセスで新しいセッションを始めるので、Claude は前の内容を覚えていない。

## relay の作り

Agent SDK は、Claude Code のプロセスを起動して通信する。プロセスを起動してから最初のトークンまでの時間は、2026-12-13 のローカルでの実測で、予備のプロセスが無い場合が 1.25〜1.40 秒、ある場合が 0.61〜0.78 秒だった。1 つのプロセスは、会話を 1 つしか扱えない。

会話の履歴は、Claude Code のセッションに持たせる（Item 49）。api は、aiavatar の ChatGPTService.edit_chat_completion_params で、会話の context_id を OpenAI の metadata に入れて relay に送る。relay は、最後のユーザー発言だけを渡す。会話と Claude Code のセッションの対応は、SDK の tag_session でセッションに付けた context_id のタグで持つ（自前の表は作らない）。

| 要求の状態 | relay の処理 |
|---|---|
| 同じ会話の前の要求が、まだ生成中 | 前の要求の生成を interrupt で止め、前の要求がそのプロセスを残すのを待ってから、下の行の「残っている」として続けて query する（relay.py の Conversations.take と Running） |
| 同じ会話のプロセスが残っている | そのプロセスに続けて query する（relay.py の Conversations。残すのは直近の 1 つだけ）。残るのは、答え終えたプロセス、relay の起動時に直近のセッション（list_sessions）を resume で接続しておいたもの、途中で切れた要求のプロセス（interrupt で生成を止めたもの）である |
| 会話のセッションがある | resume で接続する。探す順は、ID が context_id のセッション（get_session_info。b63b3b2〜b4339e6 で、セッション ID を context_id にして始めたもの）、次に list_sessions でタグが context_id のセッション |
| 会話のセッションが無い（新しい会話） | 起動しておいた予備のプロセス（Pool の spare。保存する）で答える |
| 自発的な発話（合図の要求） | 会話のセッションを使わず、専用の予備のプロセスで、1 回ごとに新しいセッションを作って答える。このセッションは保存しない。話した文は、次に利用者が話したときに、会話のセッションへ伝える。記憶のファイルの本文は、要求ごとにフックで渡す（システムプロンプトに入れると、起動の引数に本文が出る） |
| context_id が無い（起動時の確認） | 保存しない Claude Code で答える。予備を使うと、確認のセッションが保存され、探す対象と直近のセッションに混ざるため |

自発的な発話を会話のセッションで続けない理由は、使うトークンの量である。材料と検索の結果が会話に残り、1 時間空くたびに、会話の全部をキャッシュに書き直す。2026-12-25 に本番の 60 件の合図を再生すると、使うトークンが、材料を渡す前の約 6 倍になった。

会話のセッションの内容は、自発的な発話のセッションには渡らない。呼び方や話し方への頼みに従えるよう、利用者の直近の発言（2 日以内）と記憶の本文を渡す。自分から話すことへの頼みは、これとは別に保存する（「自分から話すことへの頼み」）。

答え終えるたびに、そのセッションに tag_session で context_id のタグを付け直す。list_sessions は、タグを transcript の末尾 64KB（SDK の LITE_READ_BUF_SIZE）からしか読まないので、最初の 1 回だけでは、会話が長くなるとタグを読めなくなる。tag_session は、ファイルを O_WRONLY | O_APPEND で開いて追記する。relay がタグを付けるのは、ResultMessage を受け取ったあと（そのプロセスが次の query まで書かない間）だけである。

resume は、接続するときにしか指定できない。新しい context_id は、api の aiavatar が要求を受けてから uuid4 で作るので（STSPipeline。作り方を差し替えるフックは無い）、前もってその ID でプロセスを用意できない。そのため、新しい会話は、会話を決めずに起動しておいた予備のプロセスで答え、あとからタグで対応を付ける。SDK の fork_session は、移し先の ID を指定できないので、セッションを context_id の名前に移す方法は無い。

ほかに、次の 2 つの場面で、次の要求の前にプロセスを用意しておく。

- relay の起動時: 予備のプロセスと、直近のセッションを resume したプロセスを、character.md と LLM_MODEL（api と同じ値）で接続しておく。アプリは context_id を保存して同じ会話を続けるので、再起動の直後の要求は、たいてい直近のセッションの続きになる。要求のシステムプロンプトかモデルが違えば、使わずに接続し直す。
- 途中で切れた要求（アプリの取り消し）のあと: SDK の interrupt で生成を止め、同じプロセスを残す。止めずに閉じると、SDK の disconnect は、プロセスが応答を書き終えて終了するのを最長 5 秒待つ（ローカルで 4.4〜4.6 秒かかった）。ResultMessage を受け取ったあとの失敗では、閉じてから resume で接続しておく。

同じ会話の要求が、前の要求の生成中に relay に届くことがある（api が、前の要求の relay への HTTP を閉じる前に、後の要求を送った場合）。このとき、後の要求がそのまま resume すると、前の要求のプロセスがまだ書いている transcript に、2 つ目のプロセスが書く。2026-12-17 に、backend のイメージ（claude-agent-sdk 0.2.193、同梱の CLI 2.1.346）で、同じセッションを 2 つのプロセスで resume すると、どちらも同じ transcript に書くことを確認した。SDK と CLI に、これを防ぐ機能は無い。そこで relay は、生成中の要求を 1 つ登録しておき（Running）、同じ会話の後の要求が来たら、次のように引き継ぐ。

| 前の要求の状態 | 後の要求の処理 | 前の要求の処理 |
|---|---|---|
| query を送り、ResultMessage を待っている | interrupt を送り、前の要求が終わるのを待つ | interrupt で届く ResultMessage を、is_error でも失敗にせず、プロセスを残して終わる |
| take の途中か、query の前（答え直しでプロセスを替えている間を含む） | interrupt を送らずに、前の要求が終わるのを待つ | query せずに、プロセスを残して終わる |
| 後の要求の interrupt が例外になった | 待たずに、kept が空なら resume に進む（いまの処理） | 生成を続ける |

ログには「conversation: a request for the same conversation is still running; interrupts it」が出る（会話の本文も context_id も含まない）。待つ時間に自前の上限は設けない。打ち切ると、2 つのプロセスが書く経路に戻るためである。interrupt の応答の待ちには、SDK の既定の 60 秒の上限がある。前の要求の発話と途中までの返答は、同じプロセスの transcript に残り、そのあとに後の要求の発話が続く。前の要求が query の前に引き継いだ場合は、前の要求の発話は Claude に渡らない。

2026-12-17 に、ローカルでこの経路を確認した。relay を直接呼び、前の要求の生成中（送ってから 0 秒後、1.0 秒後）と、前の要求が take で kept の準備を待っている間に、後の要求を送った。どの場合も、後の要求は 0.76〜0.86 秒で 1 文目を返し、ログに上の行が出て、resume は 0 回だった。transcript は、前の要求の発話、`[Request interrupted by user]`、後の要求の発話の順に並び、最後に聞いた 3 つの内容をすべて答えた。relay のコンテナの中の Claude Code のプロセスは、0.5 秒ごとに 213 回数えて、2 個（予備と、会話のプロセス）が 203 回、3〜4 個（閉じている途中のプロセスを含む）が 10 回で、`--resume` 付きのプロセスは 0 個だった。

アプリ（ChatdollKit）は、後の要求を送ってから前の要求を Abort する。DialogProcessor.StartDialogAsync（app/Assets/ChatdollKit/Scripts/Dialog/DialogProcessor.cs:142〜146）は、StopDialog を呼んで前の要求を取り消し、同じフレームで後の要求を送る。前の要求を Abort するのは AIAvatarKitService.StartStreamingAsync（:210〜243）で、`await UniTask.Delay(10)` のあとに取り消しを確認したときである。そのため、Abort は後の要求を送ったあとになる。api（aiavatar 0.9.2）は、前の要求が切断されたことを受けてから、relay への HTTP を閉じる。後の要求は、SQLite を読み書きしてから relay に送る。どちらが先に relay に届くかは、この 2 つの処理時間で決まる。

2026-12-17 に、api を通して、アプリの順序（後の要求 B を送り、16 ms 後に前の要求 A を閉じる）で main の relay と比べた（burrfish が計測した。api は main のイメージで、relay は main のイメージと、そのイメージにこの relay.py だけをコピーしたイメージを交互に起動した）。値は、B の送信から、voice_text が空でない最初の chunk までの秒である。

| 経路 | relay | 回数 | B の 1 文目（秒） | 中央値 | 上のログの行 | resumes a session |
|---|---|---|---|---|---|---|
| Item 47（A を送って 0.5 秒後に B） | この relay | 5 | 1.186、1.351、1.070、1.337、1.253 | 1.253 | 1 | 0 |
| 同上 | main | 5 | 1.619、1.037、2.908、2.079、2.066 | 2.066 | — | 4 |
| 同上（2 回目） | この relay | 5 | 1.080、1.082、1.128、1.564、1.137 | 1.128 | 0 | 0 |
| 割り込み（A に長い返答を求め、A の 1 文目の 1 秒後に B） | この relay | 3 | 1.616、1.595、1.225 | 1.595 | 2 | 0 |
| 同上 | main | 3 | 1.410、2.667、1.735 | 1.735 | — | 2 |

main の relay では、8 回のうち 6 回、B が A の切断より先に relay に届き、2 つ目のプロセスで resume した（2 つのプロセスが同じセッションに書く経路）。その 6 回で、B が 1 文目を返すまでは 1.62〜2.91 秒だった。この relay では、13 回のうち 3 回、上のログの行が出て、resume は 0 回だった。その 3 回で、B が 1 文目を返すまでは 1.07〜1.60 秒だった。最後に B で話した内容を聞くと、どちらの relay も正しく答えた。aiavatar.db には、取り消した A が途中まで返した文は保存されず、A と B をつないだ要求とその返答だけが保存された。生成していない Claude Code に interrupt を送り、続けて query した場合も（haiku）、interrupt は 0.009 秒で返り、余分な ResultMessage は出ず、次の query は正しく答えた。

これより前に、アプリと逆の順序でも計測した（A を送り、δ 秒後に A の接続を閉じてから B を送る）。2 つの構成を同時に起動し、試行を交互に 30 回送った（lookdown が計測した）。B が 1 文目を返すまでの中央値は、δ が 0.5、1.5、2.5 秒で、main が 1.293、1.163、1.201 秒、この relay が 1.058、1.075、1.104 秒だった。この順序では、api は B を relay に送る前に A の HTTP を閉じていた。そのため、どちらの relay も新しい経路を通らなかった（main では「resumes a session」が 0 回で、この relay で上に書いた行が出た回数も 0 回だった）。差は、Claude の API が応答するまでにかかる時間が揺れる範囲に収まる。

resume が失敗した場合は、予備のプロセスで新しいセッションとして答え直す。対象は、resume の接続の例外と、resume したプロセスが最初の文を返す前に出した例外である。ResultMessage の is_error のうち、Claude の API のエラーは、次の表のとおり、400 と 413 のほかは答え直さない。答え直したセッションにも context_id のタグを付けるので、list_sessions（新しい順）で次から先に見つかる。アプリは、起動してから最初の返事を受け取るまで、保存した context_id を毎回付けるので、答え直さないと、同じセッションを探して同じ失敗を繰り返す。

2026-12-16 に、ローカルで、transcript を壊して resume を試した（会話ごとに 2 回送った）。どの場合も、要求は失敗しなかった。

| 壊し方 | 結果 |
|---|---|
| 末尾に JSON でない行を足した | Claude Code が読み飛ばして resume した。前の内容を答えた |
| 末尾の行を途中で切った | 同上（1 回目は 2.69 秒、2 回目は 0.86 秒） |
| 最初の発言の行とタグの行を残し、間を形の合わない JSON（message が null の assistant の行）にした | 同上 |
| 全部の行を JSON でない行にした、空にした、タグの行だけを残してほかの行を壊した | list_sessions がセッションを返さなかった（要約を取り出せないセッションは一覧に出ない）。予備のプロセスで新しく始めて答え、タグを付け直した。前の内容は覚えていなかった |

resume そのものが失敗する条件は、作れなかった。そのため、答え直す処理は、relay のコンテナの中で relay.py を読み込み、connect と query を例外にする差し替えで確認した。resume の接続の失敗と、resume したプロセスのクエリーの失敗のどちらでも、予備のプロセスで答え直し（返答 44 文字）、そのあと find_session が見つけるセッションは、答え直した新しいセッションに変わった。

### 固まった relay と api は、起動し直す

Docker の `restart: unless-stopped` は、プロセスが終了したときだけ起動し直す。プロセスが動いたまま応答しなくなった場合のために、compose.yaml の healthcheck が 10 秒ごとに [healthcheck.py](../backend/healthcheck.py) を実行する。次のどちらかのとき、プロセスを終了させ、`restart` に起動させる。

- 10 秒以内の応答が、2 回続けて無い
- 起動してから 60 秒以上、接続を拒否し続ける

healthcheck は、relay では /health を、api では /openapi.json を読む。api の /health は relay に問い合わせるので、relay が固まったときに、api まで終了させるおそれがある。

2026-12-27 に、本番と同じ設定のローカルのコンテナで確認した。

| 場面 | 結果 |
|---|---|
| relay か api のプロセスを SIGSTOP で止める、イベントループを塞ぐ | どれも 25〜26 秒で終了し、起動のあと、同じ会話で返答した |
| relay が、要求を受け付ける前に固まる | 69 秒と 71 秒で終了した |
| CPU を 0.6 個に絞り、30 秒間に 212 回話す | 起動し直さない。応答は最大 0.08 秒だった |
| CPU を 0.15 個に絞って起動する | 起動し直さない。relay は 22 秒、api は 25 秒で要求を受け付けた |
| relay と api を 26 秒間 pause し、再開する | 起動し直さない |
| relay だけが 32 秒間応答しない | api は起動し直さない |

コンテナが pause のままなら、healthcheck も実行されず、`docker compose up -d` も失敗する。自宅のホストでは、2 分ごとに実行される [deploy.sh](../deploy/host/deploy.sh) が、2 回続けて pause だったコンテナを再開する。Docker は自分では pause しないので、誰かが pause したあとに戻し忘れた場合に当たる。意図して長く止めるときは、`systemctl stop srdcompanion-deploy.timer` で deploy.sh を止めてから pause する。timer が動いている間は、deploy.sh が `docker compose stop` で止めたコンテナも起動するので、止め方は同じになる。

### Claude の応答が来ないときは、2 本目を送る

要求か応答が、回線の途中で失われることがある。Claude Code は、既定では応答を 180 秒待つ（https://code.claude.com/docs/en/errors の「No response from API」）。アプリは /chat を 30 秒で打ち切るので、その前に返答が失われる。応答が失われたのか、Claude の応答が遅いだけなのかは、待っている側から区別できない。期限を決めて要求を捨てると、応答が毎回その期限より遅いときに、返答できなくなる。

relay は、応答が始まらなければ、元の要求を残したまま 2 本目を送り、先に始まった応答を使う（[claude_api.py](../backend/claude_api.py)）。送るまでの時間は、接続の状態で変える。通らない接続が残っていれば、1 本目も新しい接続で送る。relay は、応答を待つ間も 2 秒ごとに Claude の側へ TCP の ACK を求める（keepalive）。

| 接続の状態 | 次を送るまでの時間 |
|---|---|
| 3 秒を超えて、ACK が返らないか、つながらない | 5 秒 |
| ACK が返る（Claude の応答が遅いだけとみる） | 10 秒 |
| 要求が失敗した | すぐに送る |

1 つの要求につき、最大で 3 本まで送る。ACK が返っていても 10 秒で送るのは、ACK を返す相手より先で要求が失われた場合に、返答できるようにするためである。応答が 10 秒以内に始まれば、使用量は増えない。

10 秒は、次の比較で決めた（スタブを使った計測）。15 秒では、relay が 14 秒でツールを止めるので、検索が拒否された。

| 送るまでの時間 | 1 本目だけに応答が来ない | 同じ場面での検索 | 7 秒、12 秒、20 秒の遅れで送る本数 |
|---|---|---|---|
| 5 秒（abe88de） | 5.8 秒で話し始める | 成功 | 2、3、3 |
| 8 秒 | 8.8 秒 | 成功 | 1、2、3 |
| 10 秒（採用） | 10.8 秒 | 成功 | 1、2、2 |
| 15 秒（7be599f） | 15.8 秒 | 拒否 | 1、1、2 |

ACK が返らない接続は、7 秒で切断する。切断するまでの時間は、次の比較で決めた。

| 切断するまでの時間 | 5 秒か 6 秒の途切れ | 8 秒の途切れ | 接続が切れたまま戻らない |
|---|---|---|---|
| 5 秒（7be599f） | 切断する | 切断する | 6.5 秒空く |
| 7 秒（採用。abe88de と同じ） | 切断せずに、そのまま話す | 切断する | 8.5 秒空く |
| 10 秒 | 切断せずに、そのまま話す | 切断せずに、そのまま話す | 11.6 秒空く |

返答の途中で応答が切れたとき、Claude Code 2.1.346 の動作は、終わった content block（文やツールの呼び出しの 1 まとまり）があるかで変わる（スタブで確認した）。

| 切れるまでに届いた content block | Claude Code の動作 |
|---|---|
| 1 つも終わっていない | 要求を最初から送り直す。利用者は、同じ話を 2 回聞く |
| 1 つ以上終わっている | 終わった分を会話に残し、「Your response above was cut off mid-stream. Resume directly from where it stops」と Claude に頼む |

話の途中で切れると、文の content block は終わっていないので、以前は最初から話し直した。relay は、応答が文の途中で切れたら、その content block を閉じるイベント（content_block_stop）を足してから応答を終える（claude_api.py の events）。単語や表情のタグの途中で閉じると、続きがうまくつながらないので、文の終わりまでそろってから Claude Code に渡す。1 文目の途中で切れたときは、まだ何も話していないので、始めから送り直す。続きの始めが、話し終えた文と同じなら、その文は渡さない。少しだけ変えて言い直した文は、途切れる前に Claude が書きかけていた次の文と書き出しが違うときだけ、言い直しとみて渡さない。Claude Code は、下の行の動作になり、切れた所から続ける。Claude の側が応答の途中で返すエラー（SSE の error イベント）も、同じ扱いにする。Claude Code が続きを頼むのは、3 回までである。30 秒の間に 4 回目が切れたら、閉じずに接続ごと切り、その続きの要求だけを送り直させる。会話の圧縮は、途切れた要約の続きを頼めずに失敗するので、この処理を通さず、最初から送り直させる。続きは Claude が新しく書くので、切れなかった場合と同じ文になるとは限らない。

Claude Code の要求は、同じコンテナの relay（`ANTHROPIC_BASE_URL`）を通って api.anthropic.com に届く。会話の処理と同じプロセスなので、この処理だけが止まることは無い。222a8e9 では、同じ機能を持つ Envoy（`hedge_on_per_try_timeout`）を別のコンテナで使っていた。Claude Code は接続先を起動時にしか決めないので、会話の途中で Envoy が止まるか固まると、返答が戻らなかった。

接続先が api.anthropic.com でないと、Claude Code は WebFetch の渡し方と、裏の要求のモデルを変える。relay は、環境変数 `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL` を付けて、直接つなぐときと同じツールとモデルで要求を送らせる。この変数は Claude Code の文書に無いので、Claude Code を更新したときに効かなくなることがある。効かなければ、check_image.sh が失敗する。

2026-12-27 に、ローカルのコンテナの中で、アプリから見てルーターの先にあたる場所でパケットを破棄し、話し始めまでの時間を比べた。

| 場面 | 毎回の要求に 6 秒の期限（b6fc37e） | 直接つなぐ（26b4568） | relay が 2 本目を送る（いま） |
|---|---|---|---|
| 応答が毎回 7 秒遅い | 45 秒待っても返答なし | 7.0 秒、7.1 秒 | 7.1 秒 |
| 毎回 12 秒遅い | 計測していない | 24.3〜24.8 秒 | 12.3 秒 |
| 検索のあと、開いている接続がすべて通らなくなる | 13.5 秒、14.3 秒 | 7.8 秒、8.3 秒 | 5.8〜6.0 秒 |
| 要求が届いた直後に、開いている接続がすべて通らなくなる | 13.6 秒 | 19.9 秒 | 5.9〜6.2 秒 |
| 要求が、5 秒間届かない | 7.3 秒、7.9 秒 | 7.9 秒、8.8 秒 | 6.0 秒 |
| 同じく 7 秒間 | 8.0 秒、8.3 秒 | 8.7 秒、8.8 秒 | 8.0 秒、8.2 秒 |
| 同じく 9 秒間 | 9.8 秒 | 10.0 秒 | 10.0 秒、10.7 秒 |
| 応答が、5 秒間届かない | 5.3 秒、7.6 秒 | 7.9 秒、10.8 秒 | 7.0 秒、7.1 秒 |
| 同じく 7 秒間 | 8.3 秒、9.4 秒 | 10.8 秒、10.9 秒 | 8.1 秒、9.1 秒 |
| 同じく 9 秒間 | 10.4 秒 | 11.2 秒 | 10.1 秒、10.3 秒 |
| 同じく 14 秒間 | 15.8 秒 | 19.3 秒 | 15.2 秒 |
| 同じく 20 秒間 | 21.5 秒 | 計測していない | 21.7 秒 |

送る本数の上限は、5 秒ごとに送る方式（abe88de）で比べて決めた。最大 4 本では、3 本と同じ速さだった。最大 2 本では、9 秒間の途切れで最大 1 秒ほど遅くなる回があった。

途切れが終わったあとに、すぐ送れるよう、relay のコンテナでは、再送と接続のやり直しの間隔を 1 秒までにしている（`net.ipv4.tcp_rto_max_ms`。Linux 6.15 から）。既定では、間隔が 2 倍ずつ延びる。

通信を止めない比較では、話し始めの中央値は、abe88de が 0.97 秒（209 発言）、いまの方式が 0.98 秒（205 発言）だった。どちらも、2 本目は送っていない。

止まった処理は、relay のログで分かる。

| ログ | 意味 |
|---|---|
| `conversation: Claude responded in <秒> (Claude Code ready in <秒>)` | 要求を送ってから応答が始まるまでの時間と、Claude Code を受け取るまでの時間 |
| `conversation: Claude API retry …` | Claude Code が要求を送り直した |
| `conversation: ended without a response, <秒> after …` | 応答が始まる前に要求が終わった。Claude Code の用意を待っていたか、Claude の応答を待っていたかが分かる |

### Claude の利用上限

サブスクリプションには、5 時間の上限と、週の上限がある。達すると、解ける時刻まで、どの要求も 429 になる。2026-12-27 10:15 に週の上限に達し、2027-01-01 の 0 時に解けるまで、返答できなかった。その間の要求は 42 回（利用者の発言 39 回、自発的な発話 3 回）で、どれも失敗し、アプリは「通信の状態を確認して、もう一度話しかけてください」と表示した。

Claude Code は、上限に達すると、解ける時刻を RateLimitEvent で知らせ、リトライせずに 1 秒以内に失敗を返す。relay は、これを読んで、次のように動く（[limits.py](../backend/limits.py)）。

| 要求 | 上限に達している間の動作 |
|---|---|
| 利用者の発言 | 「ごめんね、クロードの利用上限に達していて、いまは返事も、頼まれたこともできないんだ。1月1日の午前0時ごろ、また話せるようになるから、そのときに、もう一度言ってね。」のように、解ける時刻を話す |
| アプリを開いたときの合図 | 同じ内容を話す。利用者はまだ何も言っていないので、「もう一度言ってね」は付けない |
| リマインダー、ポモドーロ、やることを終えた合図 | Claude を使わない決まった文で知らせる（server.py の fallback_of）。上限でなくても、Claude が 15 秒以内に話し始めなければ、この文を話す。障害のとき、Claude Code は約 3 分リトライし、アプリは 30 秒で打ち切るためである |
| 自発的な発話、触れられたときの合図 | 話さない。アプリが合図の前に読む /proactive も false を返すので、キャラは行動をやめない |

- 上限に達している間も、利用者の発言は、毎回 Claude に送る。失敗した要求は使用量にならず、予定より早く解けたときに、すぐ戻れる。
- 答えられなかった発言は、transcript に残り、次の発言と 1 つのメッセージになって Claude に届く。最初に成功する要求には、「それらには答えず、最後の発言にだけ答える。頼みごとがあれば、いまも必要かを尋ねる」と添える。失敗した要求に添えた注記も会話に残るので、上限の間は 1 回だけ添え、解ける時刻を過ぎた最初の発言には、もう一度添える。
- Claude が答えなかった合図は、会話から外す（relay.py の unanswered_signals）。残すと、Claude は次の発言より合図に答え、リマインダーをもう一度話す。「応じ終えた」と添えても、本物の Claude で 12 件中 10 件に起きた。外すには、Claude Agent SDK の `resume_session_at` で、合図の前のメッセージから会話を続ける。代わりに話した文は、自分から話した文として、次の発言に添える。
- 短い間に要求が多すぎるときの 429 は、利用上限とは別で、Claude Code がリトライする。
- /health の `claude` は、上限に達している間は `usage limit until <時刻>` になる。

### Claude の API のエラーでは、セッションを替えない

| resume したプロセスの失敗 | relay の処理 |
|---|---|
| resume で接続するときの例外 | 予備のプロセスで、新しいセッションとして答え直す |
| ResultMessage の is_error で、subtype が success 以外（error_during_execution など。Claude Code 自身のエラー） | 同上 |
| ResultMessage の is_error で、subtype が success、api_error_status が 400 か 413 | 同上 |
| ResultMessage の is_error で、subtype が success、api_error_status がそれ以外か None | 答え直さずに、要求を失敗させる。セッションは替えない。ログに `conversation: Claude API failed (status <番号>); keeps the session` を出す |
| query と receive_response が上げる、そのほかの例外（プロセスの終了など） | 予備のプロセスで、新しいセッションとして答え直す |

利用上限だけは、失敗にせず、代わりの文を話す（下の「Claude の利用上限」）。

要求を失敗させたあとは、answer の finally が、失敗したプロセスを閉じ、同じセッションを resume で接続しておく。次の要求は、そのプロセスで答えるので、会話の内容が残る。答え終えて残したプロセス（Conversations.keep）が失敗したときは、以前から、この処理だった。

API のエラーで答え直さない理由は、次のとおりである。

- claude-agent-sdk 0.2.193 は、API の失敗で終わった実行を、`subtype: "success"`、`is_error: true` で返す（`_internal/query.py` の `_error_result_text` の docstring）。`api_error_status` は、そのときの HTTP ステータスである（`types.py` の ResultMessage）。Claude Code 自身のエラーは、`error_during_execution` などの subtype で届く。
- Claude Code の CLI は、API の一時的なエラーを、ResultMessage を返す前にリトライする（https://code.claude.com/docs/en/errors の「Automatic retries」、https://code.claude.com/docs/en/env-vars の `CLAUDE_CODE_MAX_RETRIES`。既定 10 回）。relay が受け取るのは、リトライのあとのエラーである。
- 新しいセッションに替えても、送る先は同じ API である。答え直しが成功するのは、その間にエラーが止んだ場合だけで、そのとき会話の内容が消える。
- 答え直すのは、セッションの内容が原因になりうるエラーだけにする。https://platform.claude.com/docs/en/api/errors （Anthropic が API のエラーを一覧にした文書）で、要求の内容が原因になりうるのは、400 `invalid_request_error`（「There's an issue with the format or content of your request.」）と 413 `request_too_large`（「Request exceeds the maximum allowed number of bytes.」）である。401、402、403 は認証、請求、権限、429 はレート制限と利用上限、500、504、529 は Anthropic 側の障害である。400 には、利用上限（spend limit）も含まれる。この場合は、答え直しも失敗する。そのとき answer の finally は、答え直しに使った新しいセッションを resume で接続しておく。次の要求は、そのプロセスで答える（Conversations.take は、残したプロセスがあれば find_session を呼ばない）。そのため、利用上限が解けて答えが成功すると、新しいセッションにタグが付き、前の会話の内容は消える。この動作は、0166867 から変えていない。

2026-12-17 に、ローカルで、同梱の CLI 2.1.346 を、エラーを返す HTTP サーバーに向けて（ANTHROPIC_BASE_URL。`CLAUDE_CODE_MAX_RETRIES=0`、ネットワークの無いコンテナ）、ResultMessage を読んだ。

| サーバーの応答 | subtype | api_error_status | terminal_reason |
|---|---|---|---|
| 400 invalid_request_error | success | 400 | api_error |
| 413 request_too_large | success | 413 | image_error |
| 429 rate_limit_error | success | 429 | api_error |
| 500 api_error | success | 500 | api_error |
| 529 overloaded_error | success | 529 | api_error |
| 200 のあと、message_start の無い SSE の error イベント | success | None | api_error |
| 接続の拒否（ECONNREFUSED） | success | None | api_error |

失敗した要求で送った発言は、transcript に残る（user の行と、isApiErrorMessage が true の assistant の行）。同じプロセスで次の発言を送ると、CLI は、失敗した発言と次の発言を、1 つの user のメッセージにまとめて API に送った（API エラーを書いた assistant の行は送らなかった）。

同じ日に、ローカルで、relay のコンテナの中で relay.py を読み込み、ResultMessage を API のエラーに差し替えて確認した（Claude の API は本物。差し替えたのは、relay の再起動の直後に、起動時に resume したプロセスへ送った要求の ResultMessage だけ）。会話の最初に「私の好きな果物はびわです。」と伝え、relay を再起動し、失敗させた要求のあとで「私の好きな果物は何？」と聞いた。

| 差し替えた ResultMessage | 失敗させた要求 | find_session が返すセッション | 次の要求の返答 |
|---|---|---|---|
| success、529 | 失敗した | 同じ | びわを答えた |
| success、503 | 同上 | 同じ | 同上 |
| success、429 | 同上 | 同じ | 同上 |
| success、None | 同上 | 同じ | 同上 |
| success、400 | 新しいセッションで答え直した | 新しいセッション | 覚えていなかった |
| error_during_execution、None | 同上 | 新しいセッション | 同上 |
| success、529（変更前の relay。0166867） | 同上 | 新しいセッション | 同上 |

同じ日に、変更前（0166867）と変更後の relay.py を、同じイメージの 2 つのコンテナで動かし、交互に /v1/chat/completions へ送って、1 文目の chunk を受信するまでの秒を測った（要求の間を 6 秒あけ、「ただいま。」を送った）。

| 場面 | 変更前 | 変更後 |
|---|---|---|
| 新しい会話の 1 回目（12 回ずつ） | 中央値 0.827 秒（0.779〜1.454） | 中央値 0.831 秒（0.769〜1.256） |
| 同じ会話の続き（12 回ずつ） | 中央値 0.859 秒（0.768〜1.158） | 中央値 0.798 秒（0.769〜0.914） |
| relay を再起動した直後、直近の会話の続き（5 回ずつ） | 中央値 0.817 秒（0.788〜0.857） | 中央値 0.795 秒（0.789〜0.961） |
| 別の会話からの切り替え（6 回ずつ） | 中央値 1.407 秒（1.377〜1.479） | 中央値 1.484 秒（1.403〜1.520） |
| 失敗させた要求（5 回ずつ。要求を送ってから応答が終わるまで） | 中央値 3.216 秒（3.170〜3.239）。新しいセッションで答え直し、返答を返した | 中央値 1.259 秒（1.240〜1.562）。返答を返さずに失敗した |
| 失敗させた要求の次（5 回ずつ。6 秒あけて送った） | 中央値 1.438 秒（0.810〜1.522）。前の内容を覚えていなかった（0/5） | 中央値 0.846 秒（0.806〜1.153）。前の内容を覚えていた（5/5） |

切り替えの中央値の差 0.077 秒は、変更後の幅（0.117 秒）より小さい。失敗させた要求の秒は、差し替えの方式のため、本物の生成（返答は破棄する）の時間を含む。本物の API のエラーでは、CLI のリトライの時間を含む。

| 項目 | 設定 | 理由 |
|---|---|---|
| システムプロンプト | リクエストの system をそのまま使う | Claude Code の既定のプロンプトを使わず、character.md だけにする |
| システムプロンプトの保存 | しない（SDK の SystemPromptCustom の snapshot を False。CLI の --system-prompt-snapshot off） | 既定（on）では、CLI は、セッションの最初の要求で送ったシステムプロンプトを transcript に保存し、resume のあとも保存したものを送る。この場合、character.md を変更しても、変更前に始めた会話では Claude に渡らない。ビルド 497 では、relay が f844af2 より前に始めた会話を resume した。research の指示が Claude に渡らず、調べる前の一言には 3 回とも [anim:research] が無かった（Item 64） |
| ツール | 検索のツール web_search と、Claude Code の WebSearch と WebFetch（RELAY_RESEARCH=free） | 会話の中で Web を調べる（下の「Web を調べる」）。記憶の読み書きのための Read、Write、Edit、Glob、Grep も渡す（下の「記憶」） |
| 設定ファイル | 読まない（setting_sources=[]、空の作業ディレクトリ） | ホストやローカルマシンの CLAUDE.md や設定を読み込まない |
| 思考 | 無効を指定する。Sonnet 5.5 以降では無効にならない（https://code.claude.com/docs/en/model-config ）ので、自発的な発話だけは effort も low にする | 思考すると、最初のトークンが遅れる |
| 会話の保存 | する（CLAUDE_CONFIG_DIR=/data/claude、作業ディレクトリ RELAY_WORKDIR=/data/workdir。ボリューム sessions） | 次の要求で resume する。transcript の名前は作業ディレクトリから決まるので、再起動しても同じ場所にする |
| 発言の展開 | しない（verbatim_prompts） | 利用者の発言の @path がファイル読み込みにならないようにする |

### Web を調べる（Item 63）

relay は、Claude Code に、relay の search.py で実装した検索のツール web_search を渡す（compose.yaml の RELAY_RESEARCH=free）。web_search は、compose のサービス searxng（メタ検索エンジンの SearXNG）を通して Yahoo（search.yahoo.com）で検索し、上位のページの本文を読んで返す。Yahoo が使えないときは、Bing の RSS で検索する。両方とも使えないときだけ、Claude Code の WebSearch で調べる。この方式を採用した理由と実測値は、下の「費用のかからない検索」に書いている。天気や気温を調べるときは、気象庁の観測値と予報も結果に添える。Claude が WebFetch でページを読もうとしたときは、relay が代わりに読んで本文を渡す。RELAY_RESEARCH を websearch にすると、WebSearch と WebFetch だけで調べる。空にすると、Web を調べない。

アプリが調査中かを知れるよう、relay は、Claude Code がツールを使い始めたら、OpenAI の function calling と同じく、`web_research` の tool_calls で応答を終える。Claude Code の返答の generator は、閉じずに残しておく。api（server.py）は、AIAvatarKit の `llm.tool` で `web_research` を登録している。AIAvatarKit は、tool_call のイベントを /chat の SSE でアプリに送り（ChatdollKit の AIAvatarKitService.HandleToolCall で受け取れる）、`web_research` を実行して、結果を足した messages で relay に続きを求める。relay は、最後のメッセージが tool の結果なら、残しておいた返答の続きを流す。tool_call の前の文（「ちょっと調べてみるね」）は、調べ終わるのを待たずにアプリに届く。

AIAvatarKit 0.9.2 は、1 回の tool_calls に対して、tool_call のイベントを 2 回送る。ChatGPTService.get_llm_stream_response が、ツールを実行する前に result の無い ToolCall を返し、実行したあとに result（`{"data": {"status": "researching"}, "is_final": true}`）を付けた ToolCall を返すためである。2 回とも id は同じである。STSPipeline の tool_call_records も、この 2 回を「First yield」「Second yield」として扱う。relay が tool_calls を返すのは 1 回の調査で 1 回である（ログの「research: started」は 1 回）。アプリで調べ始めたことを扱うときは、result の無いイベントを使う。

relay のコンテナは、TZ=Asia/Tokyo で動かす（compose.yaml）。Claude Code は、システムプロンプトを置き換えても、プロセスのローカルの日付だけ（時刻とタイムゾーンは無し）を、今日の日付として Claude に渡す。コンテナの既定の UTC のままでは、日本時間の 0〜9 時に、Claude は前日を今日として扱う。2026-12-18 01:08 JST に、デプロイした relay（main 909b4a2）は、東京の天気を聞かれて「見つかった予報は 18 日、つまり明日の分」と答えた（burrfish が確認した）。01:13 JST に、ローカルで、main のイメージの relay に、書かれている今日の日付を聞くと「2026 年 12 月 17 日。時刻とタイムゾーンは書かれていない」と答えた。TZ=Asia/Tokyo にすると、18 日と答え、東京の天気には「今日の東京は晴れ」と答えた。

調べている途中に、同じ会話で次の要求が来たら、残しておいた返答を閉じる。answer の finally が、割り込まれた返答と同じく、Claude Code を interrupt して残す。

2026-12-17 と 12-18 に、ローカルで、2 つの方式を同じ条件で比べた。api と relay を同じイメージで起動し、雑談 8 個、新しい会話 3 個、調べる質問 5 個（東京の天気、最新の iPhone、2026 年のノーベル物理学賞、日経平均、ELF-MN1）を /chat に送った。比べた方式は、Claude Code の組み込みの WebSearch と WebFetch（websearch）と、PyPI の duckduckgo-mcp-server 0.7.0 を stdio の MCP サーバーとして渡す方式（duckduckgo）である。値は、送信から、voice_text が空でない最初の chunk までの秒（1 文目）と、全体の秒である。3 巡のうち 1 巡は、websearch の途中で Claude の週の上限（429）に達したため、その巡の websearch は 3 件だけが調べた。

| 発言 | main（ツールなし） | websearch | duckduckgo |
|---|---|---|---|
| 雑談、1 文目 | 中央値 1.02 秒（16 回） | 中央値 1.05 秒（24 回） | 中央値 1.06 秒（24 回） |
| 新しい会話、1 文目 | 中央値 0.95 秒（6 回） | 中央値 0.93 秒（9 回） | 中央値 1.11 秒（9 回） |
| 調べる質問、1 文目（「ちょっと調べてみるね」） | — | 中央値 1.00 秒（15 回） | 中央値 0.94 秒（15 回） |
| 調べる質問、全体 | — | 10.3〜25.1 秒（調べた 13 回） | 4.7〜15.6 秒（15 回） |
| 調べた結果を答えた数 | — | 13 回中 13 回 | 15 回中 9 回（6 回は「検索がうまくいかなかった」と答えた。日経平均と ELF-MN1 は 3 巡とも失敗した） |

雑談の 1 文目の差は、Claude の API の揺れの範囲に収まる（対にしていない計測）。調べた結果を答えられなかった回数が理由で、websearch を採る。採らない duckduckgo は、RESEARCH_MODES と requirements.txt から削除した。

#### 地名の無い質問

Claude は、持ち主がどこにいるかを知らない。Claude Code の WebSearch にも、地域を指定するパラメーターが無い（入力は query、allowed_domains、blocked_domains、mode だけ。https://code.claude.com/docs/en/tools-reference ）。そのため、以前の character.md では、Claude は地名の無い天気の質問に、調べずに地名を聞き返した。2026-12-18 に、ローカルで main（c588d6f）の relay に、新しい会話で 4 個（「今日の天気は？」「明日って雨降る？」「今日の最高気温って何度くらい？」「週末の天気どうかな？」）を送ると、4 回とも WebSearch を使わなかった。

character.md に「場所や日時などの条件が質問に無くても、聞き返す前に、まず調べる。場所が分からないときは、日本全体の様子を調べて伝え、そのあとで、どこのことを知りたいかを聞く」を足した（Item 63。設計のレビュー 20261217T225950Z-a01f1db6）。比べた方式と採らなかった理由は、次のとおりである。

| 方式 | 採らなかった理由 |
|---|---|
| character.md に持ち主の地域を書く | 地域はオーナーの個人の情報で、リポジトリに書くことになる。外出先では誤った地域を答える |
| アプリが CoreLocation で端末の位置を取り、Claude に渡す | アプリ、api、relay の 3 か所の変更と、位置情報の許可ダイアログが要る。端末の位置が Anthropic に送られる |

同じ日に、変更後の relay で計測した。値は、relay に直接送り、tool_calls が続く間は AIAvatarKit と同じく tool の結果を足して続きを求めた結果である。

| 質問 | 回数 | WebSearch を使った回数 | 全体 |
|---|---|---|---|
| 地名の無い天気（上の 4 個と「今日って傘いるかな？」。「今日の天気は？」は 2 回） | 6 | 6 | 15.8〜23.0 秒（全体を測れた 5 回） |
| 場所が要る、天気以外の質問（「電車止まってる？」「近くでおすすめのお店ある？」） | 2 | 2 | 8.5、9.8 秒 |
| 指すものが分からない質問（「あれってどうなったんだっけ？」「それっていくらだっけ？」） | 2 | 0（何のことかを聞き返した） | 1.5、1.7 秒 |

天気の 6 回のうち 4 回は、日本全体の様子を答えてから、どこの天気を知りたいかを聞いた。「明日って雨降る？」は、2 回検索しても前の年の記事しか返らず、「明日の天気予報は見つからなかった」と答えて地域を聞いた。1 回目の「今日の天気は？」は、計測のスクリプトが 2 回目の tool_calls の続きを求めておらず、答えの最後まで測れなかった（2 回目の検索は当日の記事を返していた）。答えの中で「前の年の記事ばかりだった」のように述べて検索し直した回数は、6 回のうち 4 回である。Claude Code のターン数は 2〜4 で、フックの拒否（research: denied）は 0 回だった。

調べた 8 回のうち 2 回（「週末の天気どうかな？」と「電車止まってる？」）は、「ちょっと調べてみるね」のような前置きを言わずに、最初の応答を tool_calls で終えた。計測のスクリプトは、最初の要求で受けた content だけを 1 文目として記録するので、この 2 回の 1 文目の秒は計測していない（全体は 23.0 秒と 8.5 秒）。残りの 6 回の 1 文目は 0.79〜1.24 秒だった。アプリ（app/）には、web_research の tool_call を受けて何かを表示する実装が無い（ChatdollKit 本体を除く）。そのため、前置きが無い回は、答えが返るまで、利用者には何も聞こえない。変更前は、地名の無い質問では調べなかった。murex が websearch で計測した生データ（websearch と duckduckgo を比べた計測と、調べる時間の上限を決めた計測）を読むと、調べた 18 回すべてで、1 文目が tool_call より前に届いた（0.70〜1.32 秒）。ただし、その質問は、すべて「調べて」と頼む文だった。地名の無い質問では、前置きを言わない回が 8 回中 2 回出た。character.md は、変更前から「調べる前に「ちょっと調べてみるね」のように一言伝える」と書いており、この変更では文言を変えていない。

429 は、この計測では 0 回だった。ただし、この変更で、地名の無い質問の Claude Code のターン数は、変更前の 1（聞き返すだけ。全体 2.1〜2.8 秒）から、検索を含む 2〜4 に増える。Claude の週の上限は、relay が使う Claude のアカウント全体にかかる。上限に達すると、relay は、「Claude の API のエラーでは、セッションを替えない」の節のとおり、要求を失敗させる。そのため、調べる質問だけでなく、雑談を含むすべての会話が失敗する（websearch と duckduckgo を比べた計測では、3 巡のうち 1 巡で週の上限に達した）。

調べない雑談 8 個の 1 文目は、変更前が中央値 0.83 秒（0.77〜1.09）、変更後が中央値 0.805 秒（0.73〜0.87）で、遅くならなかった。

#### 天気の予報と、前置きの無い調査（Item 63）

上の計測で残った症状は 3 つである。1 つ目は、「明日って雨降る？」で予報を見つけられなかったこと。2 つ目は、検索が前の年の記事を返したこと。3 つ目は、前置きを言わずに調べ始め、答えが届くまで無音が続いたことである。設計のレビュー 20261217T232714Z-ce0d08ec に合格した設計で、次の 2 つを変えた。

| 対象 | 変更 |
|---|---|
| character.md | 天気と気温の予報は、ニュース記事を検索せずに、気象庁の天気概況（`https://www.jma.go.jp/bosai/forecast/data/overview_forecast/<府県のコード>.json`）を WebFetch で読む。6 府県のコードを書き、ほかは area.json の offices を読ませる。気象庁の情報だと 1 回だけ言う。場所が分からない天気の質問では、東京と大阪の天気概況を読む。日付で記事を探すときは曜日を付ける |
| relay.py | 1 回の応答の中で tool_calls の前に流した文から、`[face:…]` と `[anim:…]` のタグと空白を除く。1 文字以上残れば、web_research の arguments を `{"announced": true}`、残らなければ `{"announced": false}` にする。ログに「research: announced True/False」を出す |
| server.py | web_research を AsyncGenerator にする（AIAvatarKit の documents/tools.md の「Tool Call with Streaming Progress」）。announced が false なら、先に「ちょっと調べてみるね。」を yield し、そのあと `({"status": "researching"}, True)` を yield する。aiavatar 0.9.2 の ChatGPTService は、yield した str を LLMResponse の text として流し、ほかの文と同じく音声にする。表情と身振りのタグは付けない（README の「仕様」）。announced の既定値は true である |

気象庁は、天気概況と area.json の JSON の仕様を文書で公開していない。気象庁に全国の天気概況は無い（overview_forecast/010000.json は 404）。

2026-12-18 08:32〜08:45 JST に、ローカルで、変更後の api と relay を同じイメージで起動し、/chat に新しい会話で送って計測した。比べる値は、上の「地名の無い質問」の計測（c4d8ffe と同じ character.md）である。

| 計測 | 結果 |
|---|---|
| 「明日って雨降る？」（08 時台に 2 回） | 2 回とも、東京（130000）と大阪（270000）の天気概況を WebFetch で読み、明日の予報を答え、「気象庁」を 1 回だけ言った。全体 8.0 秒と 7.0 秒。14 時台の計測はしていない |
| 地名の無い天気の質問 6 問（上の計測と同じ） | 6 回とも東京と大阪の天気概況を読んだ。WebSearch を使ったのは「今日の最高気温って何度くらい？」の 1 回だけで、検索し直した回は 0 回（変更前は 6 回中 4 回）。全体 6.3〜14.4 秒（変更前 15.8〜23.0 秒）。research: denied は 0 回で、30 秒を超えた回は 0 回 |
| 「今日の最高気温って何度くらい？」 | 天気概況に気温の数値が無く、WebSearch を 1 回使った。答えに気温の数値は無く、分からなかったことを述べた（14.4 秒） |
| 府県を付けた天気の質問 5 問（札幌、那覇、京都、高知、山形） | 5 回とも、その府県の天気概況を 1 回だけ読んだ。表に無い京都（260000）、高知（390000）、山形（060000）のコードも、Claude は area.json を読まずに書いた。area.json を読んだ回は 0 回で、area.json を読む経路は確認していない |

前置きの計測では、上の 13 回と、そのほかの調べる質問 9 問を合わせた 22 回を数えた。9 問は、「週末の天気どうかな？」と、天気以外の 8 問（「電車止まってる？」「近くでおすすめのお店ある？」、ニュース、日経平均、ノーベル物理学賞、iPhone、ドル円、映画）である。

| 項目 | 回数 |
|---|---|
| Claude が前置きを書かずに調べ始めた（announced が false） | 22 回中 6 回。6 回とも、api が「ちょっと調べてみるね。」を話した（tool_call のイベントの 0.001 秒後に chunk が届いた） |
| api の前置きの chunk に、タグがあった | 6 回中 0 回（text にタグが無く、control_tags は null） |
| Claude と api の両方が前置きを話した | 0 回 |
| api の前置きのあとで、Claude が前置きに似た文（「調べるね」「調べるよ」）を言った | 6 回中 2 回。1 回は答えの中で、もう 1 回は 2 回目の検索の前に Claude が書いた前置き（このときの announced は true） |
| 全体（9 問と、札幌、那覇、京都の 3 問） | 7.3〜21.6 秒。30 秒を超えた回は 0 回 |
| /chat の SSE のイベントの最大の間隔 | 17.3 秒（「最新の iPhone ってどれ？」） |

ChatdollKit の AIAvatarKitService の noDataResponseTimeoutSec（10 秒）は、downloadedBytes が 0 の間だけ判定する（AIAvatarKitService.cs の 219 行）。/chat は start のイベントを 0.007〜0.011 秒で返したので、調べている間にイベントの間隔が 10 秒を超えても、この値では打ち切られない。打ち切るのは、要求全体の responseTimeoutSec（30 秒）だけである。

調べない雑談 8 個の 1 文目は、変更後が中央値 1.078 秒（1.006〜1.265）と 1.120 秒（1.085〜1.693）、c4d8ffe が中央値 1.209 秒（1.011〜1.367）で、遅くならなかった（変更後、c4d8ffe、変更後の順に、同じ 8 個を送った）。

api と relay の片方だけが古い組み合わせも確認した。変更後の api と c4d8ffe の relay では、relay が arguments を `"{}"` で送り、web_research は既定値（announced が true）で動き、前置きを話さずに答えた（2 回）。c4d8ffe の api と変更後の relay では、c4d8ffe の web_research が引数を取らないので、AIAvatarKit が `TypeError: web_research() got an unexpected keyword argument 'announced'` を出し、/chat は error のイベントで終わって答えを失った（2 回中 2 回）。api と relay は同じイメージで、deploy.sh が compose を切り替えるので、この組み合わせは切り替えの間だけ起こりうる。切り替えの間の動作は確認していない。

#### 気温の予報（Item 63）

天気概況（overview_forecast）の text には、気温の数値が無い（2026-12-18 04:38 と 04:41 発表の東京と大阪で、「気温」の語も「〇度」も無かった）。上の変更のあとも、「今日の最高気温って何度くらい？」に、Claude は WebSearch に進み、数値を答えなかった。character.md で、気温は同じ府県のコードの天気予報の JSON（`https://www.jma.go.jp/bosai/forecast/data/forecast/<府県のコード>.json`）を読ませ、今日と明日の気温には最初の要素の temps を使わせる（設計のレビュー 20261217T235946Z-fdbf9669）。2 つ目の要素は週間予報で、最初の要素より発表が古いことがあるので、明後日より先にだけ使わせる。この使い分けを書かない文言では、明日の気温を 4 回とも前日 17 時発表の週間予報の値で答え、最新の予報と 1 度ずれた（設計前の計測）。気象庁は、この JSON の仕様も文書で公開していない。temps の並びは発表の時刻で変わり、その解釈は WebFetch の要約に任せている。

2026-12-18 09:03〜09:20 JST（05 時発表の予報。那覇は 07 時発表）に、ローカルで、変更後の api と relay に新しい会話で送った。正解は、同じ時刻に curl で取得した JSON の値である。

| 質問 | 読んだ URL | 答えた数値 | 全体 |
|---|---|---|---|
| 今日の最高気温って何度くらい？ | 東京と大阪の forecast | 東京 16 度、大阪 15 度（正しい） | 10.0 秒 |
| 明日の最高気温は？ | 東京と大阪の forecast | 14 度、13 度（正しい） | 9.9 秒 |
| 明日の最低気温は？ | 東京と大阪の forecast | 8 度、8 度に加えて最高の 14 度、13 度（正しい） | 12.2 秒 |
| 明日って雨降る？（2 回） | 東京と大阪の overview_forecast | 気温は言わなかった | 8.7 秒、8.7 秒 |
| 札幌って明日寒い？ | 016000 の forecast と overview_forecast | 明日の最低マイナス 5 度、最高マイナス 2 度、今日の最高 5 度（正しい） | 11.6 秒 |
| 那覇の明日の気温は？ | 471000 の forecast | 22 度、25 度（正しい） | 12.0 秒 |
| 明日って寒くなる？ | 東京と大阪の overview_forecast と forecast（WebFetch 4 回） | 正しい | 14.5 秒 |
| 今日の天気は？ | 同じく WebFetch 4 回 | 16 度、15 度（正しい） | 9.8 秒 |

9 回とも「気象庁」を 1 回だけ言った。research: denied は 0 回で、30 秒を超えた回は 0 回。11 時発表と 17 時発表の JSON を正しく読むかは、この計測には含まない。

調べない雑談 8 個の 1 文目は、変更後が中央値 1.155 秒（0.939〜1.599）と 1.122 秒（0.909〜2.141）、6413363 が中央値 1.092 秒（1.013〜1.349）だった（変更後、6413363、変更後の順に送った）。変更後の中央値は 0.03〜0.06 秒大きいが、範囲は重なる。

#### 情報源を指定せずに調べる（Item 63）

オーナーの指示は「まともなエージェントと同等の自律性を持たせろ」「open codeを真似ろ」である。それまでの character.md は、天気と気温の情報源（気象庁の天気概況と予報の JSON）と、曜日を付けて検索することを指定していた。この指定を character.md から外し、検索のツールを、OpenCode の websearch と同じ Exa の MCP サーバーに替えた（設計のレビュー 20261218T005852Z-2302d857）。

OpenCode（https://github.com/sst/opencode 、88158bce）の websearch は、検索の結果ごとに本文と公開日（Published）をモデルに返す（packages/core/src/tool/plugin/websearch.ts）。Exa のプロバイダー（packages/core/src/plugin/websearch/exa.ts）は、https://mcp.exa.ai/mcp の web_search_exa を呼び、API キーが無ければキーを付けずに呼ぶ。Claude Code の WebSearch は、結果のタイトルと URL の一覧だけを Claude に返す（transcript の tool_result で確認した。本文と公開日は無い）。そのため Claude は、日付の分からない記事を選び、前の年の記事を読んでいた。

2026-12-18 09:27〜10:05 JST に、ローカルで、同じ 10 問（天気と気温 3 問、ニュース、ドル円、ノーベル物理学賞、電車、iPhone、日経平均、展覧会）を 3 つの構成に 2 巡ずつ送った。

| 構成 | 核心を答えられなかった回 | 全体 | 二重の前置き |
|---|---|---|---|
| C0: main cc50ba0（情報源を指定、WebSearch） | 20 回中 3 回（日経平均、ニュース、電車） | 中央値 12.2 秒（7.0〜20.3） | 20 回中 3 回 |
| C1: 指定を外しただけ（WebSearch） | 20 回中 2 回（「明日って雨降る？」で、前の年の記事しか出ず見つからなかった。電車） | 中央値 15.5 秒（7.9〜20.2） | 20 回中 2 回 |
| C2: 指定を外し、Exa の web_search_exa と WebFetch | 20 回中 0 回 | 中央値 4.6 秒（3.3〜6.9） | 20 回中 0 回 |

C2 は、20 回とも web_search_exa を 1 回だけ使って答え、WebFetch は使わなかった。research: denied は 0 回だった。Exa の web_fetch_exa も渡した構成（10 回）では、web_fetch_exa を 1 回も使わず、C2 と同じ結果だった。そのため web_fetch_exa は渡さない。今日の最高気温は、C2 の 2 回とも東京を 16〜17 度と答えた（気象庁の 05 時発表は 16 度）。

調べない雑談 8 個の 1 文目は、C0、C2、C0、C2 の順に 1 巡ずつ送り、中央値は C0 が 1.33 秒と 1.20 秒、C2 が 1.25 秒と 1.43 秒だった。差は、巡ごとの揺れの範囲に収まる。

地名の無い天気の質問 6 問（上の「地名の無い質問」と同じ）を、2026-12-18 10:15 JST に、変更後の relay（e3f9eda）に送った。6 回とも web_search_exa を 1 回だけ使い、全体は 4.4〜6.3 秒だった。6 回とも、全国か複数の地域（東京、大阪、関東、北海道、九州など）の様子を答え、そのあとで、どこのことを知りたいかを聞いた。「気象庁」とは 1 回も言わなかった。「今日の最高気温って何度くらい？」では東京を 17 度と答え、気象庁の 05 時発表（16 度）と 1 度ずれた。夕方と夜の時間帯は測っていない。

#### 費用のかからない検索

2026-12-18 から、Exa で検索していた。2026-12-25 に API キーの無料枠（毎月 10 ドル）を使い切り、検索が 402 で失敗して、IMERIS が利用者にチャージを頼んだ。同じ日に、キーなしの Exa と Parallel を順に使う方式に替えたが、キーなしの Exa にも 1 日約 200 回の上限があった。オーナーの指示（「exa使い物にならん。他の方式にしろ」）で、2026-12-26 に、Exa を使わない方式に替えた。

2026-12-26 17:15〜17:42 JST に、ローカルで、同じ 26 問（天気、気温、ニュース、記念日、株価、為替、価格、営業時間、競馬など）を relay に送って比べた。返答が正しいかは、気象庁や国立天文台などで調べた事実と照らして、別の Claude（opus）が判定した。「一部だけ」は、古い情報だと断ったうえで、いまの情報が見つからないと伝えた返答などである。話し始めの中央値は、どの方式も 0.71〜0.78 秒だった。

| 方式 | 問 | 正しい | 一部だけ | 誤り、古い情報 | 答えられない | 話し終わり（中央値） |
|---|---|---|---|---|---|---|
| SearXNG の yahoo で検索し、上位 4 件を 0.4 秒まで読む（採用） | 26 | 26 | 0 | 0 | 0 | 4.4 秒 |
| SearXNG の yahoo で検索し、全件を 1 秒まで読む（4 回） | 104 | 98 | 3 | 2 | 1 | 4.4〜5.1 秒 |
| SearXNG の yahoo の抜粋だけを使う（2 回） | 52 | 49 | 3 | 0 | 0 | 3.9、4.3 秒 |
| SearXNG の google cse で検索し、ページを読む | 13 | 13 | 0 | 0 | 0 | 4.1 秒 |
| Bing の RSS で検索し、ページを読む（2 回） | 52 | 39 | 12 | 0 | 1 | 4.4、4.9 秒 |
| ddgs で検索し、ページを読む | 13 | 13 | 0 | 0 | 0 | 8.3 秒 |
| WebSearch | 26 | 15 | 7 | 2 | 2 | 8.9 秒 |

- Exa は、上限があるので呼ばず、応答の速さ（0.44 秒）だけを再現した。同じ質問で、話し終わりの中央値は 3.5 秒と 3.6 秒だった。採用した方式は、これより約 0.8 秒遅い。前の日に本物の Exa で計測した値は、別の質問で 4.2〜4.7 秒である。
- google cse は、約 35 回検索したところで Google に「通常と異なるトラフィック」として拒否され、3 分空けても続いた。そのため、残りの 13 問は計測していない。
- Yahoo は、約 30 分で約 300 回検索しても、拒否されなかった。SearXNG のタイムアウトが 1 回あった。上限の回数は公表されていない。本番の検索は 1 日 3〜10 回、最大は 12 月 18 日の 66 回である。
- 抜粋だけを使うと、天気や金の価格のように、数値が抜粋に無い質問で細部が欠けた。WebFetch で読み直した回は 10 秒前後かかった。
- Yahoo の検索ページも Bing の RSS も、API として公開されたものではない。相手の変更や拒否で、予告なく止まることがある。

main に入れた実装で、提供元が止まったときの動作を確認した。

| 状態 | 問 | 話し始め | 話し終わり |
|---|---|---|---|
| 通常 | 8 | 0.7 秒 | 中央値 4.2 秒 |
| SearXNG が応答しない（Bing の RSS で調べる） | 8 | 0.7 秒 | 中央値 7.2 秒（最大 20.7 秒） |
| SearXNG と Bing の両方が応答しない（WebSearch で調べる） | 4 | 0.7 秒 | 14.2〜21.2 秒 |

検索の質問の文は、Yahoo と、Yahoo が使えないときは Bing に送られる。読むページのサイトには、質問の文は送られない。ただし、relay は自宅の回線から各サイトのページを直接読むので、サイトのアクセスログには自宅の IP アドレスが残る。ブラウザーは名乗らず、自動の読み取りだと分かる User-Agent を送る（102 サイトを 1 ページずつ読んだ計測で、ブラウザーを名乗って読めた 97 サイトのうち 96 サイトは、名乗らなくても読めた）。

##### 気温に答えられない問題への対応

09c1478 のレビューで、「今日の東京の最高気温」に 3 問とも答えられなかった。2026-12-26 に調べた原因は 3 つである。

| 原因 | 対応 |
|---|---|
| ページから切り出す部分を、質問と同じ文字の数だけで選んでいたので、全国の気温の表から東京の行が落ちた | BM25（rank-bm25）で選び、切り出す長さを 1,200 字から 1,800 字に延ばした。答えの値が残ったページは、93 件中 79 件から 86 件に増えた |
| 0.4 秒で読めるページに、今日の値が無い地点があった（札幌、名古屋、那覇など） | 検索の文に天気の語と地点の名前があれば、気象庁の観測値と予報を結果に添える |
| WebFetch は、ページを別のモデルに要約させるので遅い。使った 19 回の話し終わりは 7.6〜35.9 秒で、アプリが /chat を打ち切る 30 秒を超えることがあった | relay がページを直接読んで、質問に合う部分と、ページの先頭を渡す。PDF も読む |

気象庁の値は、Claude が調べる先を限定するものではなく、検索の結果に 1 件を足すだけである。気象庁は、この JSON の仕様を文書で公開していないので、予告なく変わることがある。読めないときは、検索の結果だけで答える。SearXNG の天気のエンジンが使う Open-Meteo は、8 都市の実測と比べて、最高気温が 2.4 度、最低気温が 4.2 度までずれたので採用しなかった。

同じ日の 18〜19 時台に、ローカルで、保存した検索結果を使って、同じ 53 問を変更の前後で 4 回ずつ、順番を入れ替えて再生した。気象庁の値は、再生のたびに読んだ。

| | 正しい（天気 14 問 × 4） | 正しい（ほか 39 問 × 4） | 話し始め（中央値） | 話し終わり（中央値） | 話し終わり（上位 1 割の境） | 30 秒を超えた回 |
|---|---|---|---|---|---|---|
| 変更前 | 56 回中 46 回 | 156 回中 145 回 | 0.85 秒 | 5.0 秒 | 8.1 秒 | 6 回 |
| 変更後 | 56 回中 56 回 | 156 回中 149 回 | 0.87 秒 | 4.6 秒 | 6.9 秒 | 0 回（最大 9.2 秒） |

変更前の 6 回のうち 2 回は、検索を始める前に止まった回で、検索の方式とは関係が無い。

提供元が応答しない場合を、同じ 8 問で変更の前後に計測した。応答しなかった提供元は、60 秒の間は飛ばす。

| 状態 | | 正しい | 話し終わり（中央値） | 話し終わり（最大） |
|---|---|---|---|---|
| SearXNG が応答しない | 変更前 | 8 問中 5 問 | 6.7 秒 | 12.7 秒 |
| SearXNG が応答しない | 変更後 | 8 問中 7 問 | 6.4 秒 | 9.4 秒 |
| 両方が応答しない | 変更前 | 8 問中 3 問 | 14.9 秒 | 16.8 秒 |
| 両方が応答しない | 変更後 | 8 問中 6 問 | 13.7 秒 | 16.0 秒 |

##### 気象庁の値を添える地点

市町村の名前から予報の区域を引く。市町村の一覧は、気象庁の予報のページが使う JSON（`common/const/area.json`）を読む。

- 気象庁の気温の予報が無い市町村では、同じ予報の区域の地点の気温を、その地点の名前を付けて、天気の予報とは別の 1 件として添える（草津町なら「みなかみ」）。1 件にまとめると、Claude がみなかみの気温を草津の気温として話した。
- 同じ名前の市町村が複数あるとき（府中市、伊達市など）と、「市」「町」「区」を省くと同じになるとき（草津、川崎、中野など）は、都道府県の名前を付けて並べる。検索の文に都道府県の名前があれば、その都道府県の 1 件だけを添える。
- 別の県の市町村の名前と重なる地点（上野、古川、高田、清水など 7 個）は、名前だけでは添えない。
- 町と村は、「町」「村」を付けた名前だけを引く。昭和や平和のように、ふつうの語と同じ名前が多いためである。
- 1 回の検索で 6 地点まで添える。都市ごとに 1 件ずつ選んでから、残りの枠に、同じ名前の別の土地を足す。6 地点の読み取りは 0.6 秒で、検索より先に終わる。
- 川崎市と大和市のように、天気も気温も同じ値になる市町村は、名前を並べて 1 件にする。

2026-12-26 に、市町村の一覧の 1,742 件の名前で引き、別の都道府県の値だけが添えられた件数を数えた。

| 検索の文 | 対応前 | 対応後 |
|---|---|---|
| 草津町 天気 | 0 件 | 0 件 |
| 草津 天気（「市」「町」「村」「区」を省く） | 65 件 | 13 件 |
| 群馬県 草津 天気 | 5 件（ほかに、別の都道府県の値も並ぶものが 60 件） | 0 件 |

残る 13 件は、横浜、福島、神戸のように、気象庁の地点の名前と同じ町村（青森県横浜町など）で、都道府県の名前が無ければ、地点のほうを添える。

草津（群馬県と滋賀県）の雪を尋ねる問いを、代わりの地点の気温の書き方を変えて 6 回ずつ再生した。

| 書き方 | みなかみの気温を草津の気温として話した回 |
|---|---|
| 天気と気温を 1 件にまとめ、値に「（みなかみの値）」を付ける | 6 回中 4 回 |
| 気温の予報を添えない | 6 回中 2 回（観測した気温を話した） |
| 気温を、みなかみの 1 件に分ける（採用） | 6 回中 1 回 |

検索が両方とも応答せず、気象庁の値だけがあるときは、その値で足りなければ WebSearch で調べ直す。ただし、電車や飛行機がいま動いているか、いまの渋滞、いまの停電や断水は、調べ直さずに、確認できないと答える。WebSearch で調べ直しても、いまの状況は 1 回も見つからなかったためである。終電などの時刻、料金、これからの予定、昨日までのできごとは、調べ直す。2026-12-26 に、検索が両方とも応答しない状態で、3 通りを比べた。

| 方法 | 電車と飛行機の 4 問（話し終わり） | 天気と施設の営業を尋ねる 2 問 |
|---|---|---|
| WebSearch で調べ直す（対応前） | 15.8〜16.3 秒 | 2 問とも営業の情報を答えた |
| 調べ直さない | 9.2〜9.6 秒 | 2 問とも営業の情報を答えられなかった |
| いまの状況だけ、調べ直さない（採用） | 9.5〜9.9 秒 | 2 問とも営業の情報を答えた |

調べ直さない対象だけを Claude に伝えると、大みそかの終夜運転や、先週の新幹線が止まった理由も調べ直さず、確認できないと答えた。どちらも、調べ直せば見つかる。調べ直す対象の例も伝えると、時刻、料金、予定、昨日までのできごとを尋ねた 9 問の全部を調べ直し、いまの状況を尋ねた 8 問は、どれも調べ直さずに 8.3〜9.9 秒で答えた。

今日の欠航の数や、けさの遅れの理由のように、今日すでに起きたことは、多くの場合、調べ直さずに確認できないと答える。調べ直す例に加えると 12 問中 10 問を調べ直したが、WebSearch では 45 回とも答えが見つからず、話し終わりの中央値が 4.1 秒から 9.0 秒に延びたので、加えていない。

調べ直しの指示を検索の結果に書くと、Claude が、ページに混ざった不正な指示とみなして、そのことを利用者に話した回があった（16 回中 1 回）。そのため、指示はフックで渡す。

#### 調べる時間の上限

アプリが使う ChatdollKit の AIAvatarKitService は、/chat の要求を全体で 30 秒（responseTimeoutSec の既定値）で打ち切る。調べる質問では、AIAvatarKit が relay に続きを求める間も、アプリへの /chat の SSE は 1 本のままなので、調べる時間はこの 30 秒に含まれる。Claude が検索を続けると、30 秒を超え、返答の後半を失う。

relay は、Claude Code の PreToolUse フック（Agent SDK の HookMatcher）で、要求を受けてから RESEARCH_DEADLINE_SEC（14 秒）を過ぎたツールの使用を拒否する。リマインダー、やること、自分から話すことへの頼みを登録するツールは、調べ物ではないので拒否しない。拒否の理由として「これ以上は調べずに、ここまでに分かったことで答えて」を返すので、Claude は、そこまでの結果で答えの文を書く。この上限が、1 回の返答で検索する回数の上限も兼ねる。max_turns で止めない理由は、上限に達すると Claude Code が答えの文を書かずに終わる（error_max_turns）ためである。

14 秒は、次の計測から決めた。2026-12-18 00:20 JST に、ローカルで、websearch に同じ調べる質問 5 個を 2 巡送り、relay のログに、Claude Code のターン数（ResultMessage.num_turns）を出力した。

| ターン数 | 回数 | 全体 | tool_call から全体の終わりまで |
|---|---|---|---|
| 2（ツール 1 回と答えの文） | 8 | 10.9〜15.4 秒 | 9.7〜14.4 秒 |
| 3 | 1 | 17.7 秒 | 16.6 秒 |
| 4 | 1 | 24.1 秒 | 23.0 秒 |

ツール 1 回と答えの文は、合わせて最大 14.4 秒かかった。上限の直前に使い始めたツールも、14 + 14.4 = 28.4 秒で終わる。30 秒に収まることは保証しない（Claude の API と検索が遅い時間帯には超えうる）。

上限を 0 秒にした relay.py で、調べる質問 2 個を送ったところ、どちらも WebSearch を拒否し（ログ「research: denied WebSearch」）、3.3 秒と 4.2 秒で「調べる時間が足りなくて、わからなかった」と答えた。

context_id の無い要求（relay の起動時の確認 check_claude）では、Claude Code がツールを使っても tool_calls を返さず、text だけを流す。上限を 0 秒にした relay に、metadata の無い要求で調べる質問を送り、tool_calls を含まず finish_reason が stop の応答になることを確認した。

同じ日に、websearch で、調べている途中に話しかける場合を計測した（tool_call から 2 秒後と 6 秒後に、同じ会話で次の発話を送り、16 ms 後に前の /chat を閉じた。各 1 回）。前の要求は止まり、後の要求は、送信から 1.65 秒と 1.13 秒で 1 文目を返した。relay のログには「interrupted and kept the Claude Code」と「a request for the same conversation is still running; interrupts it」が出て、resume は 0 回だった。AIAvatarKit は、1 回の調査で tool_call のイベントを 2 回送った。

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

list_sessions でタグを探す時間は、セッション数に比例した（見つからない context_id を探した、全件を読む場合。122KB の transcript をコピーして数を増やした）。3 件で 0.002 秒、10 件で 0.007 秒、100 件で 0.05 秒、1,000 件で 0.49〜0.50 秒。新しい会話は、全件を探してから予備のプロセスで始めるので、この時間が 1 文目までの秒に足される。2026-12-09〜16 の 7 日間に、アプリが新しい会話を始めたのは 5 回で、どれもアプリを開いたまま 10 分以上話さなかったあとの最初の発話だった（ChatdollKit の contextTimeout 600 秒）。Item 36 の変更のあとは、この場合も、ConversationContextStore が保存した context_id を付けるので、新しい会話にならない。新しい会話になるのは、保存した context_id が無いとき（再インストールしたあとなど）と、api に無い context_id を付けたときである。

既存の会話の履歴（api の SQLite）は、Claude Code のセッションに移せない（Agent SDK に、メッセージの列からセッションを作る関数が無い）。この変更をデプロイしたあと、既存の context_id の最初の要求は新しいセッションで始まり、それより前の履歴は LLM に渡らない。

### 記憶（Item 78）

会話をまたいで覚える方式は、OpenCode の home-memory（sst/opencode の packages/core/src/plugin/home-memory.ts。調べたのは 5ea46b1）を基にする。読み込みだけは、Claude Code の自動メモリー（[公式の説明](https://code.claude.com/docs/en/memory)）と同じく、会話の始めに本文を渡す。api（server.py）は変更しない。会話履歴を relay と api が持つ仕様も変えない。

| 項目 | 設定 |
|---|---|
| 保存場所 | relay のボリューム sessions の /data/files/memory/。Markdown のファイルを、Claude が Read、Write、Edit、Glob、Grep で読み書きする。DB と埋め込みは使わない |
| 読み込み | relay が Claude Code に接続したあとの最初の要求で、記憶の本文をフックで渡す（4,000 文字まで。超えた分は、Claude が必要なときに自分で読む）。OpenCode のように、読むかどうかを Claude に決めさせると、「おすすめの映画ある？」のような発言でも先に検索し、返事が約 3 秒遅れることがある。ディレクトリと使い方は、relay.py の connect() が、システムプロンプトの末尾に、OpenCode の `<available_references>` と同じ形式で足す。`system` 引数の値は変えない（Conversations と Pool が、プロセスを使い回すかの比較に使うため） |
| 許可 | allowed_tools は `Read(//data/files/**)`、`Edit(//data/files/**)`、`Bash(rm /data/files/*)` だけである。Write は Edit の rule に、Glob と Grep は Read の rule に従う。/data/files の外は拒否される |
| 消す | OpenCode と同じく、Claude が Bash の `rm` でファイルごと消し、Edit で 1 つの事実だけを消す。Bash の rule の `*` は空白にも一致し、`rm /data/files/memory/a /data/workdir/b` が通ったので、PreToolUse フック（guard_memory_bash）が、コマンドが `rm` だけで、引数の realpath がすべて /data/files の下のときだけ許可する |
| 調べ物の身振り | 記憶のツールでは `RESEARCHING` を返さない。調べ物の身振りと前置きは、Web を調べるツールだけに出す |
| 整理 | relay の lifespan が、1 時間ごとに run_maintenance() を実行する。/data/memory-state.json の `last` から 1 日以上たっていれば、`last` の日から今日までの、利用者が話した日の会話（user と assistant の text だけ）を Claude に渡し、記憶のファイルを整理させる。初回は `last` を記録するだけである。`last` は、整理が成功したあとに進める。整理の会話は保存しない |

OpenCode の `docs/`、`scripts/`、skills、`memory/projects/` は作らない。relay の Claude Code には Bash と skills が無く、プロジェクトも 1 つしかないためである。会話の圧縮は、Claude Code の `/compact` を使う。

Claude Code の自動圧縮は、文脈が上限に近づいたときに、次の要求に答える前に実行される。2026-12-25 の計測では、圧縮に 29 秒かかり、話し始めが、アプリが要求を打ち切る 30 秒を超えた。また、会話は 1 本がずっと続くので、1 時間以上空いたあとの返答では、文脈の全部をキャッシュに書き直す。そのため relay は、文脈が 4 万トークンを超えたら、要求が 60 秒来ないときに先に圧縮しておく。圧縮している間に要求が来たら、圧縮をやめて答える。この場合の話し始めは 2.1〜3.2 秒だった（3 回）。

ログには、整理の開始（日数と文字数）、結果の subtype、所要時間と、記憶のツールを使い始めた時刻から次の文までの秒数だけを出す。会話の本文と記憶のファイルの内容は、ログにも Sentry にも出さない。

2026-12-19 のローカルでの確認では、「名前は〜」と話した会話で /data/files/memory/ にファイルが書かれ、context_id を付けない次の会話で名前を答えた。記憶を読む回の、ツールを使い始めてから次の文までは 1.6〜2.0 秒だった。状態ファイルの `last` を 2 日前にして relay を再起動すると、整理が 4.9 秒で success になり、`last` が進んだ。

### 日記

キャラが、会話のあった日ごとに、短い日記を 1 件書く。日が変わったあと、relay が、前日の会話だけを Claude に渡して書かせる。api の GET /diary（認証は app_token）が、新しい順の一覧を返し、アプリが「その他」の「日記」に表示する。

| 項目 | 動作 |
|---|---|
| 書く日 | 会話があって、日記がまだ無い日。過去 7 日と、最後に書いた日より後の日が対象である。アプリを開いただけの日と、キャラが話しかけて返事が無かった日は書かない |
| 書く時点 | 日付が変わってから、約 1 時間以内 |
| 内容 | 会話で話したことと、それについてのキャラの感想だけを書く。会話に無い出来事、会話より強めた程度、回数、キャラが話す以外にした動作は書かせない |
| 照合 | 書いた日記を、別の呼び出しの Claude が会話と照らす。合わない箇所があれば直させ、直らなければその日の日記は出さず、翌日にもう一度書く。試すのは 1 日に 1 回までである |
| 訂正と削除 | 日記の誤りを会話で伝えると、キャラが日記を直す。消すように頼むと消し、同じ日の日記を書き直さない |
| モデル | opus。合成した会話で比べたところ、sonnet は 21 件中 2 件で、発言した人か出来事の順序を取り違えた。opus は 20 件中 0 件だった |

ログには、日付、文字数、所要時間だけを出す。会話と日記の本文は、ログにも Sentry にも出さない。

### リマインダーとタイマー（Item 85）

登録、一覧、取り消しは、relay の Claude のツール reminder_add、reminder_list、reminder_cancel（Claude Agent SDK の `create_sdk_mcp_server` と `@tool`）で行う。時刻の計算は Claude にさせず、ツールが relay の時計（TZ=Asia/Tokyo）で行う。繰り返しは、RFC 5545 の RRULE のうち、FREQ=DAILY と FREQ=WEEKLY に、BYDAY、BYHOUR、BYMINUTE を付けたものに限り、次の時刻を python-dateutil の `rrule` で計算する。BYHOUR だけで BYMINUTE が無ければ、0 分（at の時が BYHOUR に含まれれば、at の分）を足す。ChatGPT Tasks の daily と weekly に倣う。

| 項目 | 設定 |
|---|---|
| 保存場所 | relay のボリューム sessions の /data/reminders.json。一時ファイルに書いて置き換える |
| 件数 | 有効な登録は 10 件まで。ChatGPT Tasks は有効なタスクを 3〜15 件に限り、iOS は保留できるローカル通知を 64 件に限るので、収まる件数にした |
| ツール | どのモード（RELAY_RESEARCH）でも渡す。調べ物の身振りと前置きは、記憶のツールと同じく出さない |
| relay のエンドポイント | GET /reminders（有効な登録の一覧）、GET /reminders/{id}（話し終えた 1 回きりの登録も、24 時間は返す）、POST /reminders/{id}/fired（話した回を保存し、1 回きりなら一覧から外し、繰り返しなら次の回へ進める。同じ回が 2 回来ても何もしない）、POST /reminders/{id}/untold（声が鳴らなかった回を、まだ話していない回に戻す。登録が無ければ 404）。api だけが呼ぶ |
| api のエンドポイント | GET /reminders と POST /reminders/{id}/untold。relay の同じパスに中継する。認証は app_token（Bearer） |
| 合図 | `$reminder id=<ID> due=<予定の時刻の epoch 秒> late=<遅れた秒>`。人の状態は `$proactive` と同じ present と absent で付き、人がいないときは away=1 が付く。人が戻ったときの再通知は repeat=1 で、保存しない。server.py の replace_proactive_signal が、reminder.md の本文に置き換え、relay の fired を呼んでから LLM に渡す |
| 予定を過ぎた登録 | reminder_list は、予定を過ぎてまだ話していない登録に、予定を過ぎたことと、まだ知らせていないことを添えて返す。添えないと、Claude は過ぎた時刻を、これからの予定として答える |
| 取り消し済みの合図 | AIAvatarKit の on_before_llm には要求を取り消す手段が無い。アプリが送る直前に一覧を取得し直して送らない。確認の直後に取り消された場合だけ、api が「取り消されている」と LLM に伝える |

ログには、ID、next_at、rrule だけを出す。リマインダーの内容は、ログにも Sentry にも出さない。

### 自分から話すことへの頼み

「そっとしておいて」「話しかける回数を減らして」「豆知識はいらない」のような頼みは、relay の Claude のツール self_talk_set で登録する。api は、自発的な発話の合図のたびに登録を読み、話すかどうかと、選ぶ話題を決める。

| 頼み | 動作 |
|---|---|
| 静かにする | 決めた時刻まで話さない。時刻を決めていなければ翌朝 5 時まで、「ちょっと」なら 1 時間、話さない。「8 時まで」のように、午前か午後かを言われなければ、次に来る 8 時までとする。ただし、夜に「明日は撮影だから、3 時から 6 時まで」のように、別の日の話と 1〜5 時からの範囲を言われたら、用事の間（翌日の 15〜18 時）か、夜更かしや睡眠の間（3〜6 時）かを、Claude が頼みの理由から選ぶ。用事の日は、「3 日後」「あす」「大晦日」「元日」のような言い方でも計算する。静かにしていることへのお礼や感想、ほかの人に言われた話、前の頼みの確認、話してよい時間の話とみなした発言では、1 回目の登録を保留して Claude に聞き返し、Claude がもう一度使えば登録する。「昨日は 3 時まで静かにしててくれてありがとう。明日もよろしく」のように、前と同じ時刻を頼まれたら、3 日前までに終わった期間から計算し、無ければ Claude が時刻を聞く。「明日は寝かしつけのあと会議だから」や「明日会議だからおやすみ」のように、どちらの間かが決まる頼みは、relay が計算した期間を登録してから、Claude に返事をさせる。静かにする間に「10 時まで話しかけていいよ」と言われたら、その時刻まで中断し、そのあと元の登録に戻る。毎日の時間帯も登録できる |
| 回数を減らす | 前に自分から話してから、登録した時間が過ぎるまで話さない。「減らして」は 1 時間、「たまに」は 3 時間とする |
| 話の種類を断る、減らす | 断った種類の話題は、取り消すまで選ばない。減らす種類は、豆知識とニュースを 3 時間に 1 回、天気と予定を 1 日に 1 回までにする |
| アプリを開いたときのあいさつを断る | アプリを開いても話さない。断られていなければ、静かにする間も、開いた直後だけは短くあいさつする |

頼みは重ねられる。一度きりの期間と毎日の時間帯は別に保存し、あとの頼みで、ほかの頼みを消さない。毎日の時間帯の間に「いまは話していい」と頼まれたら、その回だけ話し、次の回から戻す。曜日ごとの繰り返しは登録できないので、Claude がそう答える。「月曜の 9 時から 11 時まで」のように、1 回だけの頼みは登録する。

「1 時間」と「3 時間」は、頻度を段階で選べる Nomi の、よく話すほうの 2 段階（約 1 時間と約 3 時間）に合わせた（[Proactive AI Companions: Nomi, Replika, Kindroid Compared](https://weavai.app/blog/en/2026/08/13/proactive-ai-companions-nomi-replika-kindroid-compared/)）。

リマインダー、ポモドーロ、触れたときの発話には影響しない。登録は、relay のボリューム sessions の /data/wishes.json に保存する。記憶の整理は、これらの頼みを記憶に残さない。期限と取り消しが、記憶には反映されないためである。

アプリは、合図を送る前に、api の GET /proactive?user_id=<ID>（認証は app_token）で、話してよいかを確かめる。合図を送ると、返事が無言でも、アバターが行動をやめて立つためである。それでも届いた、話さない合図には、relay が Claude を呼ばずに、表情のタグだけを返す。

ログには、変えた項目の名前だけを出す。頼みの内容は、ログにも Sentry にも出さない。

### やることリストと集中した時間

項目の追加、一覧、開始、完了、削除は、relay の Claude のツール todo_add、todo_list、todo_start、todo_done、todo_remove で行う。集中した時間は、アプリが送る。

| 項目 | 設定 |
|---|---|
| 保存場所 | relay のボリューム sessions の /data/work.json。一時ファイルに書いて置き換える |
| 件数 | 終えていない項目は 30 件まで |
| エンドポイント | GET /work（終えていない項目、取り組んでいる項目、日ごとの集計）、POST /work/todos/{id}/done、POST /work/todos/{id}/reopen（終えた項目を一覧に戻す）、DELETE /work/todos/{id}、POST /work/current（取り組む項目を決める）、POST /work/focus（集中した時間を保存する。アプリは集中の途中でも 1 分ごとに送り、始めた時刻が同じ記録は、届いた値に書き換える）。api が relay に中継する。認証は app_token（Bearer） |
| 合図 | ポモドーロの合図に、取り組む項目の `todo=<ID>`（決めていなければ 0）が付く。レベルが上がったときは、休憩の合図に `level=<レベル> unlock=<増えた物の名前>` が付く。集中を途中で止めてレベルが上がったときは、`$pomodoro_stop` に同じ値を付けて送る。長い休憩で終わるポモドーロでは、長い休憩の合図に `ends=1` が付く。アプリの一覧で項目を終えたときは `$todo_done id=<ID>` を送る。server.py が、ID から項目の内容を調べて、合図の本文に入れる |

項目を決めずにポモドーロを始めたときの発話だけは、何をするかを尋ねる。ほかの合図の発話は、問いかけない。

ログには、ID と秒数だけを出す。項目の内容は、ログにも Sentry にも出さない。

## 設定とシークレット

| 名前 | 使う所 | 値の置き場 |
|---|---|---|
| ANIWAFFLE_API_KEY | api（音声合成と起動時の確認） | 1Password の SrdCompanion / Aniwaffle / api_key |
| CLAUDE_CODE_OAUTH_TOKEN | relay（Claude Code） | 1Password の SrdCompanion / Claude Code |
| APP_TOKEN | api（アプリとの Bearer）、アプリ | 1Password の SrdCompanion / Backend app token / password |
| LLM_MODEL | api が relay に指定するモデル。sonnet | compose.yaml |
| RELAY_CHECK_MODEL | relay の起動時の確認に使うモデル。haiku | compose.yaml |
| DIARY_MODEL | relay が日記を書くときに使うモデル。opus | compose.yaml |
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

Sentry の Python SDK（sentry-sdk 3.1.0）は、既定では、要求の本文、要求元の IP、例外が発生した箇所のローカル変数、LLM の入出力まで送信する。どれも会話の内容か個人情報に当たるため、sentry_setup.py の data_collection で送信しないようにしている。ヘッダーは、名前に auth や token を含むもの（Authorization など）を、SDK が `[Filtered]` に置き換える。アクセスログ（uvicorn.access）の行には要求元の IP が含まれるため、Sentry のログにも、イベントのブレッドクラム（breadcrumb）にも含めない。外向きの HTTP の要求も、URL に検索の質問の文が入るため、ブレッドクラムに含めない。AIAvatarKit は、会話の文を INFO のログに出力する。ただし、そのロガーはルートロガーの WARNING に従うため、INFO は出力されず、Sentry にも送信されない。ルートロガーのレベルを INFO に変更すると、会話が Sentry に送信される。例外が 1 つある。aiavatar 0.9.2 の LLMService.remove_control_tags（sts/llm/base.py）は、返答の文に `<face`、`<animation`、`<language` などで始まり `>` で閉じない部分があると、その部分を WARNING で出力する（「Incomplete control tag omitted from voice text」）。この行は docker のログと Sentry のログに出る。character.md が指示するタグは `[face:名前]` の書式なので、この行が出るのは、Claude が `<face` などの書式で書いた場合だけである。

sentry_setup.py は、sentry_sdk.init に keep_alive=True を渡している（Item 40）。SDK は、Sentry への HTTPS 接続を再利用する。既定のままでは、無通信が 360 秒以上続いた接続を再利用した送信が、応答の無いまま 30 秒（HttpTransport.TIMEOUT）でタイムアウトした。SDK はこの envelope を network_error として破棄する（Sentry の stats_v2 で、client_discard の reason が network_error になる）。2026-12-17 に backend-api-1 の中で ingest への接続を実験した。keep_alive なしでは 300 秒までの無通信は成功し、360 秒以上は失敗した。keep_alive ありでは 420 秒と 620 秒も成功した。keep_alive=True にすると、SDK は KEEP_ALIVE_SOCKET_OPTIONS の値（TCP_KEEPIDLE 45 秒、TCP_KEEPINTVL 10 秒、TCP_KEEPCNT 6）をソケットに設定し、無通信の間も 45 秒ごとに TCP keepalive のプローブを送る。値は SDK の既定のまま使い、socket_options で指定しない。効くのは api と relay から Sentry への接続だけで、relay、Aniwaffle、Claude への接続は変わらない。

アプリが送る sentry-trace と baggage のヘッダーは、SDK の FastAPI 連携が受け取り、api のイベントとログに同じ trace_id を付ける。api は、relay を呼び出すときにこのヘッダーを付け直すため、relay のイベントとログも同じ trace_id になる。トレース用のヘッダーを付けるのは、relay への呼び出しだけで、Aniwaffle への呼び出しには付けない。アプリのログとは、trace_id で照合する（`mise exec npm:sentry -- sentry log list tmp-on/<trace_id>`）。

2026-12-13 に、2 通りの方法で確認した。

ローカルでは、Sentry のエンドポイントのスタブを起動し、次のことを確認した。アプリ役が送った trace_id が、relay の例外のイベントと、api のエラーのログに付く。受信したイベントに、APP_TOKEN、会話の文、要求元の IP が含まれていない。

実際の Sentry では、自宅のホストが起動時に出力したログが保存された。また、ローカルから同じ設定の SDK で送信した例外とエラーのログ（環境 dev-check）が、引き継いだ trace_id のまま保存された。

通常の /chat は、エラーが無ければ Sentry に何も残さない。/synthesize は、合成の費用の 1 行（`Aniwaffle cost`）だけを残す（アクセスログは送信せず、AIAvatarKit の INFO は出力されない）。スパンは、アプリがそのトレースをサンプリングすると決定していれば、SDK が送信する。しかし、実際の Sentry では、ホストの分もローカルの分も、3 分待ってもトレースの一覧に表示されなかった。SDK 3.x はスパンを span という新しい形式で送信しており、このプロジェクトではそれがインジェストされていないと見ている（推測）。そのため、アプリのトレースを表示する図には、バックエンドのスパンは表示されない。

## 実測（2026-12-13）

音声会話の体感速度を左右する 2 つの時間を、ローカルマシンの docker と、自宅のバックエンド用ホストに LAN 経由で接続した場合の両方で測定した。「最初の文」は、アプリが /chat を送信してから、1 文目の SSE を受信するまでの時間である。「合成」は、1 文目を /synthesize に送信してから、WAV を受信し終えるまでの時間である。どちらの環境でも、自宅の回線から Claude と Aniwaffle を呼び出すため、回線の条件は同じである。

| 測定項目 | ローカルマシンの docker | 自宅のホスト（LAN 越し） | 内訳と理由 |
|---|---|---|---|
| 最初の文を受信するまで | 14 回で 0.77〜3.14 秒、中央値 1.25 秒 | 11 回で 1.09〜3.95 秒、中央値 1.51 秒 | relay 単体で最初のトークンまでが 0.78〜1.28 秒（ローカルで 4 回）かかり、大半をこれが占める。残りは、1 文目が「。」で終わるまでの生成時間である。どちらの環境でも 1 回だけ 3 秒を超えたが、原因は特定していない |
| 1 文の音声合成 | 13 回で 0.64〜1.62 秒、中央値 0.82 秒 | 11 回で 0.61〜1.35 秒、中央値 0.77 秒 | 文の長さにほぼ比例する。1.4 秒の音声で 0.89 秒、6.4 秒の音声で 1.58 秒 |
| Aniwaffle の地域とモデル | 日本リージョン（jp.aniwaffle.com）の Waffle Mono | 同じ | 同じ文で、米国は 1.11 秒、日本は 0.80〜1.60 秒。Flash は日本で 1.37〜1.53 秒で、Mono より速くはなかった |

### Aniwaffle の呼び方の比較

Aniwaffle には、全文を送信して音声を一括で受信するエンドポイントが 2 つある（OpenAI 互換の `/v1/audio/speech` と、独自の `/v1/tts`）。このほかに、文を送信しながら音声のチャンクを順に受信する、WebSocket のエンドポイント `/v1/tts/stream` がある。`/v1/tts` は、`"realtime": true` を指定すると、処理の優先度を上げられる（料金は、測定した 2026-12-13 の時点では 1.2 倍。2027-01-01 に読んだ Aniwaffle の文書では、通常の生成と同じ。下の「realtime の料金と採否」）。WebSocket は、測定した時点の Aniwaffle の文書では、常に realtime として扱われた（2027-01-01 の文書では、start の realtime で指定し、既定値は false である）。測定した時点で使っていた OpenAI 互換のエンドポイントを含む 4 通りを、api と同じイメージの中から呼び出して比較した。条件は、日本リージョン、Nagi、Waffle Mono、48 kHz の 16 bit モノラルにそろえた。

一括の 3 通りは、AIAvatarKit の音声合成クラスから呼び出した。`/v1/audio/speech` は、当時の api と同じ OpenAISpeechSynthesizer で呼び出した。独自の `/v1/tts` は、`create_instant_synthesizer` でラップし、返ってくる PCM に `AudioConverter.pcm_to_wave` で WAV ヘッダーを付けた。3 通りとも、同じサイズの WAV が返った。接続を確立する最初の 1 回は結果から除外し、10 回とも、毎回順番を入れ替えて交互に呼び出した。WebSocket は、Python の websockets で直接接続し、毎回新しい接続で start、text、stop を送信した。WebSocket の「再生を始められるまで」は、start を送信してから、最初のチャンクを受信するまでの時間である。接続にかかる時間（下の表では、別の行に示す）は、あらかじめ接続しておけば、応答時間から除外できる。

| 文 | 呼び方 | 再生を始められるまで（10 回） | 全部を受信するまで（中央値） |
|---|---|---|---|
| 短い文（音声 3.2 秒） | OpenAI 互換（測定した時点の方式） | 中央値 0.62 秒、0.57〜0.91 秒 | 0.62 秒 |
| 短い文 | /v1/tts、realtime なし | 中央値 0.76 秒、0.61〜1.21 秒 | 0.76 秒 |
| 短い文 | /v1/tts、realtime あり | 中央値 0.63 秒、0.58〜0.91 秒 | 0.63 秒 |
| 短い文 | WebSocket | 中央値 0.47 秒、0.42〜0.48 秒 | 2.24 秒 |
| 短い文 | WebSocket、接続から数えた場合 | 中央値 0.59 秒、0.55〜5.56 秒 | — |
| 長い文（音声 14.8 秒） | OpenAI 互換（測定した時点の方式） | 中央値 1.59 秒、1.13〜2.06 秒 | 1.59 秒 |
| 長い文 | /v1/tts、realtime なし | 中央値 1.49 秒、1.13〜2.04 秒 | 1.49 秒 |
| 長い文 | /v1/tts、realtime あり | 中央値 1.45 秒、1.08〜2.10 秒 | 1.45 秒 |
| 長い文 | WebSocket | 中央値 0.55 秒、0.52〜0.64 秒 | 12.99 秒 |
| 長い文 | WebSocket、接続から数えた場合 | 中央値 0.69 秒、0.61〜0.75 秒 | — |

一括の 3 通りの差は、ばらつきの範囲に収まり、realtime を指定しても速くならなかった。同じ回どうしで比較しても、realtime ありと OpenAI 互換との差の中央値は、短い文で 0.00 秒、長い文で −0.08 秒だった（realtime ありが速かったのは、10 回中 4 回と 6 回）。Aniwaffle が応答を返し始めるまでの時間は、3 通りでほぼ同じで、短い文で 0.52〜0.62 秒、長い文で 0.98〜1.12 秒だった。残りは WAV の本体を受信する時間で、長い文では 0.4〜0.6 秒かかり、ばらつきの大半をこれが占める。realtime は、混雑時に処理の優先度を上げる機能である。測定した時間帯は Aniwaffle が混雑しておらず、そのために差が出なかったと見ている（推測）。

WebSocket では、最初のチャンクを、文の長さによらず 0.4〜0.6 秒で受信でき、ばらつきも小さい。その代わり、全体を受信し終えるまでには、音声の長さに近い時間がかかる。チャンクは、音声の 1.44 倍（短い文）、1.14 倍（長い文）の速度で受信できるため、平均では再生に追い越されない。ただし、チャンクごとの間隔は測定しておらず、途中で音声が途切れないかは確認していない。接続は、22 回中 20 回が 0.08〜0.17 秒で、0.50 秒と 5.09 秒が 1 回ずつあった。接続したまま 5 秒、30 秒待ってから start を送信しても成功したため、次の文のために、あらかじめ接続しておける。ただし、1 つの接続で処理できる要求は 1 回だけで、finish のあとはサーバーが接続を閉じる。

会話の 1 文目は、ここまでの /chat の実測では、音声にして 1.3〜6.7 秒の長さだった。測定した時点の方式（OpenAI 互換）との差は、短い文（音声 3.2 秒）で 0.15 秒、長い文（音声 14.8 秒）で 1.04 秒である（どちらも中央値どうしの差で、あらかじめ接続しておいた場合）。通常の 1 文目では、0.2〜0.5 秒ほど短縮されると見ている（中間の長さは測定しておらず、推測である）。

#### realtime の料金と採否

2027-01-01 に、Aniwaffle の文書で次のことを確認した。

| 項目 | Aniwaffle の文書の記載 |
|---|---|
| 料金 | 「リアルタイム生成の料金は通常の生成と同じです」（[API リファレンス](https://aniwaffle.com/docs/ja/api-reference#billing)）。WebSocket も同じ |
| 優先処理 | realtime の要求は、追加料金なしで先に処理される。混雑時は、同じ種類の要求の中で、プランの Pro、Creator、Starter、Free の順に優先される（[モデル](https://aniwaffle.com/docs/ja/models)） |
| 優先度と料金 | 「Request realtime priority on any Waffle model at the standard rate.」（[openapi.json](https://aniwaffle.com/openapi.json) の realtime の説明） |
| 指定できるエンドポイント | `/v1/tts`、`/v1/tts/jobs`、WebSocket の start。OpenAI 互換の `/v1/audio/speech` の要求には、realtime の項目が無い |

料金が同じになったので、2027-01-02 に、オーナーの指示で realtime を使うことにした。OpenAI 互換の `/v1/audio/speech` では realtime を指定できないため、エンドポイントを `/v1/tts` に替えた。

切り替える前に、2 つの呼び方を本物の Aniwaffle で交互に測定した（2027-01-02 00:50〜00:51、8 組。Nagi、Waffle Mono、48 kHz）。速さに、はっきりした差は無かった。応答のヘッダー X-Cost-Usd の費用と、音声の長さは同じだった。

| 文 | 呼び方 | 最初のデータまで（中央値、最大） | 全部を受信するまで（中央値、最大） | 費用 |
|---|---|---|---|---|
| 短い文（音声 4.16 秒） | OpenAI 互換 | 0.613 秒、0.646 秒 | 0.716 秒、0.813 秒 | $0.000462 |
| 短い文 | /v1/tts、realtime あり | 0.617 秒、0.793 秒 | 0.703 秒、1.015 秒 | $0.000462 |
| 長めの文（音声 6.96 秒） | OpenAI 互換 | 0.917 秒、1.345 秒 | 1.463 秒、2.185 秒 | $0.000773 |
| 長めの文 | /v1/tts、realtime あり | 0.847 秒、0.872 秒 | 1.045 秒、1.693 秒 | $0.000773 |

同じ組どうしの差（全部を受信するまで、realtime から OpenAI 互換を引いた値）の中央値は、短い文で +0.013 秒、長めの文で −0.123 秒だった。8 組では、長めの文が速くなったとは断定できない。Aniwaffle が混雑している時間帯の効果は、測定していない。

#### Mono と Flash の使い分け

2027-01-02 に、オーナーが選択肢「感情タグの文だけMono」を選んだ（プロジェクト ELF にあるスレッド「FlashとMonoの使い分けを設計」）。感情タグを付ける文は Mono、タグなしの文は Flash で合成する。それまでは、すべての文を Mono で合成していた。

選ぶ前に、会話の 4 場面、16 文を、本番と同じ呼び方（`/v1/tts`、realtime、48 kHz、Nagi、感情タグ）で、Mono と Flash の両方で 1 回ずつ合成した。クレジットの単価は、Aniwaffle の料金のページ（2027-01-02）で、Mono が 1 分 1,000 クレジット、Flash が 1 分 500 クレジットである。

| 項目 | Mono | Flash | 分かったこと |
|---|---|---|---|
| 全部を受信するまで（16 文の中央値） | 0.73 秒 | 0.71 秒 | 差は無い。どちらも、16 回中 2 回が 1.4 秒を超えた |
| 課金の対象になった音声の長さ（16 文の合計） | 51.88 秒 | 56.84 秒 | Flash が 9.6% 長い |
| 前後の無音を除いた長さ（合計） | 43.62 秒 | 43.42 秒 | 話す速さは同じである |
| 文末の無音（平均） | 0.50 秒 | 0.79 秒 | Flash の音声が長い理由は、文末の無音である |
| F0 の中央値（タグなしの 8 文で平均） | 26.2 半音 | 25.2 半音 | Flash が約 1 半音低い（基準 55 Hz）。happy のタグによる上昇は、Mono が約 4.5 半音、Flash が約 3.6 半音だった |
| 有声区間の RMS（Mono との差を 16 文で平均） | — | +0.8 dB | Flash が少し大きい。Mono どうしでも、文によって最大 2.2 dB の差がある |
| 同じ文字数の文のクレジット | 1 | 0.55 | 単価が半分で、課金の対象になる音声が 9.6% 長い |

アプリが /synthesize に送信する単位は、文ではない。ChatdollKit の LLMContentProcessor は、返答を「。」「！」「？」のほかに「、」でも区切る（OptionalSplitChars。MaxLengthBeforeOptionalSplit が既定値の 0 なので、長さによらず区切る）。ModelController.ToAnimatedVoiceRequest は、区切りごとに新しい TTSConfiguration を生成するので、[face:名前] は後続の区切りに引き継がれない。「[face:Joy]おかえり、今日もおつかれさま。」では、「おかえり、」だけに happy のタグが付く。

2027-01-02 01:28 JST に反映した最初の実装（PR 205）は、styled_text だけでモデルを選んだ。そのため、Mono になるのは [face:名前] が入っている区切りだけで、文の途中の読点でモデルが替わった。オーナーが選んだのは「感情タグのある文は Mono」なので、同じ日に、文の終わりまで Mono にする sentence_styled_text を追加した。

本番の返答（2026-12-13〜2027-01-02、775 件、約 5 万 3 千文字）を、いまの対応表で分けた。[face:名前] が入っていて感情タグが付く文は、2,445 文のうち 578 文で、文字数では 22%（52,894 文字のうち 11,713 文字）だった。区切りの単位では、感情タグが付く区切りは、4,696 個のうち 614 個で、文字数では 8.5%（52,911 文字のうち 4,485 文字）だった。自発的な発話（request_text が `$` で始まる）は 38%、返答で最初の区切りは 10% だった。比べた使い分けと、その期間の文字数から換算した月のクレジットを示す。すべて Mono の約 29 万は、文の単位で合成した計測値（1 文字 0.227 秒）から換算した値で、読点で区切った場合の文末の無音は含んでいない。

2027-01-02 の朝までは、この節に「感情タグを付ける文が 45%」「採用した使い分けで月に約 22 万クレジット」と書いていた。Claude が、アプリの区切り方を確認せずに、表情が次の [face:名前] まで文をまたいで続くと仮定して集計した値で、誤りである。

| 使い分け | 月のクレジット | モデルが替わる箇所 | 採否 |
|---|---|---|---|
| すべて Mono | 約 29 万 | 無い | 変更前。Starter（月 36 万クレジット）の上限に近い |
| 感情タグのある文は Mono、ほかは Flash | 約 19 万 | 感情タグのある文の前後。[face:名前] が文の途中にあれば、その区切りの前 | 採用。文字数の 22% を Mono として換算した。[face:名前] より前の区切りは Flash なので、実際はこれより少ない |
| 感情タグを付ける区切りだけ Mono、ほかは Flash | 約 17 万 | [face:名前] が入っている区切りの前後。文の途中の読点でも替わる | PR 205 の実装。オーナーが選んだ使い分けと違うので、置き換えた |
| 自発的な発話は Flash、会話の返答は Mono | 約 24 万 | 返答の途中では替わらない | 次点。/synthesize は場面を知らないので、アプリが style_info で場面を送る変更が要る |
| 返答で最初の区切りは Mono、後続は Flash | 約 17 万 | 毎回、最初の区切りの直後 | 不採用。合成の速さに差が無く、最初の区切りだけを Mono にする理由が無い |
| すべて Flash | 約 16 万 | 無い | 不採用。文の間が約 0.3 秒ずつ長くなる |

声がつながって聞こえるかは、数値（F0、RMS）でしか確認していない。Claude は音声を聴いていない。切り替え方ごとにつなげた音声は、Artifact「凪の声 MonoとFlashの使い分けの聴き比べ」にして、同じスレッドに添付した。この音声は、文の単位でモデルを切り替えたもので、読点でも切り替わる本番の動作を再現していない。オーナーは、この音声と「感情タグを付ける文が 45%」の説明をもとに選んだ。誤りは、2027-01-02 の朝に同じスレッドでオーナーに報告した。計測は 1 文につき 1 回ずつで、Aniwaffle が混雑している時間帯の速さは測定していない。

計測した声は Nagi だけである。ほかの声は、Flash が要求を受け付けることだけを確認した。2027-01-02 に、server.py の VOICE_IDS の 11 人それぞれで、タグなしの短い文を本物の Aniwaffle の Flash（`/v1/tts`、realtime、48 kHz）に 1 回ずつ送信し、11 回とも 200 と音声が返った。Nagi 以外の声で、Mono と Flash の声がつながって聞こえるかは確認していない。

PR 205 を本番に反映したあとのログ（2027-01-02 01:28〜10:01 JST、/synthesize が 373 回。[face:名前] が入っている区切りだけが Mono になる実装）では、Mono が 27 回（7.2%）、Flash が 346 回で、タグとモデルの組み合わせが違う行と、合成の例外は 0 件だった。05:29 JST 以降の 181 回で、`Aniwaffle input` の行から `Aniwaffle cost` の行までの時間は、Flash が中央値 0.84 秒（167 回）、Mono が中央値 1.26 秒（9 回）だった。Mono は回数が少なく、速さの差は判断できない。

## ローカルで確認する手順

### プッシュの前に必ず実行する確認

バックエンドを変更したら、プッシュの前に [backend/check.sh](../backend/check.sh) を実行する。本番と同じ compose.yaml と Dockerfile を使い、次を確認する。1 つでも失敗するか、例外がログに出れば、失敗で終わる。約 1 分 40 秒かかる。

- [backend/check_image.sh](../backend/check_image.sh) の確認（次の節）
- 会話と自発的な発話の返答が、アプリが打ち切る 30 秒以内に終わること。relay を再起動したあとも含む
- 検索の結果が返ること、リマインダーとやることが登録されること
- relay から Claude への接続が途中で通らなくなっても、2 本目を送り、30 秒以内に返答すること

```sh
backend/check.sh
```

Claude と Yahoo に本物の要求を送るので、CI では実行しない。シークレットは、スクリプトが 1Password から取得し、終わると消す。compose.yaml の 3 つのモデル名（会話、起動時の確認、日記）が、本物の Claude の API で使えることも確認する。

### デプロイの前に必ず実行される確認

check.sh の実行を忘れても、動かないイメージがデプロイされないように、backend-image のワークフローが backend/check_image.sh を実行する。失敗すると、自宅のホストが読む `tree-` のタグが付かないので、ホストは前のバージョンのまま動き続ける。

外部と通信できないネットワークで起動し、次を確認する。Claude の API、SearXNG、Aniwaffle は、決まった応答を返すスタブで代え、Claude Code は本物を使う。シークレットは使わない。

- アプリと同じ /chat に、会話、割り込んだあとの会話、アプリが送る 12 種類の合図を送り、返答が最後まで届くこと。合成の記憶を 1 件置き、記憶が Claude に届いたことも見る
- リマインダー、やること、自分から話すことへの頼みを、会話から登録できること。アプリが使う /reminders、/proactive、/work、/diary、/synthesize が応答すること。音声合成の費用が、ログに出ること
- 会話の圧縮、日記、記憶の整理が終わること
- 会話の途中で、Claude の API が次の状態になっても、同じ会話で返答すること
  - 1 本目と、前から開いている接続の要求に、応答しない。新しい接続で 2 本目を送らなければ、返答は届かない
  - 接続が通らなくなる。5〜9 秒で返答しなければ失敗とする
  - どの要求にも、応答が 7 秒遅い。同じ要求を 2 本送れば失敗とする
  - 3 本続けて、応答せずに切断する
  - 3 秒間止まる
  - 3 秒間固まる
- 返答が文の途中で切れても、切れた所から続けること
- Claude の利用上限に達している間は、解ける時刻を話し、自分からは話さず、リマインダーを知らせること。解けたあとは、前の会話の続きで返答すること
- 固まった relay と api が起動し直され、前の会話の続きで返答すること。要求を受け付ける前に固まった relay も、起動し直されること。固まっていない relay と api は、起動し直されないこと
- Claude が、記憶のファイルを書き、読み、消せること。記憶のディレクトリの外を消すコマンドは、拒否されること
- compose.yaml の 3 つのモデル名が、Claude Code の実行ファイルに書かれていること
- 例外がログに出ないこと

次の誤りは、ここでは見つからない。

| 見つからない誤り | 理由 |
|---|---|
| Claude Code には書かれているが、API で使えなくなったモデル名 | 本物の Claude の API に送らないと分からない。check.sh は見つける |
| 返答の内容の誤り | スタブは決まった文を返す |
| Aniwaffle と SearXNG の仕様の変更、API キーの誤り | スタブは、本物と同じ仕様の変更を反映しない。SearXNG は check.sh が確認する |

### 個別に確認する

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

上の curl は、`localhost:8000` を `<ホスト名>.local:8000` に置き換えれば、自宅の LAN 内からそのまま使える。iPhone では、自宅の Wi-Fi に接続した状態で、Safari で `http://<ホスト名>.local:8000/health` を開く。status、app_token、aniwaffle、claude がすべて ok で、revision が、最後に backend/ を変更したプッシュで、先頭にあるコミット（backend-image.yml がビルド引数 REVISION に渡す github.sha）になっていれば、api と relay が動作しており、シークレットも正しく渡っている（backend/ に変更の無いプッシュでは、ホストのイメージは切り替わらず、revision も変わらない）。

ホストが新しいイメージに切り替わる間は、api と relay のコンテナが入れ替わるため、要求を処理できない時間がある。2026-12-15 に /health を 1 秒おきに呼び出したときは、約 7 秒だった（relay に接続できない error が 1 回、応答なしが約 4 秒、新しいイメージの checking が 1 回）。その間に話しかけると、返答はエラーになる。
