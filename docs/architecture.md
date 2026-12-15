# 構成

2026-12-13 に決めた、MVP を作る前の、アプリとバックエンドの分担。図の色で、既製品をそのまま使う部分（灰）、既製品を設定だけで使う部分（緑）、自前で書く部分（青）を区別している。

## アプリとバックエンドの分担

アプリの土台は ChatdollKit に任せる。アプリで自前で書くのは、端末上の音声認識（SpeechAnalyzer）を ChatdollKit に差し込む橋渡し、ELF-MN1 と端末画面の切り替え、ELF-MN1 の View Space にアバターを収める計算、ビルド時の VRM インポートと、実行時に UniVRM で読んだ VRM を ChatdollKit に渡す数行のほか、あとから足した画面（CompanionScreen）、身振りの登録（AvatarGestures）、アバターごとの設定の適用（AvatarProfile）、部屋（RoomFaces）、ChatdollKit と Sentry に重ねる所（下の「ChatdollKit に重ねている所」）で、全部の一覧は README の「構成」にある。

バックエンドは AIAvatarKit の HTTP サーバー（AIAvatarHttpServer）をそのまま立て、Aniwaffle は AIAvatarKit の OpenAI 互換の音声合成クラスで使う。自前で書くのは、サーバーの起動スクリプトとキャラクター定義、表情を声色に乗せるためにその音声合成クラスを継承した数行、それに Claude への中継。中継は Agent SDK を常駐させ、OpenAI 互換のエンドポイント POST /v1/chat/completions でトークン単位に流す。claude-code-openai-wrapper は返答が全文そろうまで何も返さず、音声会話では無言の間ができるので使わない。バックエンドは api と relay（Claude 中継）の 2 サービスで、作りと実測は [backend.md](backend.md) にある。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230

  subgraph phone["iPad / iPhone アプリ（Unity 6.3・Built-in RP）"]
    STT["SpeechAnalyzer ブリッジ<br/>Swift＋C#：マイク・エコー除去・逐次認識"]:::custom
    CDK["ChatdollKit v0.8.16<br/>会話制御・割り込み・タグ解釈・吹き出し"]:::config
    VRM["UniVRM 0.x ＋ uLipSync<br/>描画・まばたき・リップシンク"]:::stock
    IDLE["待機モーション<br/>AnimeGirlIdleAnimations・視線"]:::config
    SW["表示切り替え<br/>ELF-MN1 の接続を見てカメラを切り替える"]:::custom
    SRD["Sony SRD プラグイン v3<br/>PortraitSRDisplayManager"]:::stock
    INJ["VRM インポート（ビルド前のスクリプト）<br/>素材リポジトリ → StreamingAssets"]:::custom
  end

  subgraph be["バックエンド（Docker Compose：api と relay）"]
    AAK["AIAvatarKit AIAvatarHttpServer<br/>/chat（SSE）・/synthesize・会話履歴（SQLite）"]:::config
    SRV["server.py と character.md<br/>STSPipeline と AIAvatarHttpServer の組み立て・キャラクター定義"]:::custom
    TTSA["Aniwaffle 接続<br/>OpenAI 互換の音声合成を継承し、表情の style_info を感情タグにする"]:::config
    LLM["Claude 中継（relay.py）<br/>Agent SDK を常駐させ、POST /v1/chat/completions でトークン単位に流す<br/>サブスクの OAuth トークンを使う"]:::custom
  end

  ELF["ELF-MN1"]:::stock
  AW["Aniwaffle（Nagi）"]:::stock
  CL["Claude"]:::stock
  ASSET["SrdCompanion-assets<br/>VRM・SRD・FinalIK・署名"]:::stock

  STT -->|"確定した文"| CDK
  CDK --> VRM
  IDLE --> VRM
  SW --> SRD
  SRD -->|"USB-C"| ELF
  INJ -.->|"ビルド時"| VRM
  ASSET -.-> INJ
  CDK <-->|"HTTP＋Bearer"| AAK
  SRV --- AAK
  AAK --> TTSA --> AW
  AAK --> LLM --> CL
```

## 1 回の会話で起きること

声は端末上で文字にしてから送る。返答は文ごとに SSE で受信し、文ごとに合成した音声を受信して順に再生するので、全文ができあがるのを待たずに話し始められる。利用者が話しかけると、途中経過の認識結果を受信した時点で再生と生成を止め、次の発話の処理に移る。この割り込みは [ロードマップ](roadmap.md)の 5-2 で実装するもので、いまの main では、返答の音声が鳴り始めたら、返答が終わるまで聞き取りを止めている（SceneBuilder が ChatdollKit の MicrophoneMuteBy を StopListener にし、SpeechAnalyzerListener が止める時点を音声の再生の開始まで遅らせている。下の「後続の発話の連結」）。

会話の履歴は、バックエンドの api が SQLite に context_id ごとに持ち、問い合わせのたびに、新しい方から 100 行（50 往復）までを LLM に渡す。履歴に期限は付けていない（[backend.md](backend.md)）。アプリは、サーバーが返した context_id を ChatdollKit の AIAvatarKitService のメモリに持ち、10 分話さないと捨てる（contextTimeout 600 秒）。あわせて ConversationContextStore が、成功した返事の context_id を Unity の PlayerPrefs に残し、次の起動の最初の要求に付ける（ChatdollKit が context_id を持っていない間だけ）。そのため、アプリを開いたまま 10 分話さないと新しい話になるが、アプリを閉じて開き直したときは、10 分を過ぎていても前の話の続きになる（残した値は、起動して最初の要求に、経った時間を見ずに付けるため）。サーバーが知らない context_id を付けたとき（ボリュームを作り直したなど）は、サーバーが新しい context_id を返し、それで残す値も書き直される（エラーにはならない）。アプリを入れ直すと PlayerPrefs が消え、新しい話になる。

音声のセッション（AVAudioSession）は、マイクを持つ Swift 側（SrdSpeech.swift）が 1 か所で決める。playAndRecord の既定の出力は受話口なので、defaultToSpeaker を付けて、Unity が鳴らす返答の声を内蔵スピーカーから出す。Unity の Player Settings の Prepare iOS for Recording と Force iOS Speakers when Recording は、Unity が自分でセッションを設定し直すときに Swift の設定と食い違わないよう、同じ向き（録音つき、スピーカー）にそろえておくだけで、決めるのは Swift である。

発話の区切り（話し終えたとみなして、文を ChatdollKit に渡す時点）は、次のとおり決める。値は ChatdollKit の作者の値で、こちらでは決めない。

- **値のリファレンス**: ChatdollKit の AIAvatar が、会話の状態ごとに ISpeechListener.ChangeSessionConfig で渡す、録音を止める無音の秒（silenceDurationThreshold）と、認識に渡す最短の秒（minRecordingDuration）。
  - AIAvatar は、Awake で待機中の値（idleSilenceDurationThreshold 0.3 秒、idleMinRecordingDuration 0.2 秒）を渡す。
  - 状態が変わるたびに、会話中（Conversation）なら会話中の値（conversationSilenceDurationThreshold 0.4 秒、conversationMinRecordingDuration 0.3 秒）を、それ以外なら待機中の値を渡す。
  - SceneBuilder はこれらの欄を設定せず、AIAvatar の既定（作者のプレハブと同じ値）のまま使う。
  - SpeechAnalyzerListener は受け取った値をログに 1 行出して、Swift（SrdSpeech_SetTurnConfig）に渡す。受け取るまでは区切らない。
- **最長は使わない**: 3 つ目の値の最長（maxRecordingDuration。会話中 10 秒、待機中 3 秒）は使わない。ChatdollKit の RecordingSession は、最長を超えた録音を認識せずに捨てる。ここは認識を流し続けて途中経過を出す作りで、待機中の 3 秒を当てると、それより長い発話を捨てることになる。
- **無音の測り方**: 結果が届いた時刻ではなく、SpeechAnalyzer の時間軸の上で、最後の語の終わりから続いた無音で測る。
  - 最後の語の終わりは、結果の audioTimeRange（語ごとの時刻）の終わりの最大。無ければ、結果の range の終わり（文字が空でない結果だけ）。
  - volatile の結果に audioTimeRange が付くかは、Apple の文書にもサンプルにも書いていない（サンプルが時刻を読むのは確定の文だけ）。そのため両方を用意し、どちらで取ったかの件数をログに出す。
  - range の終わりが語のあとの無音まで含む場合は、無音を短く数えるので、外れる向きは区切りが遅れる側で、早く区切る側ではない（仮説）。
- **区切り**: 無音が ChatdollKit の無音の秒に達したら、その位置で SpeechAnalyzer を finalizeAndFinish(through:) で終え、2 つの結果の列が終わるのを待ってから、確定の結果で測り直して区切る。
  - 結果の列が終わったことを、区切りの位置までの確定を全部読んだ合図にする。文書の finish(after:) は「At the return of this method, the modules' result streams will have ended … the application can read any results the modules have already published」で、結果を読む Task の for try await が抜けた時点で、出た結果は全部読んでいる。こちらで決めた時間では打ち切らない。
  - finalize(through:) だけでは合図にならない。文書は、戻った時点で結果は出ているが「the application may not have consumed them from the results stream yet」とし、確定だけを出す SpeechTranscriber が区切りの位置以上の resultsFinalizationTime を持つ結果を出すことも約束していない。
  - finalizeAndFinish(through:) には、渡し終えた最後のサンプルの時刻を渡す（引数は「A time-code of the last audio sample that you want to analyze」）。
  - 終えた解析器で確定させたら、区切りの位置の手前に語があった（認識の遅れで無音に見えていた）場合は、送らずに、受け取った確定を次の解析器の結果とつなぐ。
  - 確定の文字が無ければ送らない（その範囲に認識できる音声が無かった、という SpeechTranscriber の結果のとおり）。送らなかった理由はログに出す。
  - SpeechTranscriber にも SpeechDetector にも、話し終えたことを知らせる API が無い（SpeechDetector の結果は、文書に「currently only support error handling from the VAD model」とある）。
  - 発話の長さ（最初の語の始まりから最後の語の終わりまで）が最短に満たなければ、RecordingSession と同じく渡さない。
- **送る文**: 確定だけを出す SpeechTranscriber の確定を、発話ごとにつないで 1 回送る。
  - volatile を出す SpeechTranscriber の結果は、画面の途中経過と割り込みにだけ使う。
  - 2 つにするのは、Apple の文書が、volatile を出す module は変わらずに確定した範囲の確定を出し直さないことがあるとして、確定だけを出す 2 つ目の module を作る形を示しているため。
  - 確定だけを出す SpeechTranscriber にも fastResults を付けている。表示用とそろえて、SpeechTranscriber の文書の「Several transcriber instances can share the same backing engine instances and models, so long as the transcribers are configured similarly」に寄せるためだが、どの点がそろえば共有するかは文書に無い。fastResults は文書に「yielding faster but also less accurate results」とあり、送る文の精度を下げうる。外したときに確定が届くまでの時間が分からないので、いまは付けたままにし、実機のログで finalize の秒と文字の誤りを見てから、外すかを比べる候補にする。
- **区切りのあと**: 区切りごとに、前の SpeechAnalyzer、2 つの SpeechTranscriber、結果を読む Task、入力の列を解放してから、次の発話のための新しい SpeechAnalyzer と 2 つの SpeechTranscriber を作る。終えたが解放していない解析器が、同時に動かせる解析の数（文書: The system normally limits simultaneous analyses …）に数えられるかは、文書に書いていないため。
  - 解析器が無い間（区切りのあと、区切りのほかで終わったあと、新しい解析器のリトライの間）に聞き取った音声は、変換後のまま順にため、新しい解析器に先に渡す。時間や量では捨てない。捨てると、次の発話の頭を失うため。捨てるのは、聞き取りを止めたとき（返答の間、ミュート、試し聞き）だけで、その秒は聞き取りに戻すときの discarded の行に出す。
  - 解析器の時間軸は、解析器ごとに 0 から始める。最初の入力を 0 以外の bufferStartTime で始めてよいとは、文書に書いていないため（AnalyzerInput: 「or at time-code zero if there is no previous buffer」）。解析器をまたいで続く全体の時間軸（変換後のフレームの数え方）を別に持ち、その解析器に最初に渡した音声の位置を足して、結果の時刻を全体の時間軸に直す。区切りの位置、最後の語の終わり、無音の秒は、全体の時間軸で数える。
  - 区切りが早すぎた場合も、続きは新しい解析器で次の発話として認識され、捨てない。
  - SpeechAnalyzer.Options（priority と modelRetention）は指定せず、既定のまま作る。新しい解析器が音声を受けられるようになるまでの秒はログに出す。モデルを残す modelRetention（lingering、processLifetime）は、その秒を見てから比べる候補にする。
- **返答の間**: 返答の間（聞き取りを止めている間）の音声は解析器に渡さず、戻したあとは bufferStartTime で時刻を飛ばして渡す。
- **区切りのほかで結果の列が終わったとき**: 認識の結果の列が区切りのほかで終わるか失敗したら、受け取っていた確定を送り、前の解析器を解放してから、新しい SpeechAnalyzer で続ける。区切りによる終わりとは、旗で分ける。新しい解析器ができるまでの音声は、上と同じくためて、先に渡す。
- **リトライ**: 解析器の準備（モデルの取得など）に失敗したら、5 秒おきにリトライする。5 秒はこちらで決めた値で、Apple の文書に値は無い。リトライのあいだも、ためた音声は捨てずに持ち、作れた解析器に先に渡す。ためている秒は、リトライのたびにログに出す。
- **ログ**: 区切るたびに turnInfo の行を出す。文字そのものは出さない。出す項目は次のとおり。
  - 区切ったときの無音の秒と、使った ChatdollKit の値。
  - 発話の長さ、語と語の間の無音の最大と、0.5 秒以上の間の回数。
  - finalizeAndFinish(through:) を呼ぶ直前に 1 行（区切りの位置と無音の秒）、戻ったときに 1 行（かかった秒）、結果を読む Task が抜けたときに 1 行ずつ。戻るまでの時間の上限は文書に無いので打ち切らず、戻らない間は、1 秒ごとに「戻っていない。N 秒」を出す。
  - 確定の件数と文字数。
  - 新しい解析器が音声を受けられるようになるまでの秒と、その間にためた音声の秒。
  - 最後の語の終わりを audioTimeRange と range のどちらで取ったかの件数。
  - 区切ってから 3 秒以内に次の発話が始まったときは、その間の秒と回数。区切りが早すぎた形の目印になる。
- **返答までの待ち**: 話し終えてから、ChatdollKit の無音の秒と、250ms ごとの確認の遅れ（0.25 秒以内）と、finalizeAndFinish(through:) から結果の列が終わるまでの時間の合計になる。新しい解析器を作る時間は、返答までの待ちには入らない（その間の音声は溜めて、あとから渡す）。

後続の発話の連結（Item 46）: 返答の音声が鳴り始める前に次の発話が確定したら、前の発話と連結して、1 つの要求として送り直す。

- **聞き取りを止める時点**: AIAvatar は要求を受けた時点で `StopListening` を呼ぶ（MicrophoneMuteBy が StopListener）。SpeechAnalyzerListener は、その時点では止めない。返答の音声が鳴り始めた時点で止める。音声が鳴っていない間は、エコーが無いため。
- **鳴り始めの検出**: SpeechAnalyzerListener の Update で、ChatdollKit の `SpeechController.AudioSource.isPlaying` を見る。返答の音声は、この AudioSource の `PlayOneShot` で鳴る。検出は、`PlayOneShot` から最大 1 フレーム遅れる。`SpeechController.HandlePlayingSamples` は使わない。設定すると、ChatdollKit の Say で、再生処理の分岐が変わるため。
- **試し聞き**: 試し聞きも同じ AudioSource で鳴る。CompanionScreen が試し聞きの前後を SpeechAnalyzerListener に通知し、試し聞き中は isPlaying を見ない。
- **連結**: 返答の音声が鳴る前に次の発話が確定したら、前の発話の文に区切り文字を挟まずに連結し、AIAvatar に渡し直す。ChatdollKit の `DialogProcessor.StartDialogAsync`（overwrite が既定で true）が、前の対話を取り消す。3 つ以上に分かれても、鳴り始めるまで何回でも連結する。ChatdollKit の `mergeRequestThreshold` は使わない。秒数で判断し、英語の固定の文を本文に追加するため。
- **吹き出し**: CompanionState が、利用者の吹き出し（前半）を、連結後の文に書き換える。取り消した返答の 1 文目が、アバターの吹き出しに出ていれば（`OnSayStart` は合成の前に呼ばれ、AIAvatar がそこで吹き出しを出す）、それも消す。
- **取り消した要求の履歴**: ローカルの compose で、POST /chat を最初の chunk の時点で切断すると、aiavatar の chat_histories に行が保存されず、中継は Claude Code を 3 秒以内に終了した。最後まで受信した要求は 2 行保存された。
- **聞き取りを再開する条件**: ミュート中でなく、試し聞きの再生中でなく、返答の音声が鳴り始めていないこと。SpeechAnalyzerListener の 1 か所で判断する。返答の再生中にミュートを解除しても、返答が終わるまで再開しない。
- **開いている対話の数**: AIAvatar の `StopListening` で 1 増やし、`StartListening` で 1 減らす。取り消した前の対話の `StartListening` は、新しい対話の `StopListening` より後に呼ばれるので、数が 0 になるまで返答の状態を消さない。
- **連結用の文を消去する時点**: 返答の音声が鳴り始めたとき、対話が終わったとき（エラーとタイムアウトを含む）、AIAvatar が対話を始めなかったとき（`OnRecognized` の中で同期で `StopListening` が呼ばれなかった）、「止める」ボタン、試し聞きの開始。
- **破棄する発話**: ミュート中、試し聞き中、返答の再生中に C# のキューに入った発話は、ChatdollKit に渡さない。件数と文字数をログに出す。
- **ログ**: 連結した回数と文字数、前の対話のストリームが完了済みか、鳴り始めの検出、聞き取りの停止と再開の理由、破棄した発話、消去した連結用の文。文字そのものは出さない。取り消した返答で、声の無い項目（身振りと表情だけ）か、身振りか表情が付いた声のある項目（Neutral の表情は数えない。AIAvatar がタグの無い 1 文目に足すため。LLM が明示した `[face:Neutral]` も数えない）を表示していた場合は、それぞれの件数を 1 行出す。取り消したあとも身振りと表情が残ることがあり、今回は対応していない。
- **残る制約**:
  - **取り消した返答の 1 文目**: 連結で前の対話を取り消すとき、前の対話で、1 文目の合成が同じフレームで終わっていると、ChatdollKit の Say は取り消しを確認せずに鳴らす（SpeechController.cs:61〜99）。この場合、取り消した返答の 1 文目が鳴る。SpeechAnalyzerListener は、この音声を返答の鳴り始めとして検出し、聞き取りを止める。そのため、連結後の返答が鳴るまでの間に確定した発話は、連結せずに破棄する。
  - **取り消した返答の身振りと表情**: ChatdollKit の AnimatedSay は、声より先に身振りと表情を出す。取り消した返答の 1 文目に `[anim:]` か `[face:]` が付いていると、1 文目の音声が鳴る前に取り消しても、その身振りと表情は再生される。動作は変えず、件数をログに出す。
  - **履歴に残る前半の発言**: 前の要求で、LLM のストリームを、返答の音声が鳴る前に最後まで受信していた場合、aiavatar は、前半の発言と、鳴らなかった返答を履歴に保存している。連結後の要求でも、前半の発言が保存されるので、履歴には前半の発言が 2 回残る。保存した履歴を取り消す方法は、aiavatar にも ChatdollKit にも無い。頻度は、連結のログに出す値（前の対話でストリームが完了済みか）で、下限として数える。アプリが最後まで受信する前に取り消しても、aiavatar が応答を最後まで生成して履歴に保存していれば、前半の発言は 2 回残るため（仮説）。値は、DialogProcessor の LLMServiceExtensions に設定した `OnStreamingEnd` が呼ばれたかで決め、取り消した対話の通知は数えない。対処は、実機のログで頻度を見てから決める。

マイクのエンジン（AVAudioEngine）の入力には、入力が内蔵マイクで出力が内蔵スピーカーの経路のときだけ、voice processing（inputNode.setVoiceProcessingEnabled）を入れている。返答の間も聞き取り続けて割り込みを受けるには、返答の声を iOS のエコーキャンセルで消す必要があるためである。ほかの経路（USB、HDMI、イヤホン、Bluetooth、受話口）では試さず、有効のまま経路が内蔵でなくなったら、経路の変更の通知でエンジンを止めて付け直し、外して、機器が抜き差しされるまで試さないので、ELF-MN1 をつないだ会話は入れる前と同じ動きになる。ELF-MN1 の経路（出力が HDMI、入力が USB）で使えるかは Apple の文書で確認できておらず、内蔵の経路の結果を見てから別のビルドで試す。受話口を外しているのは、defaultToSpeaker を付けていて、返答の声が受話口から出るのは意図した経路ではないためである。エンジンを付け直すたびに、止まっているエンジンに対して有効にし、状態（enabled、bypassed）をログに出す。やめる規則は 1 つで、内蔵の経路で、有効にできない、有効にするとエンジンを始められない、有効にしたあと入力の形式が 0Hz か 0ch のまま 3 秒続く、のどれかなら、外してマイクを始め（入れる前と同じ動き）、音声のセッションの mode が変わっていれば元の設定に戻し、ログに enabled=false と理由を出す。やめた理由は覚えておき、機器が抜き差しされる（経路の変更の通知の理由が newDeviceAvailable か oldDeviceUnavailable）まで試さない。外すことや設定を戻すこと自体がほかの理由の経路の変更の通知を起こしうるので、理由を絞っている。経路の入力か出力が空のあいだは、有効にも外しもせず、3 秒も数えない。外す処理（setVoiceProcessingEnabled(false)）が例外を投げたら、エンジンを新しく作る。内蔵の経路で有効にしたあと ELF-MN1 をつないだときに通る道で、外せないままマイクが始まらない終わり方を残さないためである。3 秒の根拠は、入れる前のビルドの Sentry のログ（2026-12-15 までの 30 日）で、前面への復帰や経路の変更から付け直しまでが 1 秒以内で、「入力の経路を待っている」が 1 件も出ていないこと。Unity が鳴らす声に効くかは Apple の文書に書いておらず、実機で確認する（[roadmap.md](roadmap.md) の 5-2）。出力に何もつないでいないエンジンを、有効にしたまま始められるかも、実機で分かる（始められなければ、上の規則で外して始め、理由がログに出る）。確認のため、聞き取りに戻すときに 1 行ログに出す。出す項目は、止めていた間に届いて捨てた結果の件数と文字数（止めている間の音声は解析器に渡さないので、止める前の音声の結果が遅れて届いたもの）、止めたときに区切る前だった発話の文字数、その間の音量の最大である。

```mermaid
sequenceDiagram
  autonumber
  participant U as 利用者
  participant S as SpeechAnalyzer ブリッジ（自前）
  participant C as ChatdollKit
  participant A as AIAvatarKit
  participant L as Claude
  participant W as Aniwaffle
  U->>S: 話す（マイクは常に開いたまま）
  S-->>C: 途中経過（吹き出しに表示）
  S->>C: 確定した文
  C->>A: POST /chat（text, context_id）
  A->>L: 会話履歴つきで問い合わせ（自前の中継経由）
  L-->>A: 返答をストリームで返す
  A-->>C: 文ごとの SSE（[face:Joy] などのタグつき）
  C->>A: POST /synthesize（1 文）
  A->>W: 音声合成
  W-->>A: 音声
  A-->>C: WAV
  C->>U: 再生・口パク・表情・吹き出し
  Note over U,C: ここから下は 5-2 で入れる割り込み（いまの main では、返答の間は聞き取りを止めている）
  U->>S: 返答の途中で話しかける
  S-->>C: 途中経過を受信
  C->>C: 再生と生成を止め、次の発話へ
```

## デプロイとシークレット

アプリを TestFlight に、バックエンドを自宅のホストにデプロイする経路と、シークレットの置き場所（1Password）は [delivery.md](delivery.md) にある。

## 決めたこと（2026-12-13）

| 論点 | 決定 | 理由 |
|---|---|---|
| Claude への経路 | 中継を自前で書く。サブスクの OAuth トークンのまま使う。 | wrapper は返答が全文そろうまで何も返さず、音声会話では無言の間ができる。中継を自前で書けば、トークン単位で流せる。サブスクのトークンを自作の仕組みから使う点は、規約の文面と境界上にあることを承知のうえで選んだ。 |
| 実行時の VRM の読み込み | UniVRM の VrmUtility.LoadBytesAsync に、UniVRM が用意している ImmediateCaller を渡して一度に読み、返ってきた RuntimeGltfInstance を ChatdollKit の ModelController.ActivateAvatar に渡して ShowMeshes を呼ぶ。読んでいる間（ローカルのエディタで約 1.2 秒）はメインスレッドが止まるが、起動直後でアバターがまだ出ていない間なので許す。 | ChatdollKit の VRMLoader は、UniVRM の RuntimeOnlyAwaitCaller を既定のまま（1 フレームに 1 ms だけ処理）使い、待ち方を渡す口がない。IMERIS（78 MB）は約 500 フレームに分かれ、起動からアバターが出るまで実機で約 19 秒かかっていた（ビルド 317〜339 の Sentry）。ローカルで同じ VRM を ImmediateCaller で読むと 1.22 秒、既定では 47.79 秒・497 フレームだった。 |
| VRM の版 | VRM 0.x のまま。VRMA は使わない。 | ChatdollKit が 0.x 専用だから。VRMA_01〜07 は VRoid の見せるためのポーズ集で、会話には向かない。身振りは AnimeGirlIdleAnimations などの Humanoid アニメで賄う。 |
| バックエンドに接続できる範囲 | MVP は自宅の LAN 内だけ。 | 外からの入口を作らずに済む。外からつなぐのは後で足す。 |
| 品質保証 | 自動化しない。単体テストも E2E も書かない。 | MVP の各フェーズで TestFlight にデプロイし、実機で触って確認する。自動化するのはデプロイだけ。 |

## 決めたこと（2026-12-14）

| 論点 | 決定 | 理由 |
|---|---|---|
| ELF-MN1 につないでいる間の画面 | iPad の画面（Unity の 1 つめの画面）には操作と会話の文字を出し、アバターは ELF-MN1 の側だけに出す。つながっていないときは、端末の画面にアバターを出す。 | ELF-MN1 の側は立体の映像で、Screen Space の UI は出せない（SRD プラグインの Tips）。 |
| iPad と iPhone の画面の UI | UI Toolkit を基盤に、Unity 公式の App UI（com.unity.dt.app-ui 2.3.3）のコンポーネント（Heading、Text、FloatingActionButton、Icon、IconButton、Menu、Tray、ExVisualElement の elevation の影）を使い、外観は、アバターを出している間は light、ELF-MN1 につないでいる間は dark にする（Panel の theme で切り替える。ELF-MN1 を見ている間の端末の画面を眩しくせず、バッテリーを食わないため）。レイアウトは製品の画面を、色はパステル調のアニメ調のアバターのアプリの画面（REALITY の配信の画面、IRIAM の白い吹き出し、Cotomo の淡い地）をリファレンスにする。アバターがいるとき（ELF-MN1 につないでいない）は通話のパターン（Replika の通話の画面と Character.AI の通話の画面）で、アバターを画面いっぱいに描き、顔の下に最新のやりとりの吹き出し（Replika のチャットの画面の並べ方。相手が左の白に App UI のパレットの purple の淡い縁、利用者が右の purple の淡い地）、下の帯は敷かず（Replika と Character.AI の通話の画面と同じく）、人物の上に直接、状態の文字と、ラベル付きの丸いボタン（ミュート、止める）と波形の記号を置く。ミュートの丸いボタンは、それらの暗い丸いボタンに合わせて App UI の dark のテーマのクラス（appui--dark）を付ける。吹き出しの帯の上端はアバターの Neck の骨の高さに固定し、越えるものは古い順に出さない。ELF-MN1 につないでいる間は ChatGPT の音声会話のダークのパターンで、会話の一覧と同じ下の欄を置き、利用者の吹き出しは dark の灰色の地に白い文字にする。アバターはカメラを RenderTexture に描いて Panel いっぱいの Image に出し、アバターの後ろは Asset Store の Farland Skies - Cloudy Crown の Sunset の Skybox で、Skybox/6 Sided の Exposure を Cotomo の地の明るさに合わせて上げる（画面のカメラの Skybox コンポーネントだけに付け、ELF-MN1 の側は変えない）。App UI には吹き出しのコンポーネントが無いので、吹き出しは VisualElement に App UI の Text を載せ、色と余白と角丸は App UI のテーマのトークンから選ぶ（UI/CompanionScreen.uss に、合わせたリファレンスの要素と一緒に書く）。日本語は、App UI の文書（custom-typography）のとおり、フォントの変数 --appui-font-weights-100 と 200 を Noto Sans JP に差し替え（CompanionTheme.tss）、行頭の句読点の禁則は、ugui の公式のメニューと同じインポートで入れた TMP Essential Resources の改行規則（LineBreaking Leading/Following Characters）で効かせる。 | 見た目を自作しない決まり（AGENTS.md）のもとで、Unity 公式のデザインシステムを使い、レイアウトは App Store の同種の製品に合わせる。344 の App UI の画面（AppBar とアバターの領域と会話の一覧）は、品質ゲートで製品と比べて不合格になった。SwiftUI での作り直しは、確認に毎回クラウドの Mac で十数分かかるので止め、ローカルの Unity エディタで 1 回 1 分以内にスクリーンショットを撮って確認できる Unity の UI にした。3.0 系にあるチャット用のコンポーネント（ChatMessageBubble）は、プレリリースなので使わない。 |
| ELF-MN1 の立体表示の中の吹き出し | フェーズ 3 の最初は出さない（会話の文字は iPad の画面だけ）。 | 実機で使ってから、オーナーが決める。 |
| ELF-MN1 がつながっていないとき | SRD プラグインの設定を「Run with SRDisplayManager disabled」にし、同じビルドが端末の画面だけで動く。 | 確認に使っている iPhone 14 Plus は USB-C を持たず、ELF-MN1 につなげない。 |
| SRD プラグインのインストール方法 | 同梱の package.json を使い、UPM の tarball のローカルパッケージ（manifest.json の file:）としてインストールする。tarball は素材リポジトリに置き、CI が取る。 | Sony は unitypackage でデプロイするが、ライブラリを Assets に手で写さない決まりなので、Unity の公式のパッケージの形を使う。 |
| SRD プラグインのプレハブのカメラの、欠けたスクリプト | SceneBuilder が、置いた PortraitSRDisplayManager の WatcherCamera・LeftEyeCamera・RightEyeCamera から、Unity の GameObjectUtility.RemoveMonoBehavioursWithMissingScript で欠けたスクリプトを外す。Sony のプレハブ本体は変えない。 | プレハブの 3 つのカメラには URP の UniversalAdditionalCameraData が付いているが、このアプリは Built-in RP で URP を入れていないので、起動のたびに「referenced script is missing」が出ていた（ビルド 346）。Built-in では読まれないコンポーネントで、SRD プラグインは Built-in RP に対応している（Plugin-Installation.md）。 |
| 読み込んだ VRM の影の受け方 | AvatarBootstrap は、読み込んだ VRM の SkinnedMeshRenderer の receiveShadows を変えず、UniVRM の既定（受ける）のままにする。 | 以前は VRMLoader で読んでいたころの見た目に合わせて false にしていたが、外しても、iPhone・iPad の画面と ELF-MN1 の部屋の画像で、見た目の差は 0 画素だった（同じ姿勢で比べた）。標準の読み込みに足していた上書きなので外した。 |
| 見る人の方を向く | 頭と上半身を見る人の位置へ向けるのは、Final IK 2.5 の LookAtIK（同梱の説明書とデモ「LookAt Controller」のとおり）。目は UniVRM の VRMLookAtHead のままにし、同じ目標を渡す。LookAtIK に目の骨は渡さず、同じ骨を二重に動かさない。 | 自前で骨を回転させない。Final IK は購入済みの既製品。 |
| ELF-MN1 の中の部屋 | View Space の箱の奥・左・右の壁と床を、Unity の Prefab（app/Assets/SrdCompanion/Room/Room.prefab。Quad 4 枚、マテリアル 2 つ、スポット、レイヤー）として持ち、SceneBuilder が SRD のマネージャーの Presence の子に置く。箱（DisplayEdges）は接続のときに機器の寸法で決まるので、面の位置と大きさ、壁紙と床の並べ方、スポットの位置と届く距離、面ごとの環境光は、Prefab の根の RoomFaces が、つなぐたびに SrdViewSpaceFit から呼ばれて決める。値は Prefab とマテリアルが持つ。壁紙は Pixabay の画像（素材リポジトリ）、床は Poly Haven の CC0。壁紙は素材リポジトリに Unity が書いた .meta も置き、CI が画像と一緒に写す（guid と取り込みの設定が固定になり、Prefab のマテリアルから参照できる）。壁（Room のレイヤー）は、既定のライトから外し、環境光（Renderer の CustomProvided の光のプローブで #A8A0A4）と、見る人の位置から奥の壁の上から 3 分の 1 へ向けたスポット（Spot Angle 30、強さ 0.3。円の縁の減衰で壁の下を暗くする）で照らす。床（RoomFloor のレイヤー）は既定のライトのままで足元の影を受け、環境光は色だけを暖かい白にする。接続中は、影を Soft、解像度 High、Shadow Distance を見る人から箱の遠い角までの 2 倍にし、既定のライトの Shadow Strength を 0.4 にする（アバターの画素は変わらないことを前後の比較で確認した）。壁紙と床のテクスチャはトライリニアと異方性 16（浅い角度で見る左右の壁の水玉のモアレを抑える。品質ゲートの R4）。壁紙は、奥の壁の幅に 7/6 枚（水玉が横に 7 個。品質ゲートの合格の条件 5 の、水玉の直径が頭の幅の 1/4〜1/3、1 面に横 6〜8 個）並べる。実在の壁紙のリピート（水玉で約 23cm）では、ELF-MN1 の小さなパネルで柄が細かすぎて見えない。壁紙を替えたら、その柄の 1 枚の個数で数え直す。床は、テクスチャ 1 枚を実寸 1.7 m（Poly Haven の API の dimensions）として、アバターの VRM の実寸に対して並べる。 | Sony の PortraitSRDisplayBox は箱と同じ寸法だが UV が無い。その SRDViewSpaceScaleFollower は位置と大きさしか追わず、マネージャーの 180 度の回転と、機器ごとの Presence の補正を追わないので、Presence の子にする。既定のライトは奥から当たり、壁がそのままでは暗く沈む。影だけを落とす仰角の高いライトは、Built-in では Culling Mask にアバターを入れないと影が落ちず、入れるとアバターが白く飛ぶので使わない。値は品質ゲートのレビュー（room-gate1）が示した範囲から選んだ。スポットは、room-gate2 の指定（強さ 0.6〜0.8、環境光 #C8C0C4 前後、Angle 90）では奥の壁が上から下まで白く飛んだ（画素の値 255）。見る人の位置からは奥の壁の上端と下端までの距離が 1.1 倍しか違わず、距離の減衰では上下の差が付かないので、円の縁の減衰が壁の下端にかかる 30 度にし、白く飛ばない強さを測って選んだ。環境光は、#E8E0E4 では明るさの大半を環境光が一様に決めてスポットの上下の差が埋もれ、#C8C0C4 でもスポットと足して奥の壁が白く飛んだので、#A8A0A4 にした。スポットの届く距離は、Built-in の減衰（およそ 1 / (1 + 25 (d / range)^2)）で奥の壁の下端の光が 65%（R2 の 6〜7 割）になる、その距離の 6.8 倍。部屋は、以前は SceneBuilder がビルドのたびにコードで作っていた。シーンの中の固定の物なので、Unity の Prefab にした（全体レビュー 7 回目）。Prefab にする前と後で、部屋の絵（正面・左右・上下と、表情 15 個）が画素の差 0 であることを確認した。 |
| ELF-MN1 に出すアバターの大きさと位置 | ビルドのときに SceneBuilder が、そのビルドの VRM を UniVRM で読み、AnimatorController の全部のクリップ（待機と身振り）の 1 周（AnimationClip.SampleAnimation と SkinnedMeshRenderer.BakeMesh）の範囲を数え（クリップごとの範囲もログに出す）、その全体が View Space の箱に収まるように、SRDViewSpaceScale とマネージャーの位置を決める。つながるたびに同じ値を当て、表示の途中では変えない。箱の中を部屋にしたので、足を箱の下の面（床）に立たせ、頭の上に背の高さの 10% の余白を取る（品質ゲートの合格の条件）。 | Sony の文書は、オブジェクトを View Space から出さないように置くよう求めていて、手前の面より手前は Spatial Clipping で切られる（ビルド 338 で断面が見えた）。余白の指針は Sony の文書に無い。配置と見た目はオーナーが後で詰める。範囲は、アバターを読み込んだときに数えると iPad で 6.7 秒画面が止まった（ビルド 341）ので、ビルドのときに数える。 |
| 声の選択（バックエンド） | /synthesize の style_info の `voice` に声の ID があれば、その声で合成する。無いか、一覧（女性の声 11 人）に無い ID なら Nagi。AIAvatarKit の SpeechSynthesizerRouter に、声ごとの合成のインスタンスを登録し、route 関数の数行で要求ごとに選ぶ。一覧を返す口は足さず、アプリが自分の設定に持つ（[backend.md](backend.md)）。アプリの側は次の行。 | AIAvatarKit の /synthesize の要求にも合成のクラスにも声の ID の欄が無く、声は合成のインスタンスごとに決まる。要求ごとに決まる形なら、アプリの設定と 1 対 1 で、ホストの再起動にも左右されない。管理画面の実行中の設定で speaker を書き換える形は、メモリの中だけで、会話の本文が見える管理画面も一緒に出るので採らなかった。 |
| 声の選択（アプリ） | 右上のメニューの「声」で、履歴と同じ Tray に、App UI の RadioGroup と Radio で、app/Assets/SrdCompanion/Voices.json の 11 人の名前を縦に並べ、選んでいる ID の行に印を付ける。行を押すと、その声の ID を PlayerPrefs（SrdCompanion.VoiceId）に保存して ReportingSpeechSynthesizer に渡し、その声の、アプリに入れた音声ファイル（Voices.json の sample の名前。素材リポジトリの voices/ から、ビルドのときに assets.sh で Assets/VoiceSamples に写し、SceneBuilder が CompanionScreen に渡す）を、アバターの AudioSource で鳴らす（試し聞き）。音声ファイルが無い声だけ、同じ ID を style_info の voice に付けて「おかえり。今日はどんな一日だった？」を /synthesize で合成して鳴らす。ビルドのときは、Voices.json の sample の音声が 1 つでも無ければ SceneBuilder が例外で止める。音声は Preload Audio Data を有効、Load Type を Decompress On Load で取り込む（.meta は素材リポジトリに置く）。返答の途中に行を押したら、AIAvatar.StopChatAsync で返答を止め、その止める処理が終わるのを待ってから鳴らし、鳴らす間は聞き取りを止める（ISpeechListener.IsEnabled）。試し聞きの最中に別の行を押したら、前の合成と再生を止めて新しい ID で鳴らす。以後の返答は、文ごとの /synthesize の要求の全部に、その ID を style_info の voice で付ける。起動時は保存した ID を使い、保存が無いか一覧に無い ID なら Voices.json の defaultVoice（builtin_voice_062、Nagi）。選んだ ID はログに 1 行出す。試し聞きの合成の失敗は、返答の声の失敗と同じく CompanionState.RaiseError で画面に出す。Tray は Panel のポップアップの層に出て、画面の safeArea の要素の padding（CompanionScreen.ApplySafeArea が Screen.safeArea から当てる）を受けないので、声と履歴の一覧（ScrollView）の中身の下に、safeArea の要素の下の padding と同じ値を当てる。開いている間は、safeArea の下端に置いた下の欄（dock）の GeometryChangedEvent で当て直し（端末を回したとき）、Tray の dismissed で登録を外す。 | バックエンドは選んだ声を覚えないので、アプリが文ごとに ID を付ける。一覧の形は、縦の一覧から 1 つ選ぶ ChatGPT の Settings > Voice と iPhone の設定 > Siri > 声。組み方は App UI の Navigation のサンプルの設定の画面（RadioGroup に Radio を足す）。返答の途中に押したときに返答を止めるのは、試し聞きの声が返答の声に重ならず、1 つの返答の中で ID が変わらないようにするため。聞き取りを止めるのは、試し聞きの声をマイクが拾って会話が始まらないようにするため。止める処理を待つのは、AIAvatar.StopChat が止める処理を待たずに返り、その中の OnStopAsync がアバターの AudioSource を Stop するので、試し聞きの合成が先に終わると鳴り始めた試し聞きが消されるため（合成の遅れ 0 秒で、4 回とも 0.01 秒以内に止められた）。App UI に Tray のセーフエリアを扱う設定は無い。当て直しの合図を safeArea の要素でなく dock で受けるのは、safeArea の要素は padding が変わっても大きさが変わらず、GeometryChangedEvent が出ないため（エディタで 21pt → 34pt に変えて、safeArea は 0 回、dock は 1 回）。 |
| 声色 | 返答の [face:名前] を声色にも乗せる。ChatdollKit は [face:名前] を TTS の style に入れる（ModelController.ToAnimatedVoiceRequest）。アプリの ReportingSpeechSynthesizer がそれを /synthesize の style_info（styled_text に `[face:名前]`）として送り、バックエンドの AniwaffleSpeechSynthesizer（AIAvatarKit の OpenAISpeechSynthesizer を継承）が style_mapper と parse_style でタグを選んで、文を `<happy>…</happy>` のように包んで Aniwaffle に渡す。Joy は happy、Sorrow は sad、Angry は angry（angry は、同じ文を 3 回ずつ合成して声の高さの差が再現せず、効くかは不明。タグは付けたまま）。Fun は Aniwaffle に当たるタグが無いので付けない。Neutral と、表に無い名前（Item 28 で足す表情）もタグを付けない。style_info を送らない古いビルド（347 以前）は、タグなしのまま合成する。 | Aniwaffle は speed と instructions を無視し、声色は input の中の感情タグでしか変えられない（docs/emotion-tags、docs/openai-compatible）。ChatdollKit の作者の経路（style → 合成クラスが声に反映。VoicevoxSpeechSynthesizer などがこの形）と、AIAvatarKit の作者の経路（style_info → style_mapper → parse_style。VoicevoxSpeechSynthesizer などがこの形）をそのままつなぐ。ChatdollKit の AIAvatarKitSpeechSynthesizer は style を送らず、AIAvatarKit の OpenAISpeechSynthesizer は style_info を使わないので、どちらも継承で足した。LLM に `<happy>` を書かせる案は、ChatdollKit も AIAvatarKit も `<happy>` を外さず吹き出しに出るうえ、ChatdollKit の文の区切りで対が割れるので採らなかった。 |
| 身振りと表情 | Anime Girl Idle Animations のうち、普段の待機 3 本（generic、calm、cute）と身振り 15 個（待機に重ねる加算のレイヤー 7 個: nod、nod_twice、shake_head、tilt_neck、laugh、surprise、look_away。一度きりの身振りと感情の姿勢 8 個: wave_hand、what、happy、angry、shy、rub_neck、sorry、listen）を、ChatdollKit の Setup Animator と同じ形（BaseParam と Additive Layer）で AnimatorBuilder が組み、AvatarGestures が ModelController.RegisterAnimation と AddIdleAnimation で名前を登録する。どのクリップを何の名前で使うかは Avatars/IMERIS.json に書く。返答の [anim:名前] と [face:名前]（IMERIS の VRM の Joy、Fun、Angry、Sorrow、Neutral）は ChatdollKit がそのまま読む。キャラクター定義（backend/character.md）に、使えるタグの一覧を書く。うなずきと首振りの間だけ、Final IK の LookAtController の weight を 0 にする（LookAtIK が頭を見る人の方へ向け直すと、頭の向きの変化が打ち消される）。会話の終わり（DialogProcessor.OnEndAsync）で ModelController.StartIdling を呼び、身振りを待機に戻す。返答のストリームでタグだけが先に届いた声の無い項目では、AIAvatar が立てる StartIdlingOnEnd を下ろす（立てたままだと、身振りが動き出す前に待機で上書きされた）。 | 購入済みの既製品と、ChatdollKit の正規の API と、Final IK の既存の欄を使う。sad（両手で顔を長く覆う）、wave_arms（腕が画面の端から出る）、think（拳が目にめり込む）は、5-1 のレビューで外した。concern（右の前腕が胸にめり込み、服の破片が出る）と point（腕を振り下ろす途中で胸の縁が裂ける）は、Item 31 の確認で iPhone 14 Plus と iPad の原寸の絵に崩れが出たので外した。wave_hand は、手を上げ始める 0.5 秒の 1 コマ（0.1 秒おきで撮ったとき）で胸の縁の線が小さく折れるが、手は胸に入らず、等倍・動きの中では見えないことをレビューで確認して残した。返答に外した名前の [anim:] が付いても、ChatdollKit は未登録の名前として飛ばすだけで、会話は止まらない。Item 34 で、未使用のクリップから rub_neck（AGIA_Idle_boyish_01_right_hand_on_neck。手は首の後ろではなく頭の横、耳の後ろに行く）、sorry（AGIA_Idle_pitiable_01_right_hand_on_back_head）、listen（AGIA_Idle_calm_01_hands_on_back）の 3 本を、等倍のレビューに合格したので足した。listen は、iPhone と iPad の上半身の画面では腕がほとんど映らず、待機と見分けがつかない（ELF-MN1 の全身では見える）。proud（classy_01）と pout（look_away_angry）は、本物の LLM の 15 往復で 1 回も付かず、等倍のレビューもしていないので見送った（ブランチ ymat19/more-gestures に残してある）。cute_02 は入りで胸の服が裂けて破片が出るので落とした。what_01、swing_body、shake_body、laugh_down、turn_left、turn_right は、崩れは無いが登録済みと重なるか会話で使い道が薄いので登録しない。cat_01（袖口の帯の伸び）、energetic_03（力こぶの姿勢がキャラクターに合うか）、cute_03（全身の構図）は、確認が残るので保留にした。 |
| IMERIS の作者の表情 | 作者の VRChat 用のパッケージ（IMERIS (SDK3).unitypackage）の表情の .anim から、モーフと Weight の組み合わせを IMERIS.json の faces に写し、読み込み時に VRM の BlendShapeAvatar に BlendShapeClip として足して VRMBlendShapeProxy.Reinitialize() を呼ぶ。VRM のファイルは変えない。登録するのは 24 個で、どれも髪の欠けの直し（「IMERIS のマテリアルの描く順」）を当てた状態で、ELF-MN1 の箱からはみ出さない。先の 15 個は、iPhone（iPhone 17 Pro Max と iPhone 14 Plus の画面の大きさで測った）と iPad の画面で記号が端で切れない。足した 9 個（Smile、Doya、Shy、Awawa、Nice、Sleep、emotion_question、emotion_music、emotion_yuge）が画面の端で切れるかは、2026-12-15 にローカルのエディタで撮って、等倍で見た。iPad の 2048×2732（縦）では 9 個とも切れない（Sleep の「zzZ…」は右端の約 16 画素手前まで来る）。オーナーの iPad15,7 の縦向き（1640×2360）では、Sleep の「zzZ…」の「…」が右端で切れ、ほかの 8 個は切れない。iPad15,7 の横向き（2360×1640）では 9 個とも切れない。iPhone 14 Plus（1284×2778）では、Smile、Doya、Shy、Awawa、Sleep、emotion_question、emotion_music の記号が切れ、Nice の「!」は切れず、emotion_yuge の薄い湯気は切れるかを画像で判断できなかった。オーナーの決定の原文は「切れたままで登録する（本番は iPad と ELF-MN1）」で、切れるものも登録する。emotion_question のモーフ名は emotion_? だが、? は ChatdollKit の LLMContentProcessor が文の区切りにし、返答のタグが途中で割れるので、名前は emotion_question にする。VRM にすでにある Angry は、新しく足さずに、プリセットのクリップの中身を作者の表情に差し替える。声の感情タグの対応は backend/face_emotions.json に置く。 | VRM の BlendShapeAvatar には Joy などしかなく、作者が作った表情を返答のタグから呼べなかった。組み合わせは作者のものをそのまま使い、自分で考えない。Heart は、モーフのほかに舌のオブジェクトの Renderer を出しており、BlendShapeClip では扱えない。エモートの記号を含む表情は、出すと髪が四角く欠けていたが、「IMERIS のマテリアルの描く順」の直しで欠けなくなった。作者の VRM で、記号（Imeris_option_mtoon）と髪（Imeris_hair_mtoon）が同じ renderQueue 3000 の TransparentWithZWrite で、Unity がカメラからの距離で描く順を決める。記号が先に描かれると、MToon はアルファ 0 のピクセルを D3D11 のときしか捨てないので（MToonCore.cginc の clip は SHADER_API_D3D11 の中）、iOS の Metal では記号の透明な四角も深度を書き、あとの髪が描かれない。直し方は次の行。 |
| IMERIS のマテリアルの描く順 | AvatarProfile が、IMERIS.json の materials（マテリアルの名前、MToon の Render Mode、Render Queue のオフセット）を、読み込み時に MToon の Utils.GetMToonParametersFromMaterial と SetMToonParametersToMaterial で当てる。記号（Imeris_option_mtoon）は ZWrite の無い Transparent（3000）、髪（Imeris_hair_mtoon）と下着（Imeris_underwear_mtoon）は TransparentWithZWrite の 2501 にして、髪と下着を記号より先に描く。MToon の Utils を呼ぶため、app/Assets/SrdCompanion/Runtime に SrdCompanion.asmdef を置く。 | 前の行の髪の欠けを直すため。記号を ZWrite の無い Transparent にすれば、透明な四角は深度を書かない。作者の VRM の髪と下着の 3000 は、MToon の TransparentWithZWrite の範囲（2501〜2550、MToon の Utils.cs）の外なので、範囲に入れる。この順は、作者の VRChat 用の lilToon のマテリアル（髪と下着 2450、記号 3000）と同じ。MToon.asmdef は autoReferenced: false で、asmdef の無いコード（Assembly-CSharp）からは参照できない。Managed Stripping Level は設定しておらず、IL2CPP の既定の Minimal で、Unity の文書（managed-code-stripping/configure）のとおり「Unity doesn't remove any user-written code」なので、asmdef に移したコードも削られない。採らなかった案と理由: 記号を Cutout にすると、湯気（emotion_yuge）が硬い白い粒になり、Tear の半透明の涙が消える。描く順を変えずに記号を Transparent にするだけでは、Angry の記号を髪が上から塗る。 |

## ChatdollKit に重ねている所

ChatdollKit（v0.8.16、app/Assets/ChatdollKit/VENDOR.md）は改変せずに写し、挙動を変えたい所は、公開の delegate に前の処理を残したまま重ねるか、継承で差し替えている。ChatdollKit を上げるときは、次の所の元の挙動が変わっていないかを見直す。直っていれば外し、変わっていれば二重に効かないかを見る。

| 重ねているクラス | 重ねる先 | 何への対処か | 上げるときに見る所 |
|---|---|---|---|
| AvatarGestures | DialogProcessor.OnEndAsync | 会話の終わりに ModelController.StartIdling を呼び、身振りを待機に戻す。ModelController.AnimatedSay は、話し終えたあと、動いている身振りの残りの長さだけ待ってから待機に戻すので、感情の姿勢が聞き取りに戻ったあとも続いた | AnimatedSay の待機への戻り方。AIAvatar が Awake で入れる OnEndAsync |
| AvatarGestures | LLMContentProcessor.HandleSplittedText | 返答のストリームでタグだけが先に届くと、LLMContentProcessor が声の無い項目に切り分け、AIAvatar がその項目に StartIdlingOnEnd を立てるので、身振りが動き出す前に待機で上書きされた。声の無い項目では StartIdlingOnEnd を下ろす。あわせて、出した身振りと表情の名前をログに出す | LLMContentProcessor の文の切り分けと、AIAvatar が StartIdlingOnEnd を立てる条件 |
| CompanionScreen | DialogProcessor.OnErrorAsync | 返事を受け取れなかったことを画面に出す。AIAvatar が Awake で入れる、エラーのときに声と表情を返す既定の処理は残す | AIAvatar の Awake の OnErrorAsync |
| ReportingSpeechSynthesizer | AIAvatarKitSpeechSynthesizer を継承し、DownloadAudioClipAsync(text, parameters, token) と GetCacheKey を差し替える | 基底は POST /synthesize の失敗を LogError に出して null を返すだけで OnErrorAsync に届かないので、失敗を画面に出す。また基底は [face:名前]（parameters["style"]）を送らないので、要求の本文を組み直して style_info を足し、送信は基底の DownloadAudioClipAsync(url, data, headers, token) に任せる。選んだ声の ID も style_info の voice に足す。基底の SpeechSynthesizerBase は合成した音声を文と parameters で覚えて使い回し、声の ID がそこに入らないので、GetCacheKey で覚える名前に声の ID を足す | 基底の要求の本文（text、language）と、空の文の判定。この 2 つは写しているので、基底が変わっても気づけない。SpeechSynthesizerBase.GetCacheKey の形（いまは文と parameters の JSON のハッシュ） |
| SentryFilter | Sentry の SetBeforeSend（ChatdollKit の LogError の文を前方一致で見る） | 止めたときの取り消しを ChatdollKit が catch して LogError に出し、Sentry のエラーになる。次の 2 つの文で始まるイベントを送らない。"Error at Say: The operation was canceled."（SpeechController.cs の Say の catch）と、"Error occured while processing AIAvatarKit text-to-speech: System.OperationCanceledException"（AIAvatarKitSpeechSynthesizer.cs の DownloadAudioClipAsync の catch） | 2 つの catch の LogError の文。文が変わると前方一致に当たらず、取り消しのたびに Sentry のエラーに戻る。取り消しが TaskCanceledException の形で来ても当たらない |
| ConversationContextStore | AIAvatar.GetPayloads と、DialogProcessor.LLMServiceExtensions.OnStreamingEnd（前に入っていた処理は残す） | AIAvatarKitService は context_id をメモリにしか持たず、アプリを開き直すと新しい話になる。成功した返事の llmSession.ContextId を PlayerPrefs に残し、次の起動で、ChatdollKit が context_id を持っていない間だけ、要求の CustomParameters の context_id に付ける。CustomParameters は AIAvatarKitService が付ける context_id を上書きするので、毎回付けると、ChatdollKit の context_id と contextTimeout が効かなくなる。OnStreamingEnd は要求のたびに LLMServiceExtensions から入れ直されるので、そちらに入れる | AIAvatarKitService.StartStreamingAsync で context_id と CustomParameters を要求に入れる順（いまは CustomParameters があと）。GetContextId の contextTimeout の判定。DialogProcessor が OnStreamingEnd を呼ぶ条件（いまは成功した返事だけ）と、SetExtentions |
| SpeechAnalyzerListener | ISpeechListener.StopListening と StartListening（AIAvatar が、要求を受けた時点と対話の終わりに呼ぶ） | 要求を受けた時点では聞き取りを止めず、返答の音声が鳴り始めた時点（SpeechController.AudioSource.isPlaying）で止める。開いている対話の数を数え、0 になったら返答の状態と連結用の文を消去する（上の「後続の発話の連結」） | AIAvatar の OnRequestRecievedAsync と OnEndAsync が StopListening と StartListening を呼ぶ所。DialogProcessor.StartDialogAsync の overwrite と StopDialog の順。SpeechController の PlayOneShot と AudioSource |
| SpeechAnalyzerListener | LLMContentProcessor.ShowContentItemAsync | 声の無い項目（身振りと表情だけ）を表示した件数を数え、連結で取り消した対話で表示していた場合にログを出す。AIAvatar が Awake で設定する処理は残す | AIAvatar の Awake の ShowContentItemAsync |
| SpeechAnalyzerListener | ISpeechListener.ChangeSessionConfig（AIAvatar が Awake と、状態が変わるたびに呼ぶ） | 話し終えたかの値（無音と最短）を、ChatdollKit の作者の値から受け取って Swift に渡す。最長は使わない（上の「発話の区切り」） | AIAvatar の Awake と Update で ChangeSessionConfig を呼ぶ所と引数（conversation と idle の 3 つずつの欄）。RecordingSession が無音・最短・最長をどう使うか |
| FaceBlendShapeSum | VRMFaceExpressionProxy.Update（ChatdollKit）が使う UniVRM の VRMBlendShapeProxy.ImmediatelySetValue | 表情を替える間、VRMFaceExpressionProxy は全部のクリップに ImmediatelySetValue で書き、UniVRM はクリップのモーフを上書きして足し合わせない。モーフを共有するクリップの組（IMERIS で 87 組。作者の表情を足した f89a956 から、ビルド 350 以降）では、並びの後ろのクリップの値が残り、替えた先の表情が描かれなかった（Smile → Joy の eye_joy が 0/100）。LateUpdate で、全クリップのいまの値を VRMBlendShapeProxy の AccumulateValue と Apply（足し合わせて書く）で当て直す。uLipSyncBlendShape（口の母音のモーフ）と VRMBlink（まばたきの Blink）が、どちらも LateUpdate（実行の順 0）であとから書けるよう、実行の順を -100 にする | VRMFaceExpressionProxy.Update が ImmediatelySetValue のままか（足し合わせる形になっていれば外す）。UniVRM の BlendShapeBindingMerger の AccumulateValue と Apply が足し合わせのままか。uLipSyncBlendShape の updateMethod（LateUpdate）と、VRMBlink が Blink を書く所（LateUpdate）と、それぞれの実行の順 |

AvatarGestures.Register は、AvatarBootstrap.Start が 1 回だけ出す AvatarReady から呼ばれる。2 回呼ぶと上の 2 つが重ねがけになるので、アバターを読み直す作りにするときは、Register を 1 回だけ受ける形にする。

## 実機で最初に確認すること

次の 2 点は、ドキュメントからは判断できない。ここで外れると構成が変わるので、[ロードマップ](roadmap.md)のそれが出るフェーズで確認する。

| 確認すること | 外れた場合 | いつ |
|---|---|---|
| Unity が鳴らした音を、iOS のエコー除去が打ち消せるか（自分の声で割り込みが誤発火しないか） | 返答の音声も Swift 側の AVAudioEngine で鳴らし、口パク用の音量だけを Unity に返す（2〜5 日の追加） | 5-2 |
| SRD プラグインが、起動後に ELF-MN1 を抜き差ししても復帰できるか | iOS の外部アクセサリ通知を監視し、自前で接続し直す（1 日程度） | 3 |

## MVP の進め方

別件のコアを混ぜない単位で TestFlight でデプロイして、オーナーが実機で確認してから次を足す。回の切り方の原則と進み具合は [roadmap.md](roadmap.md) にある。
