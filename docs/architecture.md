# 構成

2026-12-13 に決定した、MVP を実装する前の時点での、アプリとバックエンドの役割分担である。図では、色で次の 3 つを区別している。既製品をそのまま使う部分（灰）、既製品を設定だけで使う部分（緑）、自前で実装する部分（青）。

## アプリとバックエンドの分担

アプリの基盤には、ChatdollKit を使う。アプリで自前で実装するのは、次のものである。

- 端末上の音声認識（SpeechAnalyzer）を ChatdollKit に接続するブリッジ
- ELF-MN1 と端末画面の切り替え
- ELF-MN1 の View Space にアバターを収める計算
- ビルド時の VRM インポートと、実行時に UniVRM で読み込んだ VRM を ChatdollKit に渡す数行
- あとから追加した UI（CompanionScreen）、身振りの登録（AvatarGestures）、アバターごとの設定の適用（AvatarProfile）、部屋（RoomFaces）
- ChatdollKit と Sentry の処理を拡張するクラス（後述の「ChatdollKit に重ねている所」）

領域ごとの一覧は、README の「構成」にある。

バックエンドでは、AIAvatarKit の HTTP サーバー（AIAvatarHttpServer）をそのまま起動する。Aniwaffle は、AIAvatarKit の OpenAI 互換の音声合成クラスから利用する。自前で実装するのは、サーバーの起動スクリプト、キャラクター定義、表情を声色に反映するためにその音声合成クラスを継承した数行、および Claude への中継サーバーである。中継サーバーは、Agent SDK を常駐させ、OpenAI 互換のエンドポイント POST /v1/chat/completions で、トークン単位でストリーミングする。claude-code-openai-wrapper は、返答の全文がそろうまで何も返さないため、音声会話では無言の時間が生じる。そのため、使わない。バックエンドは、api と relay（Claude への中継）の 2 つのサービスで構成する。実装と実測値は [backend.md](backend.md) に書いている。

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

音声は、端末上でテキストに変換してから送信する。返答は、文ごとに SSE で受信する。文ごとに合成した音声を受け取り、順に再生するため、全文の生成を待たずに話し始められる。利用者が話しかけると、ChatdollKit の OnBargeIn で再生と生成を停止し、次の発話の処理に移る（Item 47。後述の「返答の処理中と再生中の発話」）。返答の音声が鳴っていない間は、認識の途中結果が 2 文字に達した時点で、鳴っている間は、VAD の発話区間が 0.5 秒続いた時点で停止する。要求を送ったあとも音声認識は止めない（SceneBuilder が、ChatdollKit の MicrophoneMuteBy を None に設定している）。要求の直後に話した後続の発話は、バックエンドの AIAvatarKit が、前の要求の文とつないで LLM に渡す（[backend.md](backend.md)）。

会話履歴は、バックエンドの api が、SQLite に context_id ごとに保存する。api は、問い合わせのたびに、新しい順に 100 行（50 往復）までを relay に送る。relay は、最後のユーザー発言だけを Claude Code に渡す。LLM が見る履歴は、relay がボリューム sessions に保存する Claude Code のセッションである。履歴に有効期限は設定していない（[backend.md](backend.md)）。アプリでは、サーバーが返した context_id を、ChatdollKit の AIAvatarKitService がメモリー上に保持し、10 分間発話が無いと破棄する（contextTimeout 600 秒）。あわせて、ConversationContextStore が、成功した返答の context_id を Unity の PlayerPrefs に保存し、ChatdollKit が context_id を保持していない間の要求に付与する。AIAvatarKitService は、返答を取り消した要求（割り込みと「止める」）の context_id を保持しないが、その間も保存した値を付与する。そのため、アプリを開いたまま 10 分間発話が無くても、アプリを閉じて開き直しても、返答の取り消しが続いても、前の会話の続きになる（保存した値は、経過時間を確認せずに付与するため）。アプリの操作で新しい会話を始める方法は無い。サーバーに無い context_id を付与した場合（ボリュームを再作成した場合など）は、サーバーが新しい context_id を返し、保存した値もそれで上書きされる（エラーにはならない）。アプリを再インストールすると PlayerPrefs が消え、新しい会話になる。

オーディオセッション（AVAudioSession）は、マイクを扱う Swift 側（SrdSpeech.swift）の 1 か所で設定する。playAndRecord の既定の出力先は、受話口である。そのため、defaultToSpeaker を指定して、Unity が再生する返答の音声を内蔵スピーカーから出力する。Unity の Player Settings にある Prepare iOS for Recording と Force iOS Speakers when Recording は、Swift の設定と同じ内容（録音あり、スピーカー出力）にそろえている。Unity が自分でセッションを設定し直すときに、Swift の設定と食い違わないようにするためである。設定を決めるのは、あくまで Swift 側である。

AVAudioSession の設定か有効化（setCategory か setActive(true)）に失敗しても、音声認識を停止したままにしない。アプリがフォアグラウンドにいる間に、再設定と再有効化を試みる。

- **起動直後**: 失敗しても run を抜けず、通知の登録と 250ms ごとの確認に進む。実際に起きた例は Sentry の SRDCOMPANION-APP-7（ビルド 368、setActive が 561015905 で失敗）。
- **再有効化のタイミング**: フォアグラウンドに戻ったとき（didBecomeActive）と、フォアグラウンドにいて割り込み中でなければ、250ms ごとの確認のたびに、setCategory と setActive を呼び直す。回数や時間で打ち切らない。
- **カテゴリが変わっていた場合**: エンジンが止まっていて、カテゴリが playAndRecord でなければ、エンジンを付け直す前に setCategory を呼び直す（Item 58）。ビルド 460 では、バックグラウンドから戻った時点でカテゴリが Ambient（入力なし）になっていて、エンジンを始められなかった。Ambient に変えたのはこのアプリのコードではなく、Unity か iOS かは分かっていない。エンジンが動いている間は呼ばない。mode は比べない（voice processing を有効にすると、mode が VoiceChat になるため）。回数や時間で打ち切らない。
- **割り込み**: Apple の文書「Handling audio interruptions」（https://developer.apple.com/documentation/avfaudio/handling-audio-interruptions）の手順に合わせる。
  - began では再有効化しない（文書の例:「An interruption began. Update the UI as necessary.」）。割り込み中は、250ms ごとの確認でも setActive を呼ばない。
  - ended では、InterruptionOptions の shouldResume の有無にかかわらず再有効化する。このアプリは、利用者の操作なしに音声認識を続ける。Apple の文書は、shouldResume について「Apps that don't require user input to begin audio playback (such as games) can ignore this flag and resume playback when an interruption ends.」と書いている（https://developer.apple.com/documentation/avfaudio/avaudiosession/interruptionoptions/shouldresume）。再有効化に失敗したら、250ms ごとの確認でリトライする。
  - プロセスのサスペンドでセッションが非アクティブになったことを示す通知（began で AVAudioSessionInterruptionWasSuspendedKey が true）は、割り込み中として扱わない。フォアグラウンドにいれば、その場で再有効化する。この通知は、アプリの再開後に遅れて来る（interruptionNotification の文書）。フォアグラウンドに戻ったあとに来ることがあり、割り込み中として扱うと、次にフォアグラウンドに戻るまで音声認識が止まる。この扱いは Apple の文書に書かれていない（未確定）。
- **残っている制約**: ended が来なかった割り込みは、次の didBecomeActive で終わったとみなして再有効化する。Apple の文書「Handling audio interruptions」は、legacy の割り込みの通知について、システムが end を通知できない場合がある（「the system can't deliver an end event」）と書いている。
  - 発生条件: 割り込みの ended が通知されず、アプリがフォアグラウンドにいたままのとき。
  - 利用者から見た動作: 割り込みが終わっても、アプリを一度バックグラウンドに移して戻すまで、アバターは話しかけに反応しない。
  - こちらで決めた秒数で割り込みの終了を推定する処理は追加しない。
- **前提**: フォアグラウンドに戻ったあとに呼び直せば成功する、とは Apple の文書に書かれていない（未確定）。文書に書かれているのは失敗の条件だけである。
  - setActive(_:options:): 優先度の高いセッション（通話など）があり、どちらも mix しないとき。
  - AVAudioSession.ErrorCode.cannotStartPlaying:「in the background and using a category that doesn't allow background audio」のとき。このアプリは UIBackgroundModes に audio を設定していない（ProjectConfig.cs:73 が追加するのは ExternalAccessoryCommunication だけ）。
- **ログ**: 設定か有効化に失敗した理由が変わったときと、再有効化できたときに 1 行ずつ出す。割り込みの開始と終了（shouldResume の有無）も 1 行ずつ出す。
- **画面**: 「声を聞き取れませんでした」の表示は、再有効化できても、利用者が次に発言するまで消えない（CompanionState.ErrorMessage を消すのは AddUserMessage だけ）。

発話の区切り（話し終えたと判断して、文を ChatdollKit に渡す時点）は、次のように決める。値には、ChatdollKit の AIAvatar が持つ設定を、既定値のまま使う（後述の「無音時間の値」）。

- **値のリファレンス**: ChatdollKit の AIAvatar が、会話の状態ごとに ISpeechListener.ChangeSessionConfig で渡す、2 つの値を使う。録音を停止するまでの無音時間（silenceDurationThreshold）と、認識に渡す最短の録音時間（minRecordingDuration）である。
  - AIAvatar は、Awake で、待機中の値（idleSilenceDurationThreshold、idleMinRecordingDuration）を渡す（AIAvatar.cs:302）。
  - 状態が変わるたびに、会話中（Conversation）であれば会話中の値（conversationSilenceDurationThreshold、conversationMinRecordingDuration）を、それ以外であれば待機中の値を渡す（AIAvatar.cs:373、381）。
  - SceneBuilder は、無音時間も最短の録音時間も設定しない。AIAvatar の既定値（無音時間は会話中 0.4 秒、待機中 0.3 秒。最短の録音時間は会話中 0.3 秒、待機中 0.2 秒）のまま使う。
  - SpeechAnalyzerListener は、受け取った値をログに 1 行出力し、Swift（SrdSpeech_SetTurnConfig）に渡す。値を受け取るまでは、発話を区切らない。
- **無音時間の値**: AIAvatar の既定値（会話中 0.4 秒、待機中 0.3 秒）を使う（Item 47）。この値は、ChatdollKit の RecordingSession と同じく、音で測った無音の長さに対する値である。VAD（後述の「VAD による区切り」）の最短の無音に、そのまま渡す。
  - 経緯（事実）: VAD を使う前は、無音を認識結果の語の終わりから測っていた。そのため、既定値では、結果の遅れで話している途中に区切られた（ビルド 383 と 392 の 12 月 15 日のログで、carry が 20 回）。そこで、この変更（Item 47）の前は、会話中と待機中の両方を 0.8 秒にしていた（b264756）。
  - 0.8 秒をやめた理由: VAD が発話を検出している間は、checkTurn で区切らない。結果の遅れで無音に見えても、話している途中では区切らないので、0.8 秒で遅れを避ける必要が無くなった。
  - 残るリスク（仮説）: 次の 3 つは、無音時間に AIAvatar の既定値を使い、値を自分で決めない設計から生じる。設計として、そのまま採用している。
    - M1: VAD は、語に関係なく、最短の無音（会話中 0.4 秒、待機中 0.3 秒）で発話区間の終わりを返す。声の確率が neg_threshold（0.35）以下の区間がその長さ続くと、文の途中でも区切る。VAD を使う前の main では、語の終わりから 0.8 秒で、carry の判断もあったので、0.4〜0.8 秒の間では区切らなかった。
    - M2: モデルのファイルが無く VAD を作れない場合は、VAD が発話を検出しないので、checkTurn だけが 0.8 秒（「VAD による区切り」の「VAD が検出しない発話」）で区切る。VAD を追加する前の main と同じ値である。
    - M3: VAD が発話を検出し続ける間（利用者以外の声や、確率が 0.35〜0.5 の音が続く間）は、checkTurn が成り立たず、VAD が区間の終わりを返すまで区切らない。区間の長さが「20 秒 − 0.072 秒 − 最短の発話」に達すると、sherpa-onnx はしきい値を 0.90、最短の無音を 0.1 秒に替える。そのため、最悪の場合は約 20 秒、main より遅く区切る。
- **最長は使わない**: 3 つ目の値である最長の録音時間（maxRecordingDuration。会話中 10 秒、待機中 3 秒）は使わない。ChatdollKit の RecordingSession は、最長を超えた録音を、認識せずに破棄する。このアプリは、認識を継続して途中結果を出力する実装である。待機中の 3 秒を適用すると、それより長い発話を破棄することになる。
- **無音の測り方**: 区切る条件（後述の「VAD による区切り」）ごとに、測り方が違う。
  - (a) VAD で区切る場合は、sherpa-onnx の VAD が、16000Hz に変換したあとの音声から、512 サンプルごとに声の確率を求めて測る。
  - (b) checkTurn で区切る場合は、結果を受信した時刻ではなく、SpeechAnalyzer の時間軸上で、最後の語が終わってから続いた無音の長さで測る。次の 3 つは、(b) の測り方の説明である。
    - 最後の語の終わりには、結果の audioTimeRange（語ごとの時刻）の終わりの最大値を使う。audioTimeRange が無ければ、結果の range の終わりを使う（テキストが空でない結果だけ）。
    - volatile の結果に audioTimeRange が付くかどうかは、Apple の文書にもサンプルにも書かれていない（サンプルが時刻を読むのは、確定した文だけである）。そのため、両方の方法を実装し、どちらで取得したかの件数をログに出力する。
    - range の終わりが、語のあとの無音まで含んでいる場合は、無音を実際より短く数えることになる。したがって、誤差は区切りが遅れる方向に出て、早く区切る方向には出ない（仮説）。
- **区切り**: 次のどちらかで、SpeechAnalyzer の入力ストリームを閉じ、finalizeAndFinishThroughEndOfInput() で終了する。どちらも、2 つの結果ストリームが終了するのを待ってから区切る。区切りの位置は、どちらも、その SpeechAnalyzer に渡し終えた音声の終わり（pipelineFedEnd）である。
  - (a) VAD が発話区間の終わりを返したとき。250ms ごとの確認を待たず、音声を渡す処理（feed）の中で呼ぶ。
  - (b) 250ms ごとの確認（checkTurn）で、次の 3 つがそろったとき。無音が (b) の無音時間に達した。VAD が発話を検出していない。carry のあとに、新しい SpeechAnalyzer の最初の結果を待っている最中ではない。(b) の無音時間は、その発話で VAD が開始を返していれば ChatdollKit の無音時間、返していなければ 0.8 秒である（「VAD による区切り」）。その位置で終了し、確定結果で無音をもう一度測ってから区切る。
  - 結果ストリームの終了を、区切りの位置までの確定結果をすべて読み終えた合図とする。文書の finish(after:) には「At the return of this method, the modules' result streams will have ended … the application can read any results the modules have already published」とある。結果を読む Task の for try await を抜けた時点で、出力された結果はすべて読み終えている。区切りを始めてから 2.0 秒たっても終了しなければ、その SpeechAnalyzer を手放す（後述の「区切りで終了が戻らないとき」）。
  - finalize(through:) だけでは、合図にならない。文書は、メソッドから戻った時点で結果は出力されているが「the application may not have consumed them from the results stream yet」としている。また、確定結果だけを出力する SpeechTranscriber が、区切りの位置以上の resultsFinalizationTime を持つ結果を出力することも、保証していない。
  - 終了には、finalizeAndFinish(through:) ではなく、入力ストリームを閉じてから finalizeAndFinishThroughEndOfInput() を使う。文書は「This method waits until the input sequence has been terminated and fully consumed, then finalizes like finalize(through:) and finishes analysis like finish(after:)」「This method is primarily useful for autonomous analysis started via one of the start methods」としている。SpeechPipeline は start(inputSequence:) で解析を始めているので、この用途に当たる。Apple のサンプル（Bringing advanced speech-to-text capabilities to your app）の SpokenWordTranscriber.finishTranscribing も、入力ストリームを閉じてから、このメソッドを呼ぶ。finalizeAndFinish(through:) は、SpeechAnalyzer がまだ消費していない位置を渡されると待つ（文書の finalize(through:): If the analyzer hasn't already consumed that audio …, the method waits）。ビルド 448 では、渡していない位置を渡したと考えられる区切りで、447 秒以上戻らず、音声認識が止まった（Item 58。原因は仮説）。閉じた入力の終わりで確定させれば、アプリが位置を計算しないので、この状態にならない。
  - 区切りの位置を、変換し終えた音声の終わり（framePosition）ではなく、渡し終えた音声の終わりにするのは、finalizeAndFinishThroughEndOfInput() が確定させる範囲と一致させるためである。返答の音声が鳴っておらず、音声認識をしている間は、feed がロックの中で 2 つの位置を同じ値に進めるので、通常の区切りでは位置は変わらない。値が違うのは、直前のバッファーを渡していない場合（返答の再生中、音声認識の停止中）だけである。区切りの位置と framePosition の差を、区切りを始める行に出力する。
  - (b) で区切った場合に、終了した SpeechAnalyzer で結果を確定させたとき、区切りの位置の手前に語があった場合（認識の遅れで、無音と判断していた場合）は、送信しない。受け取った確定結果を、次の SpeechAnalyzer の結果と連結する（carry）。(a) で区切った場合は、この判断をしない。
  - 確定したテキストが無ければ、送信しない（その範囲に認識できる音声が無かった、という SpeechTranscriber の結果に従う）。送信しなかった理由は、ログに出力する。
  - SpeechTranscriber にも SpeechDetector にも、発話の終了を通知する API が無い（SpeechDetector の結果について、文書には「currently only support error handling from the VAD model」とある）。
  - 発話の長さ（確定結果だけを出力する SpeechTranscriber の確定結果の、最初の語の始まりから最後の語の終わりまで）が最短の録音時間に満たなければ、RecordingSession と同じく、ChatdollKit に渡さない。volatile を出力する SpeechTranscriber の結果は、長さに使わない。volatile の結果の audioTimeRange は、SpeechAnalyzer に渡した音声の先頭から現在の位置までの 1 語になり、前の区切りからの無音を長さに含めるためである（Item 66。ビルド 463 で、0.30 秒の発話を 11516.34 秒と数えた）。
- **送る文**: 確定結果だけを出力する SpeechTranscriber の確定結果を、発話ごとに連結して 1 回送信する。
  - volatile を出力する SpeechTranscriber の結果は、画面に表示する途中結果と、割り込みにだけ使う。
  - SpeechTranscriber を 2 つにしているのは、Apple の文書に従ったためである。文書は、volatile を出力する module は、内容が変わらないまま確定した範囲については、確定結果を出力し直さないことがあるとしている。そのうえで、確定結果だけを出力する 2 つ目の module を作る構成を示している。
  - 確定結果だけを出力する SpeechTranscriber にも、fastResults を指定している。表示用の SpeechTranscriber と設定をそろえ、SpeechTranscriber の文書の「Several transcriber instances can share the same backing engine instances and models, so long as the transcribers are configured similarly」に合わせるためである。ただし、どの設定がそろっていれば共有されるかは、文書に書かれていない。fastResults は、文書に「yielding faster but also less accurate results」とあり、送信する文の精度を下げるおそれがある。fastResults を外した場合に、確定結果が届くまでの時間がどうなるかは、分かっていない。そのため、現在は指定したままにしている。実機のログで、finalize にかかる時間とテキストの誤りを確認してから、外すかどうかを比較する候補とする。
- **区切りのあと**: 区切りごとに、前の SpeechAnalyzer、2 つの SpeechTranscriber、結果を読む Task、入力ストリームを解放する。そのあとで、次の発話用に、新しい SpeechAnalyzer と 2 つの SpeechTranscriber を生成する。終了したが解放していない SpeechAnalyzer が、同時に実行できる解析の数（文書: The system normally limits simultaneous analyses …）に数えられるかどうかが、文書に書かれていないためである。例外は、区切りの終了が 2.0 秒で戻らずに手放す場合と、新しい SpeechAnalyzer の準備か cancelAndFinishNow が 2.0 秒で戻らずに 2 つ目の試行を並べる場合で、戻らない SpeechAnalyzer を解放できないまま、新しい SpeechAnalyzer を生成する（後述の「区切りで終了が戻らないとき」と「SpeechAnalyzer の準備が戻らないとき」）。
  - SpeechAnalyzer が無い間（区切りのあと、区切り以外の理由で終了したあと、新しい SpeechAnalyzer の生成をリトライしている間）に入力された音声は、変換後のデータのまま、順にバッファーにためる。そして、新しい SpeechAnalyzer に最初に渡す。時間や量を理由に破棄することはしない。破棄すると、次の発話の先頭が欠けるためである。破棄するのは、音声認識を停止したとき（ミュート、試聴）だけである。このとき、それまでためていた音声を破棄し、その秒数を、音声認識を再開するときの discarded の行に出力する。返答の音声が鳴っている間の音声は、ためずに SpeechAnalyzer に渡さない（「返答の間」）。
  - SpeechAnalyzer の時間軸は、SpeechAnalyzer ごとに 0 から始める。最初の入力を 0 以外の bufferStartTime で始めてよいとは、文書に書かれていないためである（AnalyzerInput: 「or at time-code zero if there is no previous buffer」）。これとは別に、複数の SpeechAnalyzer にまたがって連続する、全体の時間軸（変換後のフレーム数で数える）を持つ。その SpeechAnalyzer に最初に渡した音声の位置を加算して、結果の時刻を全体の時間軸に変換する。区切りの位置、最後の語の終わり、無音時間は、全体の時間軸で数える。
  - 区切りが早すぎた場合も、続きの音声は、新しい SpeechAnalyzer で次の発話として認識され、破棄されない。
  - **次の発話で欠けた冒頭を渡し直す**: 区切りの候補にした時点で、最後の語が終わったあとの音声は、前の SpeechAnalyzer にだけ渡している。次の発話がその間に始まっていると、前の SpeechAnalyzer は、語の途中で切れたその冒頭を認識しない。新しい SpeechAnalyzer には区切りの位置より後の音声しか渡らないため、冒頭が欠けていた（ビルド 383 の Sentry のログで、区切りの直後に始まった発話 5 回が、すべて「区切ってから 0.00 秒で次の発話が始まった」だった）。
    - SpeechAnalyzer に渡した音声を、変換後のデータのまま保持する。区切って送るとき（確定を送る、確定が空、最短に満たない）は、保持した音声のうち、最後の語が終わる位置から後を、ためた音声より先に、新しい SpeechAnalyzer に渡す。語が 1 つも無い区間を (a) で区切った場合は、VAD が返した区間の終わりから後を渡す。渡し直す起点を含むバッファーは、その位置で分けて、後ろの部分だけを渡す。丸ごと渡すと、前半の語尾（最大で 1 バッファー分）が新しい SpeechAnalyzer にも渡り、後半の先頭に重複しうるためである。新しい SpeechAnalyzer の時刻 0 は、渡し直す起点（最後の語が終わる位置か、語の無い区間を (a) で区切った場合は VAD が返した区間の終わり）になる。結果の時刻には、その位置を加算するので、全体の時間軸との対応は変わらない。結果を受け取る範囲の下限（boundary）も、その位置にする。
    - 区切りで finalizeAndFinishThroughEndOfInput() が例外を投げた場合は、2.0 秒で手放す場合と同じ規則で、「続ける」か「送って終える」かを選ぶ（後述の「区切りで SpeechAnalyzer を失ったとき」）。「送って終える」を選んだ場合だけ、保持した音声を新しい SpeechAnalyzer に渡し直さずに破棄し、本文用で確定していない語は失われる。
    - 区切らずに次の SpeechAnalyzer の結果とつなぐとき（(b) で、無音が足りなかった）は、渡し直さない。前の SpeechAnalyzer がその範囲の確定を出しているためである。
    - 保持した音声を破棄する位置は、Apple の文書に定義のある値だけで決める。1 つ目は、本文用の SpeechTranscriber が出した確定結果で、最後に認識された語が終わる位置である（volatile の語の終わりは、次の volatile で前に戻ることがあるので使わない。表示用の確定結果の語の終わりも使わない。送信する文は本文用の確定結果だけで作り、SpeechAnalyzer を手放したときに、本文用で確定していない音声を渡し直すためである）。2 つ目は、いまの発話で語がまだ無い間の、本文用の SpeechTranscriber の resultsFinalizationTime である（文書:「The audio input time up to which results from this module have been finalized」。その位置より前に、今後認識される語の終わりは来ない）。3 つ目は、語が無く VAD が発話を検出していない間の、変換し終えた位置（framePosition）から vadMaxSpeechSeconds（20 秒）前の位置である（Item 50）。framePosition は、返答の再生中に SpeechAnalyzer に渡さなかった音声も数える。
    - 無音の間に resultsFinalizationTime が進むかは、文書に書かれていない。ビルド 414 では、聞き取りを再開してから 80 分の間、SpeechTranscriber が結果を 1 件も出さず、保持した音声が 4,827.5 秒（約 154MB。16 kHz・1ch・Int16 で 1 秒あたり 32 KB）まで増えた。保持した音声を空にするのは、音声認識の停止（ミュート、試聴。Item 47 より前は、AIAvatar が要求を受けた時点も含んでいた）、区切り以外の理由で SpeechAnalyzer が終了したとき、区切りで SpeechAnalyzer を失って「送って終える」を選んだとき（後述）、メモリ不足の通知を受けたとき（後述）である。区切りで送るとき（確定を送る、確定が空、最短に満たない）と、区切りで SpeechAnalyzer を失って「続ける」を選んだとき（後述）は、保持を、新しい SpeechAnalyzer に渡し直す音声だけに置き換える。音声の形式が変わったときは、前の形式の保持を破棄し、新しい SpeechAnalyzer に渡した音声だけを保持する。バックグラウンドへの移行では空にしない。実機のログで、保持している秒数と、resultsFinalizationTime で破棄した位置を確認する。
    - そこで、語が無く VAD が発話を検出していない間は、変換し終えた位置（framePosition）から vadMaxSpeechSeconds（20 秒。sherpa-onnx が最長の発話に使う既定値）より古い保持を破棄する。破棄の対象は、語が 1 件も出ず、VAD も発話を検出していない状態で、変換し終えた位置から 20 秒より古くなった音声だけである。語が出ている発話の音声は、対象にならない。20 秒は実測ではなく、sherpa-onnx の VAD の設定値（maxSpeechDuration）である。この値が掛かるのは、VAD が検出した区間だけで、VAD が検出しない発話には掛からない（ELF-MN1 の経路では、ビルド 414 の 6 件中 3 件で、VAD が発話を検出していない）。実測の根拠は、ビルド 383〜414 で区切った 30 件のうち、区切った位置から渡し直しの起点までが最大 6.68 秒だったことである。語があるか、VAD が発話を検出している間は、この上限で破棄しないので、区切りと送信までの秒は変わらない。保持は、無音の間は最大 20 秒（約 0.64MB）になる。
    - 発話の途中では保持に上限が無いので、iOS がメモリ不足を通知したとき（UIApplication.didReceiveMemoryWarningNotification）にも、保持した音声を破棄し、破棄した秒数をログに出力する。保持した音声は、マイクのスレッドと区切りの処理からも、ロックの中だけで読み書きするので、通知の処理もロックを取ってから破棄する。
    - **制約**: メモリ不足の通知で破棄すると、その直後の区切りでは、次の発話の冒頭を渡し直せない場合がある。破棄した範囲に、最後の語が終わったあとの音声が含まれていた場合である。このとき冒頭は、ビルド 383 までと同じく欠ける。
  - SpeechAnalyzer.Options（priority と modelRetention）は指定せず、既定のまま生成する。新しい SpeechAnalyzer が音声を受け付けられるようになるまでの時間は、ログに出力する。モデルを保持する modelRetention（lingering、processLifetime）は、その時間を確認してから比較する候補とする。
- **返答の間**: 返答の音声が鳴っている間（ChatdollKit の SpeechController が返答の音声を鳴らす AudioSource の isPlaying が true の間）の音声は、SpeechAnalyzer に渡さない（Item 47）。AIAvatarKit の AIAvatarClientBase の `cancel_echo`（既定値 True）と同じ条件である（aiavatar/adapter/client.py の send_microphone_worker は、`audio_player.is_playing` の間、マイクの音声を渡さない）。鳴り終えたら、bufferStartTime で時刻を進めて渡す。音声認識の停止（ミュート、試聴）と違い、区切る前の発話は破棄しない。ただし、返答を止める割り込みのときと、文の境目で発話区間の途中だったときは、鳴っている間の音声も渡す（下の「返答を止める割り込み（Item 36）」）。
  - 鳴り始めた時点で発話の途中だった場合は、その発話を続ける。鳴っている間に VAD が発話区間の終わりを返したら、(a) と同じく区切る。区切る位置は、鳴っていない間と同じく、SpeechAnalyzer に渡し終えた位置である。
  - (b) の checkTurn は、鳴っている間は判断しない。最後の語の終わりからの無音には、鳴っていて渡さなかった区間を数えない。AIAvatarKit の VAD は、cancel_echo で渡されなかった間の音声を無音に数えないので、それに合わせる。obsCheck の行に、その秒を出力する。返答を止める割り込みなどで渡した区間は、渡さなかった区間から外すので、鳴っていない間と同じく数える。
  - VAD には、鳴っている間も音声を渡す。返答の再生中の割り込みに使うためである（「返答の処理中と再生中の発話」）。
  - 返答を止める割り込み（Item 36）: 鳴っている間に渡さなかった音声は、最大 20 秒（vadMaxSpeechSeconds）保持する。ChatdollKit の SpeechController.Say は文ごとに鳴らすので、保持は文を鳴らし始めるときと鳴らし終わるときに空にする。ミュートと試し聞きで聞き取りを止めたときにも空にする。鳴っている間に VAD の条件で OnBargeIn を呼び、AIAvatar が返答を止める条件（StopResponseOnBargeIn が true、Mode が Conversation 以上、DialogProcessor.Status が Responding。ChatdollKit v0.8.16 の AIAvatar.OnBargeIn と同じ値）に当たれば、SpeechAnalyzerListener が SrdSpeech_BargeIn を呼ぶ。SrdSpeech.swift は、保持した音声のうち、発話区間を数え始めた位置から遡った位置より後を SpeechAnalyzer に渡し、返答が鳴り終わるまでも新しい音声を渡す。遡る秒は、sherpa-onnx が開始を返すまでの遅れ（ChatdollKit の最短の録音時間と 2 窓分）に、ChatdollKit の SpeechListenerBase の MaxPrerollDuration の既定値 0.2 秒を足した値である。ChatdollKit の SpeechListenerBase は、割り込んだ録音（RecordingSession）を破棄せず、最後まで認識に使う。それと同じく、割り込んだ発話を送るためである。ビルド 503 では、返答は止まったが、止める前の声を SpeechAnalyzer に渡していなかったので、確定が空になり、要求を送らなかった。
  - 文の境目: 文を鳴らし終わるとき（SrdSpeech_SetReplyPlaying(0)）に VAD が発話区間の中にあれば、保持した音声を、空にする前に SpeechAnalyzer に渡す。渡す範囲は、区間の開始（vadStarts の最後の位置）から同じ秒を遡った位置より後である。文と文の間にマイクから入る音声より先に渡すので、順番は入れ替わらない。これがないと、文 1 を鳴らしている間に話し始め、文 2 を鳴らしている間に割り込んだとき、文 1 の間に話した声が失われる（ad8ce21 のレビュー）。VAD の状態は、lock と vadLock を同時に取らないよう、lock を取る前に vadLock の中で読む（feed と同じ）。
  - **制約**: 文が鳴り終わる直前（最短の発話と 2 窓分、会話中の設定で約 0.37 秒）より後に話し始めた場合は、文が鳴り終わる時点で VAD がまだ開始を返していない。そのため、文の境目では保持を渡さずに空にし、その文の再生中に話した頭（約 0.37 秒以下）を SpeechAnalyzer に渡さない。VAD が開始を返していない音声を渡すと、返答の声を渡すことになるため、この欠落は残す。
  - 渡した区間は withheld から外す。checkTurn の無音と、VAD の開始の数え方は、鳴っていない間と同じになる。外すのは渡した区間だけなので、それより前に返答の声で VAD が返した開始は、いままでどおり数えない。
  - **制約**: 渡す音声には、返答の声がマイクに戻った音も入る。SpeechAnalyzer がその一部を文字にして、要求に混ぜる可能性がある。混ざる文字数は、実機のログ（turn の文字数）で確認する。
- **区切りで終了が戻らないとき**: 区切りを始めてから 2.0 秒たっても、finalizeAndFinishThroughEndOfInput() か、結果を読む Task が戻らなければ、その SpeechAnalyzer を手放し、新しい SpeechAnalyzer で音声認識を続ける（Item 58）。判定は 250ms ごとの確認（run のループ）で行うので、手放すのは、区切りを始めてから 2.0〜2.25 秒後である。戻らない場合に、利用者が操作するまで音声認識が止まらないようにするためである。2.0 秒は独自に決めた値で、Apple の文書に、戻るまでの時間の値は無い。ビルド 414、422、448 で、区切りの API を呼んでから結果ストリームが終了するまでは 31 件で最大 0.16 秒だったので、その 12 倍強にした。
  - 手放したあとの処理は、次の「区切りで SpeechAnalyzer を失ったとき」の規則で選ぶ。区切りの途中で音声認識を切り替えていた場合（ミュート、試聴）は、渡し直さない。
  - 手放した SpeechAnalyzer には cancelAndFinishNow を呼び、戻りを待たない。戻ったら、かかった秒をログに 1 行出力する。手放した SpeechAnalyzer があとで出した結果は、いまの発話に使わない。その finish があとで戻っても、ログを 1 行出力するだけである。
  - 手放したが finish がまだ戻っていない SpeechAnalyzer の数（abandonedOutstanding）を数え、手放したときと、手放した SpeechAnalyzer の finish が戻ったときの行に出力する。戻らない SpeechAnalyzer を強制的に解放する API は無い（Apple の文書の SpeechAnalyzer の「Finish analysis」:「To end an analysis session, you must use one of the analyzer's finish methods or parameters, or deallocate the analyzer.」）。
  - **制約**: 正常だが遅い終了を 2.0 秒で手放した場合は、本文用で確定していない音声を新しい SpeechAnalyzer で認識し直すので、その区切りの送信が、2.0 秒と新しい SpeechAnalyzer が音声を受け付けられるようになるまでの時間だけ遅れる。手放した SpeechAnalyzer が cancelAndFinishNow でも終了しない場合は、メモリと、同時に実行できる解析の数に残りうる。文書の SpeechAnalyzer の「Manage simultaneous analyses」は、上限を超えた場合について「If you exceed that number, the system throws an SFSpeechError.Code.insufficientResources error.」と書いている。終了したが解放していない SpeechAnalyzer が上限に数えられるかは、文書に無い。手放す回数は、利用者が話し終えたあと、1 つの発話で有限になる（次の項目）。0 にはならない。新しい SpeechAnalyzer の生成に失敗した場合は、「リトライ」の 5 秒おきのリトライで続け、エラーの文字列を error の行に出力する。この場合に音声認識が戻るかは、確認していない。手放す処理は、実機でも macOS でも動作を確認していない。
- **区切りで SpeechAnalyzer を失ったとき**: 区切りで finalizeAndFinishThroughEndOfInput() が例外を投げた場合と、2.0 秒で手放した場合を、「SpeechAnalyzer を失った区切り」として、同じ規則で処理する（Item 58）。SpeechAnalyzer のページで、Apple は、例外が起きたあとに取る処理として「you may wish to terminate the input sequence, or create a new analyzer to continue working on the remaining (and any additional) input」と書いている。SpeechAnalyzer を失ったあと、いつ送るかの値は、文書に無い。そのため、回数や秒の値を足さず、本文用の確定が増えたかだけで判断する。2 つの処理は、1 つの発話で交互に起きうるので、判断に使う変数（lostBodyWordEnd）を 1 つにして共有する。
  - **続ける**: いまの発話で、前に「続ける」を選んでいないか、そのあと、本文用の確定結果で最後の語が終わる位置（bodyWordEnd）が進んだ場合。本文用の確定結果は残し、送らない。保持した音声のうち、本文用の確定結果で最後の語が終わる位置から後（語が無ければ全部）を、ためた音声より先に、新しい SpeechAnalyzer に渡し直す。表示用の確定結果は本文用の確定結果と同じ文にし、volatile は消す（新しい SpeechAnalyzer が出し直す）。返答の音声が鳴っていて渡さなかった音声は、保持にもためた音声にも無いので、渡し直さない。そのときの bodyWordEnd を lostBodyWordEnd に保存する。渡し直した区間は、ほかの区切りと同じく carried に設定し、時刻の重なる語の件数をログに出力する。
  - **送って終える**: 前に「続ける」を選んでいて、そのときと bodyWordEnd が同じ（どちらも無い場合を含む）場合。保持した音声を空にし、resetUtterance を呼ぶ。区切りを始めたあとにためた音声は、新しい SpeechAnalyzer に渡す。本文用で確定していない語は失われる。
  - **送る前の確認**: 正常な区切りは、SpeechAnalyzer を終えて確定させてから、無音が足りるか（.carry）と最短（.short、.empty）を確認して送る。SpeechAnalyzer を失った区切りでも、正常な区切りなら送らない場合に送らないよう、「送って終える」の条件が成り立ったら、次の 3 つを確認する。(1) VAD が発話を検出していない（VAD を作れなかった場合は、検出していないとみなす）。(2) checkTurn で区切りを始めた場合は、最後の語が終わってからの無音が、区切りを始めたときに比べた無音以上である（.carry と同じ規則。VAD で区切りを始めた場合は確認しない）。(1) か (2) に通らなければ「続ける」を選ぶ。(3) 確定が空か、発話の長さ（本文用の確定結果の、最初の語の始まりから最後の語の終わりまで）が ChatdollKit の最短に満たなければ、送らずに発話を終える（.empty、.short と同じ規則）。手放す処理で使うため、区切りを始めるとき（beginFinishing）に、比べた無音、最短、VAD の区間の終わりを保存する。
  - 利用者が話し終えたあとは、SpeechAnalyzer を失うたびに本文用の確定が増えるか、(1) と (2) に通って「送って終える」を選ぶかのどちらかになる。そのため、1 つの発話で SpeechAnalyzer を失う回数は有限になり、渡し直す音声も増え続けない。
  - **制約**: SpeechAnalyzer を失ったので、区切りの位置より手前で確定していなかった語は、(2) で見えない。正常な区切りなら .carry になる発話を、(1) と (2) に通って送る場合がある。VAD が検出しない発話（ELF-MN1 の経路で、ビルド 414 の 6 件中 3 件）では、(1) でも止まらない。逆に、テレビの音声など、VAD が発話を検出し続ける音がある間は、(1) に通らず「続ける」を選び続け、保持した音声が長くなる。1 回目の例外では送らずに「続ける」ので、例外のときの送信は、次の区切りまで遅れる。どちらの処理も、実機でも macOS でも動作を確認していない。
- **区切り以外の理由で結果ストリームが終了したとき**: 結果ストリームが、区切り以外の理由で終了するか失敗した場合は、受け取っていた確定結果を送信し、前の SpeechAnalyzer を解放してから、新しい SpeechAnalyzer で続行する。区切りによる終了とは、フラグで区別する。新しい SpeechAnalyzer を生成するまでの音声は、上と同じくバッファーにため、最初に渡す。
- **リトライ**: SpeechAnalyzer の準備（モデルの取得など）に失敗した場合は、5 秒おきにリトライする。5 秒は独自に決めた値で、Apple の文書に値は無い。リトライの間も、ためた音声は破棄せずに保持し、生成できた SpeechAnalyzer に最初に渡す。ためている音声の秒数は、リトライのたびにログに出力する。
- **SpeechAnalyzer の準備が戻らないとき**: SpeechAnalyzer が無い状態が 2.0 秒続いたら、待っている処理はそのまま待ちながら、2 つ目の試行（SpeechAnalyzer の準備）を並べて始め、先に準備できたほうを使う（Item 58）。待っている処理は、SpeechPipeline.start の中の await（supportedLocale、assetInstallationRequest、bestAvailableAudioFormat、prepareToAnalyze、setVolatileRangeChangedHandler、start）と、準備に失敗した SpeechAnalyzer と区切り以外の理由で終了した SpeechAnalyzer の cancelAndFinishNow である。これらは上限なしで await していたので、戻らない場合に、利用者が操作するまで音声認識が止まり、ログも出力されなかった。
  - 1 つ目の試行は、変更前と同じ API を同じ順に待ち、cancel も手放しもしない。遅いだけの準備なら、変更前と同じく、1 つ目の試行が成功した時点で再開する。手放すと、遅いだけの準備が毎回 2.0 秒を超える状態で、手放し続けて再開しなくなるためである。
  - 1 回の準備（1 回の区切り、起動、区切り以外の理由での終了）で並べる試行は、2 つまでである。準備の回ごとに番号（startRound）を振り、試行が成功して使い始めるたびに進める。番号が違う試行は、あとで戻っても使わず、cancelAndFinishNow を呼んで終える。
  - 判定は、区切りの終了を手放す判定と同じ 250ms ごとの確認（run のループ）で、同じ lock の中で行う。区切りのたびに lock を取る回数と Task の数を増やさないためである。
  - 2.0 秒は独自に決めた値で、Apple の文書に、準備が戻るまでの時間の値は無い。ビルド 383〜448 の Sentry のログで、SpeechAnalyzer が音声を受け付けられるようになるまでの時間は 88 件で中央値 0.05 秒、最大 0.45 秒だったので、その 4 倍強にした。
  - モデルのダウンロード（downloadAndInstall）の間は、2 つ目の試行を始めない。2 つ目も同じモデルを求めるので、並べても早くならないためである。ダウンロードの秒は 2.0 秒に含めず、ダウンロードが終わったのを 250ms ごとの確認で見てから、数え直す。数え直す起点は、実際の終わりより最大 0.25 秒遅れる。
  - アプリの起動時も、SpeechAnalyzer の準備を待たずに、音声のセッションを有効にして 250ms ごとの確認に進む。準備を待つと、戻らない場合に確認のループに入らず、2 つ目の試行も始められないためである。区切りのたびに、セッションが有効な状態で SpeechAnalyzer を作り直しているので、起動時もその順序になる。準備が終わるまでのマイクの音声は、形式が決まる前なので変換されず、SpeechAnalyzer に渡らない（変更前も、準備が終わるまでエンジンを起動していなかった）。
  - 制約: 2 つ目の試行も戻らない場合、SpeechAnalyzer 全体が応答しない場合、ダウンロードが止まった場合は、音声認識は戻らない（変更前と同じ）。2 つの SpeechAnalyzer を同時に準備する間は、端末の負荷が増える。2 つ目の準備が 1 つ目を遅らせるかは、確認していない。使わなかった試行が戻らないまま残ると、準備の回ごとに最大 1 つずつ残る。2 つ目の試行と、使わなかった試行を終える処理は、実機でも macOS でも動作を確認していない。
  - ログ: 準備が戻らない間は、1 秒ごとに、戻っていない API の名前、経過の秒、並べている試行の数（ダウンロード中は進み具合）を出力する。2 つ目の試行を始めたときに 1 行（待っていた処理、経過の秒、ダウンロードの秒、startRound、前の回の試行でまだ戻っていない数、手放したまま戻っていない区切りの終了の数、ProcessInfo.thermalState、os_proc_available_memory の値）を出力する。SpeechAnalyzer が音声を受け付けられるようになった行には、2 つ目の試行を使ったかと、並べていたほかの試行の数を出力する。使わなかった試行が戻ったときにも 1 行出力する。
- **ログ**: 区切るたびに、turnInfo の行を出力する。テキストそのものは出力しない。出力する項目は、次のとおりである。
  - 区切った条件（VAD か checkTurn か）、区切ったときの無音時間と、使用した ChatdollKit の値。
  - 発話の長さ（本文用の確定結果が無ければ「なし」）、語間の無音の最大値、0.5 秒以上の無音の回数。
  - finalizeAndFinishThroughEndOfInput() を呼び出す直前に 1 行（(a) では VAD が返した区間の終わりと区切りの位置、(b) では区切りの位置と無音時間。どちらも、区切りの位置と framePosition の差）、戻ったときに 1 行（かかった時間）、結果を読む Task を抜けたときに 1 行ずつ。戻らない間は、1 秒ごとに「戻っていない。N 秒」を出力する。手放したときに 1 行（待っていた処理、経過の秒、「続ける」なら渡し直す音声の秒、「送って終える」ならそのこと、手放したまま戻っていない SpeechAnalyzer の数）を出力する。同じ行に、止まった原因を調べるための値として、区切りの位置の直前で返答の再生のために渡さなかった区間の終わりと、そこから区切りの位置までに渡した音声の秒と個数、その SpeechAnalyzer に最初に渡した位置、区切りの終了を連続して手放した回数、ProcessInfo.thermalState、os_proc_available_memory の値を出力する。手放した SpeechAnalyzer の cancelAndFinishNow() が戻ったときに 1 行（かかった秒）を出力する。SpeechAnalyzer を失った区切りで、(1) か (2) に通らずに「続ける」を選んだときは、その理由（VAD が発話を検出している、または、最後の語が終わってからの無音と、比べた無音）を同じ行に出力する。
  - 確定結果の件数と文字数。
  - 新しい SpeechAnalyzer が音声を受け付けられるようになるまでの時間と、先に渡した音声の秒数（前の SpeechAnalyzer から渡し直した分と、その間にためた分を分ける）と、保持している音声の秒数。
  - 区切ったときに保持していた音声の秒数と、そのうち渡し直した秒数と開始位置。その発話で語が出る前に、resultsFinalizationTime で保持を破棄した位置。語が出る前の破棄は、発話ごとに最初の 1 回も、その時点で 1 行出力する。vadMaxSpeechSeconds の上限で破棄したときも、発話ごとに最初の 1 回、その時点で 1 行出力する。音声認識を停止したときと再開したとき（discarded の行）には、破棄した保持の秒数を出力する。
  - 最後の語の終わりを、audioTimeRange と range のどちらで取得したかの件数。
  - 区切ってから 3 秒以内に次の発話が始まった場合は、その間隔と回数。区切りが早すぎたことを示す目安になる。渡し直した音声の中で次の発話が始まった場合は、間隔が負の値になる。
  - 本文用の結果を受け取るたびに 1 行（bodyResult）。resultsFinalizationTime、range の始まりと終わり、文字数、受け取った時点の位置を出力する。無音の間に結果が届いて resultsFinalizationTime が進むかは、文書に書かれていないため、この行で確認する。
  - 渡し直した区間について、その区間を解析した SpeechAnalyzer を終えたとき（音声認識を停止したとき、区切り以外の理由で終了したときを含む）に 1 行。新しい SpeechAnalyzer と前の SpeechAnalyzer が、それぞれその区間に出した語の数と文字数、時刻の重なる語の数を出力する。同じ音声を別の SpeechAnalyzer に渡し直したときの扱いは、文書に書かれていないため、この行で確認する。
- **返答までの待ち**: 話し終えてから返答までの待ち時間は、区切る条件ごとに、次の合計になる。新しい SpeechAnalyzer を生成する時間は、どちらにも含まれない（その間の音声はバッファーにため、あとから渡す）。
  - (a) VAD で区切る場合: VAD が発話区間の終わりを返すまでの時間（最短の無音に、ChatdollKit の無音時間を使う）、その音声を含むタップのバッファーが feed に渡るまでの時間、解析を終了する API を呼んでから結果ストリームが終了するまでの時間。声の終わり（32ms ごとの peak が -40 dBFS 以上の区間の終わり）から、VAD が発話区間を確定するまでの秒を、ローカルで計測した。計測には、sherpa-onnx 2.0.4 の Linux 用の C API と silero-vad v6.2.1 を使い、合成音声（声 3 本と、2 本を間でつないだもの）を 512 サンプルずつ渡した。待機中の設定（最短の無音 0.3 秒、最短の発話 0.2 秒）では 26 件で 0.42〜0.47 秒、会話中の設定（0.4 秒、0.3 秒）では 26 件で 0.51〜0.57 秒だった。実機では計測していない。
  - (b) checkTurn で区切る場合: (b) の無音時間（VAD が検出しなかった発話では 0.8 秒）、250ms ごとの確認による遅れ（0.25 秒以内）、解析を終了する API を呼んでから結果ストリームが終了するまでの時間。carry した場合は、carry のあとに最初の結果を待つ上限（1.7 秒）が関わる。VAD が検出しない発話で、話し終えてから送信までの最悪の待ちは、carry した時点で次のように変わる。
    - 話し終えてから 0.8 秒たつ直前に (b) が成り立って carry した場合（確定で話し終えた位置までの語が出て、無音が 0.8 秒に足りない場合）: 約 3.0 秒。内訳は、(b) の無音時間 0.8 秒、この上限 1.7 秒、確認の間隔 0.25 秒、解析を終了する API を呼んでから結果ストリームが終了するまで最大 0.16 秒（ビルド 399）、タップのバッファーで最大約 0.09 秒である。
    - carry したあとに話し終えた場合: 約 2.2 秒。0.8 秒は、上限の 1.7 秒に含まれる。

返答の処理中と再生中の発話（Item 47）: AIAvatar が要求を受けたあとも、音声認識を止めない。後続の発話は、次の要求として送る。

- **MicrophoneMuteBy**: SceneBuilder が None に設定する。AIAvatar は、要求を受けた時点でも対話の終了時でも、`StopListening` と `StartListening` を呼ばない。ChatdollKit の作者のプレハブ（Prefabs/AIAvatar.prefab）の既定値は Mute だが、このアプリは、マイクを Swift の AVAudioEngine が持ち、ChatdollKit の MicrophoneManager には何もしない DummyMicrophoneManager を置いているので、Mute は効かない。Item 47 より前は、StopListener で、要求を受けてから対話の終了まで音声認識を止めていた。そのため、区切ったあとに続けて話した発話は破棄されていた。
- **返答の音声との関係**: ChatdollKit の README の Echo Cancelling は、None を、エコーキャンセルが有効なマイクを前提にした設定としている。ELF-MN1 の経路は voice processing が無効で、ビルド 364〜370 の Sentry のログでは、返答の間の認識結果に確定があった回数が 5 回中 5 回（確定 3〜82 文字）だった（内蔵の経路は 10 回中 5 回、確定 1〜35 文字）。そこで、返答の音声が鳴っている間は、SpeechAnalyzer に音声を渡さない（上の「返答の間」。AIAvatarKit の cancel_echo と同じ条件）。Item 47 より前は、この前提（アバターの音声を認識しないこと）を確認できていなかったので、None を採用していなかった。isPlaying が false になったあとも、出力の遅れの分は返答の音声が鳴り、その音声は SpeechAnalyzer に渡る（ELF-MN1 の経路での秒は未確認）。返答を止める割り込みのときと、文の境目で発話区間の途中だったときは例外で、その発話区間の音声を渡す（Item 36、上の「返答の間」）。
- **割り込み**: SpeechAnalyzerListener が、ChatdollKit の OnBargeIn を呼ぶ。AIAvatar.OnBargeIn は、会話中で DialogProcessor.Status が Responding のときに、StopChatAsync(continueDialog: true) で返答の再生と生成を止める。条件は、ChatdollKit の既定の条件である。BargeInCondition が設定されていれば、それを使う。呼んだら、条件と数値を 1 行ログに出力する（「OnBargeIn を呼んだ」）。この行には、AIAvatar の Mode と DialogProcessor.Status も出力する。SpeechAnalyzerListener は、待機中も発話ごとに OnBargeIn を呼ぶので、返答を止めた呼び出しを、この 2 つの値で区別する。

| 区間 | 条件 | ChatdollKit の出典 |
|---|---|---|
| 返答の音声が鳴っていない間（生成中、文と文の間、待機中） | 表示用の途中経過が 2 文字以上。発話ごとに 1 回（Swift が区切って空の partial を送ったら戻す） | AIAvatarKitStreamSpeechListener の BargeInMinTextLength（既定値 2）。final で戻す |
| 返答の音声が鳴っている間 | sherpa-onnx の VAD の発話区間が、開始から 0.5 秒続いた。区間ごとに 1 回。長さは、Swift の時間軸の位置（vadStart の行の位置から、最後に受け取った出来事の位置まで）で測る。音声認識を再開したあとは、再開した位置より前を数えない（下の「音声認識の停止中の割り込み」） | LiveKit Agents の interruption.min_duration の既定値 0.5 秒（https://docs.livekit.io/reference/agents/turn-handling-options/。Item 36）。ChatdollKit の SpeechListenerBase の BargeInMinDuration（既定値 1.5）から変えた。ビルド 520 で、返答の再生中に VAD が返した区間（1.28 秒）が 1.5 秒に満たず、割り込まなかったため。区間ごとに 1 回は、SpeechListenerBase と同じ |

  Swift は、VAD が発話区間に入ったときに vadStart、出たときに vadEnd の出来事を C# に送る。ChatdollKit の README の「Custom Barge-in Condition」は、この 2 つを、ストリームのリスナーとそれ以外のリスナーの既定の条件としている。返答の音声が鳴っている間は SpeechAnalyzer に渡さず途中経過が出ないので、VAD の発話区間を SpeechListenerBase の録音とみなす。ChatdollKit の README の「Using Silero VAD」の手順でも、SpeechListenerBase の録音は Silero VAD が声と判断した区間で始まる。
- **生成中の後続の発話**: 区切った発話は、AIAvatar.OnSpeechListenerRecognized が DialogProcessor.StartDialogAsync に渡す。StartDialogAsync は、既定の overwrite で進行中の返答を止める。バックエンドの AIAvatarKit は、前の要求から 3.0 秒以内に届いた要求を、前の要求の文とつないで LLM に渡す（[backend.md](backend.md) の merge_request_threshold）。利用者の吹き出しは、発話ごとに表示する（ChatdollKit の README の「Consecutive Request Merging」と同じ）。
- **破棄する発話**: 音声認識の停止中（ミュート中、試聴中）は、Swift が音声を SpeechAnalyzer に渡さない。C# のキューに残っていた発話も ChatdollKit に渡さず、発話ごとに文字数をログに 1 行出力する。
- **音声認識を再開する条件**: ミュート中でなく、試聴の再生中でないこと。この条件は、SpeechAnalyzerListener の 1 か所で判断する。
- **音声認識の停止中の割り込み**（Item 56）: 音声認識の停止中（ミュート中、試聴中）は、SpeechAnalyzerListener が OnBargeIn を呼ばない。途中経過は、Swift が SpeechAnalyzer に音声を渡さないので出ない。VAD は停止中も動き、vadStart と vadEnd を C# に送るので、CheckVadBargeIn が音声認識を再開する条件（ShouldListen）を見て呼ばない。停止中に返答の再生を止める手段は、画面の「止める」のボタンだけである。
  - 停止中に始まった VAD の発話区間が、再開したあとも続く場合は、再開した位置から 0.5 秒で呼ぶ。Swift は、再開するときに、それより前の音声を次の発話に使わない（SrdSpeech.swift の setListening が resetUtterance(boundary:) を呼ぶ）。VAD の経路も、同じく再開した位置より後だけで数える。
  - 再開した位置には、C# が最後に処理した出来事の位置（latestPosition）を使う。Swift が実際に音声認識を再開した位置との差の分だけ、再開の直後の割り込みが早くなる。差は実機で測っていない。
  - 停止中に呼ばなかったことは、ログに出力しない。停止と再開は、SpeechAnalyzerListener が「聞き取りを止めた」「聞き取りに戻した」の行に出力する。VAD の発話区間は、Swift が obsVad の行に出力する。この 2 つを並べて数える。OnBargeIn の行には、数え始めた位置と、区間が始まった位置を出力する。
- **未確認**: ELF-MN1 の経路で、返答の再生中に利用者の声を VAD が検出する率（返答が鳴っていない間も、ビルド 414 の 6 件中 3 件で VAD は開始を返さなかった）。isPlaying が false になったあとの出力の遅れで、返答の音声が SpeechAnalyzer に渡り、返答が止まる回数。どちらも、デプロイのあとに、OnBargeIn の行、obsVad の開始の行、「AudioSource の再生が終わった」の行、partial の行で数える。後続の発話をまとめた回数は、api のログには出力されないので、[backend.md](backend.md) の手順で chat_histories から数える。
- **削除した処理**: ビルド 383〜388 では、返答の音声を再生する前に確定した後続の発話を前の発話と連結して送り直し、利用者の吹き出しを連結後の文に書き換えていた。どちらも ChatdollKit の手段ではなく、根拠を確認しないまま決めたものだったので、削除した。

AVAudioEngine のマイク入力で voice processing（inputNode.setVoiceProcessingEnabled）を有効にするのは、次の 2 つの経路だけである。返答の間も音声認識を続けて割り込みを受け付けるには、返答の音声を iOS のエコーキャンセルで除去する必要があるためである。

| 経路 | 入力 | 出力 | 有効にする理由 |
|---|---|---|---|
| 内蔵 | builtInMic だけ | builtInSpeaker だけ | 5-2 のビルド 1 |
| ELF-MN1 | USBAudio だけ | HDMIOutput だけ | Item 36 の確認。Apple の文書では、この経路で使えるかを確認できていない。有効にすると、iOS が入力を builtInMic に変えるので、無効に戻る（下記） |

ほかの経路（ELF-MN1 以外の USB と HDMI、イヤホン、Bluetooth、受話口）では、有効化を試みない。有効にした経路から別の経路に変わった場合は、経路変更の通知を受けてエンジンを停止し、エンジンを再開する処理（restartEngineIfStopped）の中で voice processing を無効にする。ELF-MN1 の経路で有効にしたあと、出力が HDMIOutput でなくなった場合も、この処理で無効にする。受話口を対象から除いているのは、defaultToSpeaker を指定しており、返答の音声が受話口から出力されるのは意図した経路ではないためである。

ELF-MN1 の経路で voice processing を有効にすると、iOS は、入力を USBAudio から builtInMic（VoiceChat、48000Hz）に変える。ビルド 414 では、有効にした直後にこの経路に変わった。Apple Developer Forums の thread 125457 にも、VoiceProcessingIO を使うと USB の機器が availableInputs と currentRoute から消える、という報告がある（Apple の回答は無い）。Apple の文書（AVAudioSession.Mode.voiceChat）は、voiceChat が使える経路を絞るとだけ書いており、USB を外すとは書いていない。この経路は「有効にした経路から変わった」に当たるので、voice processing を無効にし、ELF-MN1 のマイク（USBAudio）で聞き取る。利用者は、ELF-MN1 に映るキャラクターに向かって話すので、ELF-MN1 を接続している間は、iPad の内蔵マイクでは聞き取らない。そのため、ELF-MN1 の経路では voice processing が無効のままで、入力は voice processing の自動の音量調整を通らない。ビルド 414 では、ELF-MN1 のマイクで拾った声の peak が −34〜−44 dBFS で、雑音との差は約 8 dB だった。

エンジンを再開するたびに、停止しているエンジンに対して voice processing を有効にし、状態（enabled、bypassed）と、オーディオセッションの mode と経路、availableInputs をログに出力する。無効にする規則は 1 つである。次のいずれかに当たる場合に無効にする。有効にできない。有効にするとエンジンを開始できない。有効にしたあと、入力の形式が 0Hz か 0ch のまま 3 秒続く。有効にした経路から変わった。この場合は、voice processing を無効にしてマイクを開始する（導入前と同じ動作）。オーディオセッションの mode が変わっていれば、元の設定に戻す。ログには、enabled=false と理由を出力する。経路の入力か出力が空の間は、有効にも無効にもせず、3 秒も数えない。

無効にした理由は保持し、次の有効化を止める。保持を解除する条件は、経路によって異なる。

| 経路 | 保持を解除する条件 |
|---|---|
| 内蔵 | 機器が抜き差しされる（経路変更の通知の理由が newDeviceAvailable か oldDeviceUnavailable である） |
| ELF-MN1 | 解除しない。アプリを開き直すまで、有効化を試みない |

内蔵の経路で理由を限定しているのは、無効にする操作や、設定を戻す操作そのものが、別の理由による経路変更の通知を発生させることがあるためである。ELF-MN1 の経路では、voice processing を有効にすること自体が経路を変え（mode が voiceChat になると、使える経路が絞られる）、その通知の理由が、抜き差しと同じ値になる可能性がある。その場合に内蔵の経路と同じ規則で解除すると、有効と無効を繰り返す。そのため、ELF-MN1 の経路で有効にする回数は、アプリを開いてから終了するまでに最大 1 回にしている。ELF-MN1 の経路で無効にしたときは、内蔵の経路の理由も保持する。

ELF-MN1 の経路の確認には、次の 2 つの制約がある。

- 有効にしたあと、返答の音声が出力されないか、マイクの入力が無音になり、経路も変わらない場合は、自動では無効に戻らない。無効に戻す規則は、例外、エンジンの開始の失敗、入力の形式、経路の変更だけを見ており、音声が出力されているかも、マイクの入力に音があるかも見ないためである。ログでは、turn の行が出ないことと、replyLevel の最大音量で分かる。この場合は、ELF-MN1 を抜き差しすると経路が変わるので、無効に戻る。アプリを開き直すと、もう一度有効化を試みる。
- ELF-MN1 の経路で有効化を試みるのは、エンジンが停止している状態から開始するときだけである。内蔵の経路で有効にしている途中で ELF-MN1 を接続すると、まず無効に戻し、次にエンジンが停止したとき（フォアグラウンドへの復帰など）まで試さない。ELF-MN1 を接続した状態でアプリを起動しないと、確実には試されない。

無効にする処理（setVoiceProcessingEnabled(false)）が例外を投げた場合は、エンジンを新しく生成する。この処理は、有効にした経路から別の経路に変わった場合（内蔵の経路で有効にしたあとに ELF-MN1 を接続した場合など）に実行される。無効にできないまま、マイクが開始されない状態で終わることを防ぐためである。

3 秒の根拠は、導入前のビルドが Sentry に送信したログ（2026-12-15 までの 30 日間）である。ELF-MN1 の経路にも同じ値を使う（ELF-MN1 の経路での根拠は無い）。フォアグラウンドに復帰してから、または経路が変更されてから、エンジンを再開するまでが 1 秒以内で、「入力の経路を待っている」が 1 件も出力されていなかった。

Unity が再生する音声に効果があるかどうかは、Apple の文書に書かれていないため、実機で確認する（[roadmap.md](roadmap.md) の 5-2）。出力に何も接続していないエンジンを、voice processing を有効にしたまま開始できるかどうかも、実機で分かる（開始できなければ、上の規則によって無効にしてから開始し、理由がログに出力される）。

確認のため、音声認識を再開するとき（ミュートの解除、試聴の終わり）に、ログを 1 行出力する。出力する項目は、次の 3 つである。1 つ目は、停止していた間に届いて破棄した結果の件数と文字数である（停止している間の音声は SpeechAnalyzer に渡さないため、停止する前の音声に対する結果が、遅れて届いたものである）。2 つ目は、停止したときに、まだ区切っていなかった発話の文字数である。3 つ目は、その間の最大音量である。

返答の再生中だけの入力音量も、ログに出力する。SpeechAnalyzerListener は、ChatdollKit の SpeechController が次の文の再生を待つ条件と同じ値（AudioSource.isPlaying）の変化を、毎フレーム確認する。変化したら、「AudioSource の再生が始まった」「終わった」の行を出力する。試し聞きでない間の再生を返答の再生とみなし、SrdSpeech.swift の SrdSpeech_SetReplyPlaying で開始と終了を伝える。SrdSpeech.swift は、その間の音声を SpeechAnalyzer に渡さない（「返答の間」）。また、その間にマイクの入力から得たバッファーについて、peak の最大を dBFS にして、終了時に replyLevel の行（最大音量、再生の秒数、SpeechAnalyzer に渡さなかった音声の秒数、voice processing の状態、経路）を出力する。SpeechController は文ごとに音声を再生する。文と文の間で isPlaying が false になれば、開始と終了の行と replyLevel の行は、文ごとに出力される。ローカルの Unity エディタで確認できたのは、C# が出力する開始と終了の行が、文ごとに出力されることだけである。エディタでは SrdSpeech_SetReplyPlaying を呼ばない（`#if UNITY_IOS && !UNITY_EDITOR`）ので、replyLevel の行は出力されない。replyLevel の行は、実機でしか確認できない。再生中にアプリがバックグラウンドに移ると、Unity の Update が止まるので、前面に戻るまで区間が閉じない。この場合、replyLevel の再生の秒数はバックグラウンドにいた時間を含み、その間にマイクのエンジンが動いていれば、最大音量もその間の入力を含む（仮説。Unity が止まっている間の isPlaying の値は確認していない）。ELF-MN1 の経路で voice processing を有効にした値は、ビルド 392 の 10:33 UTC の 4 件（-26、-19、-33、-19 dB。voice processing が無効で、ELF-MN1 の経路）と並べる。同じビルドの 11:07 UTC の 3 件は、どれも -160 dB（入力の peak が 0）で、基準に含めない。エコーが残っているかを決めるしきい値は置かない。

発話の区切りを決める処理を観測するため、次のログを出力する（Item 46）。区切りの判断、区切りの処理、SpeechAnalyzer に渡す音声は変更しない。どの行にも文字は出さず、文字数だけを出す。

| 行 | 出力する値 | 出力する時点 |
|---|---|---|
| obsLevel | 16000Hz に変換したあとの音声（SpeechAnalyzer に渡す音声と同じ時間軸）を 512 サンプル（32ms）の区間に分け、区間ごとの peak と RMS（dBFS、整数）。行の末尾に、その時点で保持している音声の秒 | 31 区間（約 1 秒）ごとに 1 行。音声認識を停止している間も出力する |
| obsResult | 表示用と本文用の結果ごとに、通し番号、isFinal、range、語の数、最初の語の始まり、最後の語の終わり、文字数、resultsFinalizationTime、語ごとの始まりと終わり | 結果ストリームから結果を読むたび。使うかどうかを判断する前に出力する |
| obsWords | obsResult の語が 64 件を超えたときの、65 件目以降の語ごとの始まりと終わり（64 件ずつ）。obsResult と同じ通し番号を付ける | 64 件を超えた obsResult の直後 |
| obsCheck | 区切りを判断する処理（checkTurn）が見た位置、最後の語の終わり（表示用の確定、表示用の volatile、本文用で別々に）、語の無い長さ、ChatdollKit の無音時間、VAD が発話を検出中か、成り立ったか、(b) の無音時間、その発話で VAD が開始を返した回数、carry したあと最初の結果を待っているか | 発話の途中（最後の語の終わりがある間）の 250ms ごと。成り立たなかった回も出力する |
| obsVolatile | SpeechAnalyzer.setVolatileRangeChangedHandler(_:) の range（全体の時間軸の秒に変換した値）、changedStart、changedEnd | ハンドラーが呼ばれるたび |

- SpeechAnalyzerListener は、error を除く全部の行に、末尾へ 2 つの値を付ける。Swift で emit を呼んだ時刻（systemUptime、ミリ秒）と、その時点までに変換し終えた音声の、時間軸の位置（秒）である。聞き取りを止めている間と、区切りで解析器が替わる間の、解析器に渡していない音声も数える。C# のログの時刻は、メインスレッドに渡ってからの時刻なので、順序はこの 2 つで並べ直す。error の行に付けないのは、Sentry が error の行を issue にまとめるためである。行ごとに違う値を付けると、issue が分かれる。
- 音声を扱うスレッドの負荷: feed は、obsLevel を集計し、行の文字列を作る処理を、lock を外したあとに行う。位置は別の positionLock で守るので、emit は既存の lock を取らない。
- 送る量: 音声認識が動いている間は常に送る（発話の前後だけに絞る処理は実装しない）。obsLevel だけで 1 時間に 3,600 行で、1 日動かし続けると約 86MB と見積もっている（仮説。デプロイ後に Sentry の利用量で確認する）。Sentry のログの枠は月 5GB である。

**VAD による区切り**: 発話の区切りには、sherpa-onnx の VAD も使う（Item 47）。区切る条件は次の 2 つである。

- (a) VAD が発話区間の終わりを返した。この場合は、carry の判断をしない。
- (b) checkTurn が成り立ち、かつ VAD が発話を検出していない（isSpeechDetected が false）。この場合は、これまでと同じく carry を判断する。

VAD が発話を検出している間（発話区間の途中と、最短の無音を数えている間）は、結果の遅れで checkTurn が成り立っても区切らない。

VAD が検出しない発話では、(b) は、認識結果の遅れだけで成り立つ。ビルド 414（ELF-MN1 の経路）では、VAD が 1 度も開始を返さなかった発話を、声が続いている間に (b) で区切った。経過は次のとおり。

| 位置 | 動作 |
|---|---|
| 14.00 秒 | volatile で最後の語が 13.60 秒に終わっていて、語の無い長さ 0.40 秒が 0.30 秒以上なので、(b) が成り立った。確定させると語が 14.00 秒まで伸びたので、carry した |
| 14.50 秒 | carry で作った SpeechAnalyzer は、まだ結果を出していなかった。語の無い長さ 0.50 秒で (b) が成り立ち、確定させても語は 0 件だったので、送信した |

これに対して、次の 2 つを行う。

- **VAD が検出しない発話**: その発話（前に区切った位置より後）で、VAD が 1 度も開始を返していなければ、(b) の無音時間を 0.8 秒（VAD を追加する前の main の値）にする。返答の音声が鳴っていて SpeechAnalyzer に渡さなかった区間（「返答の間」）で VAD が返した開始は、数えない。AIAvatarKit の VAD には cancel_echo の間の音声が渡らないので、それに合わせる。数えると、鳴っている間のエコーや物音で VAD が開始を返した場合に、後続の発話が無くても、次の発話の (b) の無音時間が ChatdollKit の無音時間に下がる。ただし、返答を止める割り込みなどで SpeechAnalyzer に渡した区間の開始は数える（Item 36）。対話の終わり（ChatdollKit の DialogProcessor.OnEndAsync）より前に VAD が返した開始も、数えない（後述の「対話の終わり」）。ビルド 414 の 2 回の (b)（0.40 秒、0.50 秒）は、どちらも成り立たない。VAD が検出した発話の無音時間は変えない。VAD を作れない場合も、この扱いになる（「無音時間の値」の M2）。
- **対話の終わり**: SpeechAnalyzerListener が DialogProcessor.OnEndAsync で SrdSpeech_DialogEnded を呼び、SrdSpeech.swift が、VAD の開始を数え始める位置（turnStart）をその時点の位置に進める。ミュート中と試し聞き中は呼ばない。いまの発話に語があるとき、VAD が発話を検出しているとき、区切りの途中（解析器を切り替えている間）は、進めない。表示、確定、保持した音声は破棄しない。
  - 経緯（事実）: MicrophoneMuteBy が StopListener だった間（abb1735 まで）は、AIAvatar.OnEndAsync が StartListening を呼び、setListening(true) の resetUtterance が turnStart を進めていた。e2c7026 で MicrophoneMuteBy を None にしたので、対話の終わりで turnStart が進まなくなった。そのため、e2c7026 を含むビルド（最初は b808f7f のビルド 439）では、要求から返答の音声が鳴るまでの物音や、前の発話の後半で VAD が返した開始を、対話が終わったあとの発話で数えた。その発話を VAD が検出しなかった場合、(b) の無音時間が 0.8 秒ではなく 0.4 秒（会話中の ChatdollKit の無音時間）になる場合があった。この経路はコードで確認した。ログで起きた回数は確認していない。対話の終わりで turnStart を進める修正（85f5dbe）を含む最初のビルドは、main 500ce52 のビルド 445 である。
  - setListening(true) を呼ばない理由: setListening は resetUtterance を呼び、対話の終わりに話している発話の表示、確定、保持した音声を破棄する。これは、e2c7026 で修正したバグ（区切ったあとに続けて話した発話の破棄）である。
  - 進めない条件で残る場合: 対話が終わる直前に話し始め、まだ語が無く、VAD も開始を返していない発話は、turnStart を進めたあとに VAD が開始を返す。feed が位置を進めてから VAD に渡すまでの間（1 バッファー分）に対話の終わりが来ると、その開始が turnStart より前になり、数えずに 0.8 秒で区切る。abb1735 の setListening(true) にも同じ間があった。割り込んだあと、古い対話で呼ばれる OnEndAsync が、割り込みの発話を区切ったあとに来た場合も、次の発話が始まる前の開始を数えなくなる。どちらも起きる頻度は確認していない。turnInfo の「対話の終わり」の行で数える。
- **carry のあと**: carry で作った SpeechAnalyzer が語のある結果を出すまで、(b) を判断しない。上限は、carry を始めた位置（区切りの位置）から 1.7 秒である。その位置から、carry で作った SpeechAnalyzer が最初の結果を出すまでは、ビルド 383、392、399 の 15 件で最大 1.63 秒だった（ビルド 399 は 1.04 秒と 1.10 秒）。setVolatileRangeChangedHandler の range では、無音を判断できない。無音の間は range の始まりが進まず（ビルド 414 で 81.70 秒のまま 75 秒）、終わりは「analysis of that time has started」で、結果が出たことを示さないためである。上限を過ぎたら、いつもの (b) の判断（finalizeAndFinishThroughEndOfInput() と carry）に戻す。待つ代わりに finalizeAndFinishThroughEndOfInput() で確定させる方法は採らない。ビルド 414 では、話している途中の 0.50 秒分を確定させても、語は 0 件だったためである。(a) は、この間も区切る。

- SrdSpeech.swift は、16000Hz に変換したあとの音声を、sherpa-onnx v2.0.4 の SherpaOnnxVoiceActivityDetectorWrapper に 512 サンプルずつ渡す。音声認識を停止している間も渡す。sherpa-onnx は、XcodePostprocess が Swift Package として UnityFramework にリンクする。
- モデルは、snakers4/silero-vad の v6.2.1 のタグにある silero_vad.onnx（MIT）である。素材リポジトリに置き、assets.txt で StreamingAssets/Vad/ にコピーする。ファイルが無ければ VAD を作らず、checkTurn だけで区切る。
- 最短の無音と最短の発話には、ChatdollKit の AIAvatar が ChangeSessionConfig で渡す値（無音時間と最短の録音時間）を使う。sherpa-onnx の VAD には、作ったあとで設定を変える API が無いので、値が変わるたびに VAD を新しく作る。
  - sherpa-onnx の最短の発話は、声の確率が連続して threshold を超え、開始と判断するまでの長さである。ChatdollKit の最短の録音時間（録音したあとで短い発話を破棄する値）とは意味が違う。ただし、ビルド 414 で検出しなかった発話には、peak −42 dBFS 以上の窓が 18 個続く箇所があった。待機中の値（0.2 秒、8 窓）を超えていたので、最短の発話は未検出の原因ではない。ローカルの計測でも、0.2 秒と sherpa-onnx の既定値（0.25 秒）で、検出はほぼ同じだった。そのため、ChatdollKit の値を渡したままにしている。
  - 値が変わるたびに VAD を新しく作る動作も残す。ビルド 414 で VAD を新しく作った位置は、未検出の発話と重なっていなかった。また、ローカルの計測（silero-vad v6.2.1、白色雑音）では、雑音を長く処理した VAD ほど、雑音との差が小さい声を検出しにくかった。しきい値と窓は、Swift のラッパーの既定値（threshold 0.5、窓 512）を使う。最長の発話は、sherpa-onnx の C++ の既定値 20 秒を渡す。区間の長さが「20 秒 − 0.072 秒 − 最短の発話」に達すると、sherpa-onnx は、しきい値を 0.90 に、最短の無音を 0.1 秒に差し替える。obsVad の行に、その長さに達したかを出力する。
- VAD が発話区間の終わりを返したら、その時点までに渡した音声の位置で、入力ストリームを閉じて finalizeAndFinishThroughEndOfInput() を呼ぶ。次の解析器に渡し直す音声は、checkTurn で区切る場合と同じく、最後の語の終わりから後である。語が 1 つも無い区間（咳、物音）では、VAD が返した区間の終わりから後を渡し直す。VAD で区切った場合に carry の判断（確定させたら語の無い長さが ChatdollKit の無音時間に足りないので、次の解析器の結果とつなぐ）をしないのは、VAD が音声で無音を確認しているためである。前に区切りを始めた位置より前に終わった区間では、区切らない。
- obsCheck の行に、VAD が発話を検出していたか、(b) の無音時間、その発話で VAD が開始を返した回数、carry のあとに最初の結果を待っているかを出力する。
- turnInfo の行に、どちらの条件で区切ったか（VAD か checkTurn か）を出力する。区切った行の末尾には、比べた無音時間と、その発話で VAD が開始を返した回数を出力する。carry のあとに最初の結果を受信したときは、carry の位置から何秒かかったかを 1 行出力する。対話の終わりには、turnStart を進めたか（進めなかった場合はその条件）と、数えなくなった VAD の開始の件数を 1 行出力する。SpeechAnalyzerListener も、OnEndAsync を受けた時点で、endConversation、トークンを取り消し済みか、Swift に伝えたかを 1 行出力する。
- sherpa-onnx v2.0.4 の C API には、声の確率を返す関数が無い。VAD の検出は、obsVad の開始と区間、obsCheck と turnInfo の開始の回数で数える。
- sherpa-onnx に排他制御が無いので、VAD の呼び出しは、すべて専用の vadLock の中で行う。音声を渡す処理と区間を取り出す処理は、タップのスレッドの feed から行う。VAD の作成（モデルの読み込み）は、Unity のフレームを止めないよう、専用のシリアルな DispatchQueue で行い、作り終えたら vadLock の中で入れ替える。作り終えるまでは、前の VAD を使う。エンジンを再起動したときと、音声の形式が 16000Hz、1ch でなくなったときは、次の feed で VAD をリセットする。形式が 16000Hz、1ch でなく、VAD に音声を渡さない間は、VAD が発話を検出していないものとして扱う（(b) を止めない）。

| 行 | 出力する値 | 出力する時点 |
|---|---|---|
| vadModel | モデルのパス、大きさ、作成の結果、設定値 | アプリの開始時と、ChatdollKit の値が変わって VAD を新しく作るたび |
| obsVad | 確定した区間の通し番号、始まりと終わり（全体の時間軸の秒）、長さ、直前の区間との間隔、確定した時点の位置と終わりからの遅れ、最長の発話の条件に達する長さ以上か、VAD の start と n | 区間が確定するたび |
| obsVad（開始） | 発話区間に入った時点の位置 | 発話区間に入るたび |
| obsVadTime | acceptWaveform の回数、渡した音声の秒、推論の合計と最大のミリ秒 | 音声約 1 秒ごと |
| vadReset | 理由（エンジンの再起動、形式の変更）、flush で確定した区間の数、新しい原点 | リセットのたび |

**エコーキャンセル（Item 36）**: ELF-MN1 の USB マイクでは voice processing が使えない（上の voice processing の節）ので、返答の声を参照信号にした AEC を、SpeexDSP（Swift Package の sbooth/CSpeex 1.2.1）で行う。既存の音声エージェント（Deepgram、LiveKit Agents、Pipecat、AIAvatarKit の Web の例）は、返答の途中の割り込みを、再生中の音声を参照信号にした AEC を前提にしている。設計とローカルの比較は、設計のレビュー 20261218T105929Z-887441fb の設計書にある。

- **いまの状態（観測だけ）**: ビルド 532 で、AEC は返答の声を 0.3〜3.7 dB しか減らさず、返答の再生中に渡した返答の声を SpeechAnalyzer が認識して、会話がループした（オーナーの報告「自分の声拾ってループする」）。原因は、refQueue に参照信号が常に 350〜400 ms 残り、マイクと組にする参照信号が、エコーの元より古かったことである。e7df2e4 で AEC を止めたあと、SrdEcho.useOutput を false にし、AEC は計算するが出力を使わず、返答の再生中は SpeechAnalyzer に渡さない（ビルド 520 までの動作）。refQueue に 1 秒の間ずっと残った分は、512 サンプル（32 ms）を残して破棄する（ビルド 532 のレビューの計測で決めた値）。obsAec の行に、参照信号に音があったフレームで、通す前、AEC だけを通したあと、前処理も通したあとの RMS を出し、実機で減る量を確認してから、出力を使う。

- 参照信号: ReplyEchoReference が、Unity の AudioListener の OnAudioFilterRead で、鳴らした音声の最終のミックス（返答と試し聞き）を SrdSpeech_PushReference に渡す。SrdEcho.swift が、チャンネルを平均して 1ch にし、AVAudioConverter で 16000Hz、Int16 に変換して、refQueue にためる。オーディオスレッドは、refQueue を守る refLock だけを短く取る（MDF の計算を待たない）。時計のずれで refQueue が伸びた分は、フィルター長（500 ms）を超えたら古い方から破棄する。
- マイクの音声: feed が 16000Hz に変換した音声を、256 サンプル（16 ms）ごとに、refQueue から取り出した同じ長さの参照信号と一緒に speex_echo_cancellation に通し、続けて speex_preprocess_run（SPEEX_PREPROCESS_SET_ECHO_STATE で echo の状態を渡す）に通す。参照信号が足りなければ 0 で埋める。speex_echo_playback と speex_echo_capture を使わないのは、SpeexDSP が参照信号を 3 フレーム（48 ms）までしか保持しないためである。feed はマイクを約 93 ms ごとに約 5.8 フレームまとめて渡すので、その呼び方では後半のフレームが AEC を通らなかった（ビルド 528 をデプロイしたあとのレビューで計測すると、返答の声を 0.9〜1.2 dB しか減らさない。speex_echo_cancellation で 1 フレームずつそろえると 33.3 dB）。フィルター長は 8000 サンプル（500 ms）で、SpeexDSP の文書（フレーム 10〜20 ms、フィルター長 100〜500 ms）の範囲である。フレームに満たない端数は、次のバッファーと合わせて通すので、通した音声は通す前より 1 フレーム（16 ms）遅れる。通した音声を、SpeechAnalyzer、VAD、SoundAnalysis に渡す。タップのバッファーは書き換えない。
- 通す経路: voice processing が無効な経路だけである。エンジンを開始するたびに、inputNode.isVoiceProcessingEnabled を見て、AEC の状態を新しく作る。有効な経路（内蔵のマイクとスピーカー）では、Apple の AEC と二重にしないよう、通さない。
- 適応の待ち: 参照信号に音があった秒数の合計が 3.0 秒に達するまでは、いままでどおり返答の再生中は SpeechAnalyzer に渡さない。達したら、返答の再生中も渡し、aec の出来事で C# に知らせる。SpeechAnalyzerListener は、その間、返答の再生中も途中経過 2 文字で OnBargeIn を呼ぶ（ChatdollKit の README の「Echo Cancelling」と同じ構成）。返答の再生中に渡した音声は、鳴っていない間と同じく、checkTurn の無音に数え、VAD が返した開始も数える。 3.0 秒は、LiveKit Agents の既定値（agent_session.py の _DEFAULT_AEC_WARMUP_DURATION）である。LiveKit は最初に話し始めてから 1 回だけ数えるが、このアプリは参照信号に音があった秒数の合計で数え、AEC の状態を新しく作るたびに 0 に戻す（数え方は自前）。
- 試し聞き: 試し聞きの間は、いまどおり聞き取りを止める。AEC は、その間も参照信号とマイクの音声を通し、適応を続ける。
- ログ: obsAec の行（約 1 秒ごと）に、通す前と後の RMS、参照信号に音があった秒数の合計、ためている参照信号の長さ（ms）、参照信号が足りず 0 で埋めたフレームの数、返答の再生中も渡すかを出す。ためている参照信号の長さで、時計のずれと遅れを確認する。aecInfo の行に、AEC を新しく作った理由を出す。feed は、SrdSpeech の lock を持ったまま SrdEcho の process を呼ぶ。そのため、process は行を返すだけにし、feed が lock の外で出す。
- **制約**: ローカルの計測では、返答を 4.6 秒鳴らすまで、AEC が返答の声を減らす量は 17 dB に満たない。3.0〜4.6 秒の間は、返答の声で割り込む可能性がある。HDMI と ELF-MN1 のスピーカーを通る遅れが 500 ms を超えると、返答の声を消せない。次の 3 つは、実機のログで確認する。Unity の出力と USB マイクで時計がずれる影響。iPad で処理が間に合うか。要求に混ざる返答の文字数。

**返答を再生している間に割り込む条件の候補（Item 36）**: ビルド 499 では、返答の再生 26 回の間に VAD が開始を返した回数が 0 で、返答の途中の割り込みが 1 回も起きなかった。返答が鳴っていない間の発話（06:33:08 UTC、SpeechAnalyzer は 7 文字を認識）でも、VAD は開始を返していない。この発話に、SoundAnalysis は speech の confidence 0.495 と 0.579 を出している。ChatdollKit の README の「Echo Cancelling」は、返答の途中の割り込みを、エコーキャンセルが有効なマイクを前提にしている。ELF-MN1 の経路では voice processing を使えない（上の voice processing の節）。そこで、Apple の SoundAnalysis の speech の confidence を、返答の再生中にも出力し、いまの VAD（obsVad）と、実機の同じ音声で比べる。返答を止める条件は変えない。

- 比べる値は 2 つである。1 つ目は、オーナーの発話（本文用の確定の range）の区間で、声を検出した割合である。2 つ目は、返答の声だけが鳴っている間に、声と判断した回数（誤検出）である。どちらも、ふだんの使用のログで数える。

**音の判定のログ（Item 58）**: SpeechTranscriber も VAD も反応しない区間の音が、取りこぼした声か、声ではない音かを、ログで判断するために出力する。区切り、送信、表示は変えない。判定のしきい値はアプリに置かず、ログを集計する側で判断する。実装は SrdSound.swift にある。

- SrdSpeech.swift の feed は、聞き取り中（listening が true）の変換後の音声を SrdSound に渡す。ミュート中と試し聞き中は渡さない。返答の再生中も渡し、その音声にかかる結果（timeRange が返答の再生中の音声と重なる結果）には「返答の再生と重なる」を付けて出力する（Item 36。下の「返答を再生している間に割り込む条件の候補」）。返答の終わりで SNAudioStreamAnalyzer を作り直すと、窓がたまり直すまで、返答の直後の発話が判定されないためである。
- SrdSound は、変換後の音声を、AVAudioConverter の `convert(to:from:)` で `AVAudioFormat(standardFormatWithSampleRate: 16000, channels: 1)`（Float32）に変換する。変換は、タップのコールバックが戻る前に、新しく確保したバッファーに書き込む。変換後の音声は、入力の format が変換先と同じとき、タップのバッファーそのもの（AnalyzerTimeline.convert）なので、解析キューには渡さない。入力と出力の format が同じでも、変換を省かない。SNAudioStreamAnalyzer は、常にこの format で作る。Int16 のままで渡さないのは、SNAudioStreamAnalyzer が Int16 を受け付けるかが文書に無く、format の不一致は Swift で受けられない NSException になりうるためである。
- SNAudioStreamAnalyzer には、組み込みの分類器 `SNClassifySoundRequest(classifierIdentifier: .version1)` を既定の設定で加える。analyze は、専用のシリアルな DispatchQueue で呼ぶ（Apple の文書「Classifying Sounds in an Audio Stream」）。
- 結果のうち、speech の confidence だけを出す。ほかのラベルは、名前も confidence も読まない。家庭内の音の種類（笑い声、泣き声、テレビなど）を、端末の外に出さないためである。
- 作り直す条件は 3 つである。エンジンの再起動と形式の変更（vadReset と同じ条件）、聞き取りの再開（ミュートと試し聞きの解除で、渡す音声の位置が飛んだ）、滞留で破棄したあと。作り直す前に completeAnalysis() を呼ぶ。
- 解析待ちの音声が windowDuration の既定値（窓 1 つ分）を超えたら、新しい音声を変換せずに破棄し、解析待ちが 0 になってから作り直す。破棄するのは音の判定に渡す音声だけで、SpeechAnalyzer と VAD に渡す音声は変えない。
- SNClassifySoundRequest の作成、AVAudioConverter の作成と変換、addRequest、didFailWithError のどれかが失敗したら、そのアプリの実行の間は音の判定を止める。音声認識は続ける。失敗のたびに作り直さない。
- 端末の外に出るのは、speech の confidence と時刻、推論と変換の時間と回数、失敗の domain と code だけである。音声と文字は出さない。

| 行 | 出力する値 | 出力する時点 |
|---|---|---|
| soundModel | 作成の結果、knownClassifications の件数、speech を含むか、windowDuration と overlapFactor の既定値、SNAudioStreamAnalyzer の format、変換前の format | 最初の SNAudioStreamAnalyzer を作るとき（リクエストの作成に失敗したときは、アプリの開始時） |
| obsSound | 結果の timeRange（全体の時間軸の秒）と speech の confidence。SNAudioStreamAnalyzer ごとの最初の結果には、timeRange の value と timescale、解析器の原点も付ける | 結果が届くたび。返答の再生中にかかる結果には「返答の再生と重なる」を付ける |
| obsSoundTime | analyze の回数、渡した音声の秒、推論の合計と最大のミリ秒、feed の中の変換の回数と合計と最大のミリ秒、滞留で破棄した音声の秒、format の不一致で渡さなかった回数、返答の再生と重なった結果の件数、作り直した回数と直近の理由 | 渡した音声約 1 秒ごと |
| soundError | 失敗した呼び出しと、エラーの domain と code | 失敗したとき 1 回 |

送る量: obsSound は、聞き取り中の音声 1 時間あたり数千行（返答の再生中も聞き取り中に含まれるので、Item 36 で返答の再生と重なる結果を出しても、この見込みは変わらない）、obsSoundTime は最大 3,600 行の見込みである（仮説。overlapFactor の既定値は 0.5 で、windowDuration の既定値は文書に無い）。デプロイ後に、Sentry の利用量で確認する。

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
  C->>U: 再生・リップシンク・表情・吹き出し
  Note over U,C: ここから下は割り込み（Item 47）。返答の音声が鳴っている間は、SpeechAnalyzer に渡さず VAD だけで見る
  U->>S: 返答の途中で話しかける
  S-->>C: 途中経過（2 文字）か、VAD の発話区間（0.5 秒）
  C->>C: OnBargeIn で再生と生成を止め、次の発話へ
```

## デプロイとシークレット

アプリもバックエンドも、main へのプッシュで自動的にデプロイされる。アプリは、app/ か、ios-testflight が使うファイルを変更したプッシュで、TestFlight にデプロイされる。バックエンドは、backend/ を変更したプッシュで、自宅のホストにデプロイされる。それぞれの経路と、シークレットの保管場所（1Password）は、[delivery.md](delivery.md) に書いている。

## 決めたこと（2026-12-13）

| 論点 | 決定 | 理由 |
|---|---|---|
| Claude への経路 | 中継サーバーを自前で実装する。サブスクリプションの OAuth トークンをそのまま使う。 | wrapper は、返答の全文がそろうまで何も返さないため、音声会話では無言の時間が生じる。中継サーバーを自前で実装すれば、トークン単位でストリーミングできる。サブスクリプションのトークンを自作のプログラムから使うことが、規約の文言に照らして境界上にあることは、承知のうえで選択した。 |
| 実行時の VRM 読み込み | UniVRM の VrmUtility.LoadBytesAsync に、UniVRM が提供する ImmediateCaller を渡して、一度に読み込む。返された RuntimeGltfInstance を ChatdollKit の ModelController.ActivateAvatar に渡し、ShowMeshes を呼び出す。読み込みの間（ローカルのエディターで約 1.2 秒）はメインスレッドが停止するが、起動直後で、アバターがまだ表示されていない時間なので、許容する。 | ChatdollKit の VRMLoader は、UniVRM の RuntimeOnlyAwaitCaller を既定のまま（1 フレームに 1 ms だけ処理する）使い、待機方法を指定する手段が無い。IMERIS（78 MB）の読み込みは約 500 フレームに分割され、起動からアバターの表示までに、実機で約 19 秒かかっていた（ビルド 317〜339 の Sentry）。ローカルで同じ VRM を ImmediateCaller で読み込むと 1.22 秒、既定では 47.79 秒・497 フレームだった。 |
| VRM のバージョン | VRM 0.x のままにする。VRMA は使わない。 | ChatdollKit が 0.x 専用であるため。VRMA_01〜07 は、VRoid の鑑賞用のポーズ集で、会話には適さない。身振りには、AnimeGirlIdleAnimations などの Humanoid アニメーションを使う。 |
| バックエンドに接続できる範囲 | MVP では、自宅の LAN 内だけとする。 | 外部からの入口を設けずに済む。外部からの接続は、あとで追加する。 |
| 品質保証 | 自動化しない。単体テストも E2E テストも書かない。 | MVP の各フェーズで TestFlight にデプロイし、実機で操作して確認する。自動化するのはデプロイだけである。 |

## 決めたこと（2026-12-14）

| 論点 | 決定 | 理由 |
|---|---|---|
| ELF-MN1 につないでいる間の画面 | iPad の画面（Unity の 1 つ目のディスプレイ）には、操作用の UI と会話のテキストを表示し、アバターは ELF-MN1 側にだけ表示する。ELF-MN1 が接続されていないときは、端末の画面にアバターを表示する。 | ELF-MN1 側は立体映像で、Screen Space の UI は表示できない（SRD プラグインの Tips）。 |
| iPad と iPhone の画面の UI | UI Toolkit をベースに、Unity 公式の App UI（com.unity.dt.app-ui 2.3.3）のコンポーネント（Heading、Text、FloatingActionButton、Icon、IconButton、Menu、Tray、ExVisualElement）を使う。吹き出しの ExVisualElement には、elevation の影を付けない（App UI の elevation の影は角丸に沿わず、明るい地の上で四角い帯になるため。CompanionScreen.cs の Bubble）。テーマは、アバターを表示している間は light、ELF-MN1 を接続している間は dark にする（Panel の theme で切り替える。ELF-MN1 を見ている間に端末の画面がまぶしくならないようにし、バッテリーの消費も抑えるためである）。レイアウトは製品の画面を、色は、パステル調でアニメ調のアバターアプリの画面（REALITY の配信画面、IRIAM の白い吹き出し、Cotomo の淡い地色）を、リファレンスにする。アバターを表示しているとき（ELF-MN1 を接続していないとき）は、通話画面のパターン（Replika の通話画面と Character.AI の通話画面）を採用する。アバターを画面全体に描画し、顔の下に、最新のやりとりの吹き出しを表示する（レイアウトは Replika のチャット画面に合わせる。相手の吹き出しは左側で、白地に、App UI のパレットにある purple の淡い縁を付ける。利用者の吹き出しは右側で、purple の淡い地色にする）。下の帯は表示しない（Replika と Character.AI の通話画面と同じである）。人物の上に直接、状態を示すテキスト、ラベル付きの丸いボタン（ミュート、止める）、波形のアイコンを配置する。ミュートの丸いボタンには、リファレンスの暗い丸いボタンに合わせて、App UI の dark テーマのクラス（appui--dark）を付ける。吹き出しを表示する領域の上端は、アバターの Neck ボーンの高さに固定し、そこからはみ出す吹き出しは、古い順に非表示にする。ELF-MN1 を接続している間は、ChatGPT の音声会話画面（App Store の「Talk it out anytime」の、会話の一覧がある画面）のパターンを採用し、App UI のダークのテーマで表示する。会話の一覧と同じ下の欄を配置し、利用者の吹き出しは、dark の灰色の地色に白いテキストにする。会話の一覧は、途中経過や返答の文が変わるたびに、変わった行の吹き出しだけを書き換える（全部を作り直すと、処理量が会話の件数に比例するため。CompanionScreen.cs の Patch）。一覧を上に戻して読んでいる間は、最下部へスクロールしない。最下部を見ている間と、ELF-MN1 を接続した直後だけ、最後の吹き出しへスクロールする。右上のメニューは、ELF-MN1 を接続している間も表示し、「これまでの会話」だけを外す（画面が会話の一覧なので重複する）。「声」と「服装」は、接続中も選べる。メニューの「これまでの会話」で開く Tray では、利用者の吹き出しに、字幕と同じクラス（companion-bubble--user）を当てる。吹き出しの幅の上限は、字幕、接続中の会話の一覧、履歴の Tray のどれでも、吹き出しを並べる欄の幅の 8 割と 350pt のうち、小さいほうにする（CompanionScreen.cs の FitToText。iPhone 14 Plus では、どの欄も 304pt）。履歴と声の一覧の Tray の ScrollView は、接続中の一覧と同じく、縦のスクロールバーを表示しない（verticalScrollerVisibility を Hidden にする）。欄は、吹き出しの hierarchy.parent で読む。折り返す文の吹き出しは、折り返した行の幅まで縮める（FitToText が、文の幅を、内側の上限を渡した MeasureTextSize の AtMost で測る）。接続中の一覧の相手の返答は、地の文字なので、上限を当てない。端末を回して欄の幅が変わったときは、FitBubbles がすべての吹き出しの上限を付け直す。接続中のエラーは、字幕と同じく、赤い地に白いテキストの吹き出しにする。アバターは、カメラの映像を RenderTexture に描画し、Panel 全体に広げた Image に表示する。アバターの後ろには、Asset Store の Farland Skies - Cloudy Crown に含まれる Sunset の Skybox を表示し、Skybox/6 Sided の Exposure を、Cotomo の地色の明るさに合わせて上げる（端末画面用のカメラの Skybox コンポーネントにだけ設定し、ELF-MN1 側は変更しない）。App UI には、吹き出しのコンポーネントが無い。そのため、吹き出しは、VisualElement の中に App UI の Text を配置して作り、色、余白、角丸は、App UI のテーマのトークンから選ぶ（UI/CompanionScreen.uss に、対応するリファレンスの要素とあわせて書く）。日本語については、App UI の文書（custom-typography）に従い、フォントの変数 --appui-font-weights-100 と 200 を Noto Sans JP に置き換える（CompanionTheme.tss）。行頭の句読点の禁則処理には、TMP Essential Resources の改行規則（LineBreaking Leading/Following Characters）を使う。TMP Essential Resources は、ugui の公式メニューと同じインポート処理でインポートする。 | 外観を自作しないルール（AGENTS.md）に従い、Unity 公式のデザインシステムを使い、レイアウトは App Store の同種の製品に合わせる。344 の App UI の画面（AppBar、アバターの領域、会話の一覧）は、品質ゲートで製品と比較した結果、不合格になった。SwiftUI での再実装は、確認のたびにクラウドの Mac で十数分かかるため、中止した。代わりに、ローカルの Unity エディターで、1 回 1 分以内にスクリーンショットを取得して確認できる、Unity の UI にした。3.0 系にあるチャット用のコンポーネント（ChatMessageBubble）は、プレリリースであるため使わない。吹き出しの幅の上限の 8 割は Replika のチャット画面の吹き出しに、350pt は Apple の公式サンプル FoundationModelsCoffeeGame の DialogBoxView（.frame(maxWidth: 350)）に合わせた。欄の幅を bubble.parent で読まないのは、履歴の Tray では吹き出しを ScrollView に Add するので、parent（論理的な親）が ScrollView 自身になり、欄の左右の padding を含まない幅になるためである（iPhone 14 Plus の履歴で、上限が 291.2pt ではなく 342.4pt になった）。履歴と声の一覧で縦のスクロールバーを表示しないのは、ChatGPT の音声会話画面（Talk it out anytime）の会話の一覧と同じにするためである。UI Toolkit の既定（Auto）では、一覧が Tray に収まらないと、iOS の製品に無い常設のバーが右端に表示される。UIElementsModule の ScrollView のタッチのドラッグ（OnPointerMove、ComputeTouchScrolling）とホイール（OnScrollWheel）の処理は、バーの表示の設定を参照しない。文の幅を Undefined で測らないのは、Undefined が折り返さない 1 行の幅を返し、折り返す文で吹き出しが上限の幅に固定されて、文字の右に 1 文字分以上の空きが残ったためである。「。」などを行頭に置かない禁則で文字が次の行に移った文では、右に約 1 文字分の空きが残る。これを無くすには、行の組み方を自前で計算するか、途中経過のたびに文字の頂点を読む処理が要るので、行わない。欄の GeometryChangedEvent は、欄の幅が変わらないときは無視する。吹き出しを追加するたびに一覧の高さが変わってこのイベントが来るので、幅を比べないと、追加のたびに全件の文字の幅を測り直すことになるためである。 |
| ELF-MN1 の立体表示内の吹き出し | フェーズ 3 では、最初は表示しない（会話のテキストは、iPad の画面にだけ表示する）。 | 実機で使用してから、オーナーが決定する。 |
| ELF-MN1 がつながっていないとき | SRD プラグインの設定を「Run with SRDisplayManager disabled」にする。これにより、同じビルドが端末の画面だけで動作する。 | 動作確認に使っている iPhone 14 Plus は USB-C 端子が無く、ELF-MN1 に接続できない。 |
| SRD プラグインのインストール方法 | 同梱の package.json を使い、UPM の tarball 形式のローカルパッケージ（manifest.json の file:）としてインストールする。tarball は素材リポジトリに置き、CI が取得する。 | Sony は unitypackage で提供しているが、ライブラリを Assets に手作業でコピーしないルールがあるため、Unity 公式のパッケージ形式を使う。 |
| SRD プラグインのプレハブにあるカメラの、欠けたスクリプト | SceneBuilder が、配置した PortraitSRDisplayManager の WatcherCamera・LeftEyeCamera・RightEyeCamera から、Unity の GameObjectUtility.RemoveMonoBehavioursWithMissingScript で、参照先の無いスクリプトを削除する。Sony のプレハブ本体は変更しない。 | プレハブの 3 つのカメラには、URP の UniversalAdditionalCameraData が付いている。しかし、このアプリは Built-in RP で、URP をインストールしていないため、起動のたびに「referenced script is missing」が出力されていた（ビルド 346）。これは、Built-in では読み込まれないコンポーネントである。SRD プラグイン自体は、Built-in RP に対応している（Plugin-Installation.md）。 |
| 読み込んだ VRM の影の受け方 | AvatarBootstrap は、読み込んだ VRM の SkinnedMeshRenderer の receiveShadows を変更せず、UniVRM の既定値（影を受ける）のままにする。 | 以前は、VRMLoader で読み込んでいたころの外観に合わせて、false にしていた。しかし、この上書きを削除しても、iPhone・iPad の画面と、ELF-MN1 の部屋のスクリーンショットで、外観の差は 0 ピクセルだった（同じ姿勢で比較した）。標準の読み込み処理に追加していた上書きなので、削除した。 |
| 見る人の方を向く | 頭と上半身を見る人の位置へ向ける処理には、Final IK 2.5 の LookAtIK を使う（同梱のマニュアルと、デモ「LookAt Controller」のとおりに設定する）。目は、UniVRM の VRMLookAtHead のままにし、同じターゲットを渡す。LookAtIK には目のボーンを渡さず、同じボーンを二重に動かさないようにする。 | 自前でボーンを回転させない。Final IK は、購入済みの既製品である。 |
| ELF-MN1 の中の部屋 | View Space の箱のうち、奥・左・右の壁と床を、Unity の Prefab（app/Assets/SrdCompanion/Room/Room.prefab。Quad 4 枚、マテリアル 2 つ、スポットライト、レイヤー）として用意し、SceneBuilder が、PortraitSRDManager の Presence の子として配置する。箱（DisplayEdges）は、接続時に機器の寸法で決まる。そのため、面の位置と大きさ、壁紙と床の配置、スポットライトの位置と届く距離、面ごとの環境光は、Prefab のルートにある RoomFaces が、接続のたびに SrdViewSpaceFit から呼び出されて設定する。値は、Prefab とマテリアルに定義する。壁紙には Pixabay のテクスチャ（素材リポジトリ）を、床には Poly Haven の CC0 のテクスチャを使う。壁紙については、Unity が生成した .meta も素材リポジトリに置き、CI がテクスチャと一緒にコピーする（これにより、guid とインポート設定が固定され、Prefab のマテリアルから参照できる）。壁（Room のレイヤー）は、既定のライトの対象から外す。そして、環境光（Renderer の CustomProvided のライトプローブで #A8A0A4）と、スポットライトで照らす。スポットライトは、見る人の位置から、奥の壁の、上から 3 分の 1 の位置へ向ける（Spot Angle 30、強さ 0.3。円の縁の減衰で、壁の下部を暗くする）。床（RoomFloor のレイヤー）は、既定のライトのままにして、足元の影を受け、環境光は色だけを暖かい白にする。接続中は、影を Soft、解像度を High にし、Shadow Distance を、見る人から箱の遠い角までの距離を 2 倍した値にする。また、既定のライトの Shadow Strength を 0.4 にする（アバターのピクセルが変わらないことを、前後の比較で確認した）。壁紙と床のテクスチャには、トライリニアと異方性 16 を設定する（浅い角度で見る左右の壁で、水玉のモアレを抑えるため。品質ゲートの R4）。壁紙は、奥の壁の幅に 7/6 枚並べる（水玉が横に 7 個になる。品質ゲートの合格の条件 5 は、水玉の直径が、頭の幅の 1/4〜1/3、1 面に横 6〜8 個である）。実在の壁紙のリピート（水玉で約 23cm）では、ELF-MN1 の小さなパネルでは柄が細かすぎて見えない。壁紙を変更した場合は、その柄 1 枚あたりの個数で数え直す。床は、テクスチャ 1 枚を実寸 1.7 m（Poly Haven の API の dimensions）として、アバターの VRM の実寸に合わせて並べる。座る身振りの間と寝ている間に倍率が変わるフレームでは、RoomFaces.Rescale が、床の柄、壁紙の柄、スポットライトの届く距離を当て直す。壁紙の柄は、立っている倍率で奥の壁に 7/6 枚並ぶ大きさを世界の m で固定し、各面の中ほどを基準に縮める、広げる（壁紙を箱に対して並べたままにすると、アバターと床だけが縮んで見えた。オーナーの「なんで壁紙は変化ないんだよ」）。家具（Item 62）は、Room.prefab に入れず、SceneBuilder がシーンのルートの Furniture に置く。部屋は箱に付いて動くが、家具は世界に固定し、座る身振りの間に箱のほうを家具へ移すためである。いまは、素材を選ぶ前のモックで、Unity の Cube で作った机（IKEA TORALD の幅 0.65 m、奥行 0.40 m、高さ 0.75 m、天板の下の空き 0.65 m）と椅子（IKEA ADDE の奥行 0.47 m、幅 0.39 m、高さ 0.77 m、座面の高さ 0.45 m、座面の奥行 0.34 m）である。脚と板の太さ（0.03〜0.04 m）は、製品の寸法に無いモックの値である。子の座標は m で、家具の根から +X に椅子、机の順に並べ、椅子は机を向く。椅子の子の SeatPoint（座面の上面の中ほど、向きは +X）に、Item 64 の AvatarSeat がアバターを座らせる。レイヤーは床と同じ RoomFloor にする。SrdViewSpaceFit は、接続のときに、家具の根を、既定の箱でのアバターの範囲の中ほどから、アバターの +X（見る人から見て左）へ箱の幅の半分だけ離した床に置く。座る身振りの間と、立ったあとに倍率が既定へ戻り終わるまでだけ有効にする。壁紙の柄も倍率に合わせて変えるので、座る身振りの間も、壁紙の水玉の直径と頭の幅の比は変わらない（奥の壁に並ぶ水玉の数が、倍率の比で変わる）。 | Sony の PortraitSRDisplayBox は、箱と同じ寸法だが、UV が無い。その SRDViewSpaceScaleFollower は、位置と大きさにしか追従しない。PortraitSRDManager の 180 度の回転と、機器ごとの Presence の補正には追従しないため、Presence の子にする。既定のライトは奥から当たるため、そのままでは壁が暗く沈む。影だけを落とす、仰角の高いライトは使わない。Built-in では、Culling Mask にアバターを含めないと影が落ちず、含めるとアバターが白飛びするためである。値は、品質ゲートのレビュー（room-gate1）が示した範囲から選んだ。スポットライトは、room-gate2 の指定（強さ 0.6〜0.8、環境光 #C8C0C4 前後、Angle 90）では、奥の壁が上から下まで白飛びした（ピクセル値 255）。見る人の位置からは、奥の壁の上端までと下端までとで、距離が 1.1 倍しか違わず、距離による減衰では上下の差が付かない。そこで、円の縁の減衰が、壁の下端にかかる 30 度にし、白飛びしない強さを測定して選んだ。環境光は、#E8E0E4 では、明るさの大半を環境光が一様に決めてしまい、スポットライトによる上下の差が埋もれた。#C8C0C4 でも、スポットライトと合わさって、奥の壁が白飛びした。そのため、#A8A0A4 にした。スポットライトの届く距離は、Built-in の減衰（およそ 1 / (1 + 25 (d / range)^2)）で、奥の壁の下端で光が 65%（R2 の 6〜7 割）になる値として、その距離の 6.8 倍にした。部屋は、以前は SceneBuilder がビルドのたびにコードで生成していた。シーン内の固定オブジェクトであるため、Unity の Prefab にした（全体レビュー 7 回目）。Prefab にする前後で、部屋のスクリーンショット（正面・左右・上下と、表情 15 個）のピクセルの差が 0 であることを確認した。 |
| ELF-MN1 に出すアバターの大きさと位置 | ビルド時に、SceneBuilder が、そのビルドの VRM を UniVRM で読み込む。AnimatorController のすべてのクリップ（待機と身振り）について、1 周分（AnimationClip.SampleAnimation と SkinnedMeshRenderer.BakeMesh）の範囲を計算する（クリップごとの範囲もログに出力する）。その全体が View Space の箱に収まるように、SRDViewSpaceScale と PortraitSRDManager の位置を決める。接続のたびに同じ値を適用する。箱の中を部屋にしたため、足を箱の下面（床）に接地させ、頭の上に、身長の 10% の余白を取る（品質ゲートの合格の条件）。IMERIS.json で seated を書いた身振り（椅子に座る身振り。Item 64）のクリップは、この範囲に数えない。その身振りは、SceneBuilder が別に、アバターのルートを椅子の SeatPoint に置いて Animator.Play と Animator.Update で 1 周再生し、座ったアバターと机と椅子を合わせた範囲（家具の根の座標）を数える。表示中に倍率を変えるのは、座る身振りの間だけである。アバターのルートに付いた ParentConstraint（Item 64 の AvatarSeat）の weight が 1 になったフレームで、箱の中ほどを、座ったアバターの幅と奥行の中ほどへ移す（位置には Damping を掛けない）。倍率は、Intro と Outro の間は、既定の倍率と、その中ほどから座る身振りの範囲（Intro、Loop、Outro。家具は数えない）の最も遠い端までを箱の半分に収める倍率のうち、大きい方にする。座ってタイピングしている Loop の間は、Loop の姿勢だけの範囲を箱の半分に収める倍率にし、既定の倍率との大きい方は取らない（オーナーの「調べ物するときにカメラが引きすぎ。机なんて見切れてたって良い」）。倍率の変化には Mathf.SmoothDamp を使い、smoothTime は 2 秒にする。weight が 0 に戻ったフレームで中ほどを既定に戻し、倍率が既定に戻り終わったら家具を無効にする。切断したときは、家具をその場で無効にする。座る身振りの間は、頭が低くなるので頭上の余白は 10% より大きくなる。品質ゲートの合格の条件 3（頭上の余白 10%）は、立った待機の範囲で倍率を決める式の条件として扱い、座る身振りの間には当てない。座る身振りの間は、Shadow Distance も倍率の比だけ広げる。 | Sony の文書は、オブジェクトを View Space からはみ出さないように配置することを求めている。手前の面より手前にある部分は、Spatial Clipping で切り取られる（ビルド 338 で断面が見えた）。余白の指針は、Sony の文書に無い。配置と外観は、オーナーがあとで調整する。範囲をアバターの読み込み時に計算すると、iPad で画面が 6.7 秒停止した（ビルド 341）。そのため、ビルド時に計算する。座る身振りの間の位置の扱いは、Cinemachine の CinemachineVirtualCameraBase.OnTargetObjectWarped（"make the camera also warp seamlessly"）に合わせ、smoothTime は CinemachineGroupFraming の Damping の既定値 2 を使う（Cinemachine は SRDViewSpaceScale を出力しないので、パッケージとしては入れない）。家具を常に箱に入れると、既定の倍率が 13.64 から 24.69 になり、オーナーが退けた（2026-12-17。設計の依頼 20261217T230544Z-1e2c6493）。座る身振りのクリップを SampleAnimation で数えると、Bake Into Pose が反映されず、範囲が大きく広がった（Item 64）。 |
| 声の選択（バックエンド） | /synthesize の style_info にある `voice` に、声の ID があれば、その声で合成する。ID が無いか、一覧（女性の声 11 人）に無い ID であれば、Nagi で合成する。AIAvatarKit の SpeechSynthesizerRouter に、声ごとの音声合成クラスのインスタンスを登録し、数行の route 関数で、要求ごとに選択する。一覧を返すエンドポイントは追加せず、アプリが自身の設定として保持する（[backend.md](backend.md)）。アプリ側は次の行に書く。 | AIAvatarKit には、/synthesize の要求にも、音声合成クラスにも、声の ID を指定する項目が無い。声は、音声合成クラスのインスタンスごとに決まる。要求ごとに決まる方式であれば、アプリの設定と 1 対 1 で対応し、ホストの再起動にも影響されない。管理画面で実行中の設定の speaker を書き換える方式は、採用しなかった。設定がメモリー上にしか保持されず、会話の本文を閲覧できる管理画面も同時に有効になるためである。 |
| 声の選択（アプリ） | 右上のメニューの「声」を選ぶと、履歴と同じ Tray に、App UI の RadioGroup と Radio を使って、app/Assets/SrdCompanion/Voices.json の 11 人の名前を縦に並べ、選択中の ID の行に印を付ける。行をタップすると、その声の ID を PlayerPrefs（SrdCompanion.VoiceId）に保存し、ReportingSpeechSynthesizer に渡す。そして、その声の、アプリに同梱した音声ファイルを、アバターの AudioSource で再生する（試聴）。音声ファイルは、Voices.json の sample に書いた名前のファイルである。ビルド時に、assets.sh が素材リポジトリの voices/ から Assets/VoiceSamples にコピーし、SceneBuilder が CompanionScreen に渡す。音声ファイルが無い声の場合だけ、同じ ID を style_info の voice に付けて、「おかえり。今日はどんな一日だった？」を /synthesize で合成して再生する。ビルド時に、Voices.json の sample の音声ファイルが 1 つでも無ければ、SceneBuilder が例外を投げて停止する。音声は、Preload Audio Data を有効、Load Type を Decompress On Load にしてインポートする（.meta は素材リポジトリに置く）。返答の途中で行をタップした場合は、AIAvatar.StopChatAsync で返答を停止し、停止処理の完了を待ってから再生する。再生中は、音声認識を停止する（SpeechAnalyzerListener.SetPreviewing。ミュートの状態は変えない）。試聴中に別の行をタップした場合は、前の合成と再生を停止し、新しい ID で再生する。以後の返答では、文ごとの /synthesize の要求すべてに、その ID を style_info の voice で付ける。起動時は、保存した ID を使う。保存した ID が無いか、一覧に無い ID であれば、Voices.json の defaultVoice（builtin_voice_062、Nagi）を使う。選択した ID は、ログに 1 行出力する。試聴の合成に失敗した場合は、返答の音声の合成に失敗した場合と同じく、CompanionState.RaiseError で画面に表示する。Tray は Panel のポップアップのレイヤーに表示されるため、画面の safeArea 要素の padding（CompanionScreen.ApplySafeArea が Screen.safeArea から設定する）が適用されない。そのため、声と履歴の一覧（ScrollView）のコンテンツの下に、safeArea 要素の下側の padding と同じ値を設定する。Tray を開いている間は、safeArea の下端に配置した下の欄（dock）の GeometryChangedEvent で設定し直す（端末を回転させたとき）。Tray の dismissed で、イベントの登録を解除する。 | バックエンドは選択された声を保持しないため、アプリが文ごとに ID を付ける。一覧の UI は、縦の一覧から 1 つを選ぶ、ChatGPT の Settings > Voice と、iPhone の設定 > Siri > 声をリファレンスにした。実装方法は、App UI の Navigation サンプルにある設定画面（RadioGroup に Radio を追加する）に合わせた。返答の途中でタップしたときに返答を停止するのは、試聴の音声が返答の音声と重ならないようにし、1 つの返答の途中で ID が変わらないようにするためである。音声認識を停止するのは、試聴の音声をマイクが拾って会話が始まることを防ぐためである。停止処理の完了を待つ理由は、次のとおりである。AIAvatar.StopChat は、停止処理の完了を待たずに戻る。その停止処理に含まれる OnStopAsync は、アバターの AudioSource を Stop する。そのため、試聴の合成が先に終わると、再生が始まった試聴の音声が停止されてしまう（合成の遅延を 0 秒にした場合、4 回とも 0.01 秒以内に停止された）。App UI には、Tray のセーフエリアを扱う設定が無い。設定し直すきっかけを、safeArea 要素ではなく dock で受け取っているのは、safeArea 要素は padding が変わってもサイズが変わらず、GeometryChangedEvent が発生しないためである（エディターで 21pt → 34pt に変更したとき、safeArea は 0 回、dock は 1 回だった）。 |
| 服装の切り替え（アプリ） | IMERIS.json の outfits に、服ごとの id、メニューに出す名前、ノード名、モーフ、ギミックを書く。素材リポジトリの vrm/IMERIS_outfits.vrm は、3 着（ルームウェア、メイド服、ホワイトコスチューム）の全ノードを含み、ルームウェアはグレー、ホワイト、ブラックの 3 色のノードを持つ。AvatarBootstrap が VRM を読み込んで AvatarProfile を当てたあと、CompanionScreen.SetOutfits が、VRM にノードが全部ある服だけを選べる服にする。PlayerPrefs（SrdCompanion.OutfitId）に保存した服が選べないか、服を選んだときの defaultOutfit（SrdCompanion.OutfitDefault）が、いまの defaultOutfit と違えば、defaultOutfit（roomwear）を着せる。着せる処理（AvatarProfile.Wear）は、選んだ服のノードの Renderer だけを有効にする（Imeris_underwear_stocking のように、複数の服に入るノードは、選んだ服に入っていれば有効にする）。モーフは、全部の服のモーフを 0 に戻してから、選んだ服のものを SkinnedMeshRenderer.SetBlendShapeWeight で当てる（メイド服では Imeris_body の Shrink_Shoulder -50 と、Imeris_underwear_stocking の Garter_x 100）。選べる服が 2 着以上あるときだけ、右上のメニューに「服装」を出し、声と同じ Tray に RadioGroup と Radio で並べる。行をタップすると、その場で着せ替えて保存する。返答と聞き取りは止めない。ELF-MN1 の範囲は、SceneBuilder が全部の服を表示したまま数える | VRM を読み直さないので、切り替えはその場で終わる（服ごとに別の VRM を読み直すと、ImmediateCaller で約 1.2 秒メインスレッドが止まり、アバターを待つ処理も組み直すことになる）。メイド服の作者のマテリアルは lilToon で、揺れものは VRChat の PhysBone なので、実行時に結合できない。そのため、tools/outfit で 1 回だけ変換した VRM を、素材リポジトリに置く（[development.md](development.md#服装の変換)）。Shrink_Shoulder を -50 にするのは、VRM の Imeris_body に SDK3 の値（50）が焼き込まれていて、作者の手順書（0 にする）に戻すためである。Unity は、ProjectSettings の legacyClampBlendShapeWeights が 0 なので、負の重みを切り詰めない。SRDViewSpaceScale は、服を切り替えても当て直さない（表示の途中では大きさを変えない）。全部の服を表示して数えるので、どの服でも箱からはみ出さない。いまの服の表示は、2 着の範囲で数えるため、0.4%（13.64 → 13.70）小さくなる。ギミック（OutfitGimmicks）は、着ているルームウェアの肩紐とニーハイのブレンドシェイプを、アプリの状態に合わせて動かす。肩紐は、着てから 15〜20 分後にずれ、利用者が話し始めると戻る。ニーハイは、日課の寝るアクティビティが Outro に入るとずれ、利用者が次に話し始めると戻る。時間と速さは、あいかわらぼの readme.txt と .anim の値である |
| 声色 | 返答の [face:名前] を、声色にも反映する。ChatdollKit は、[face:名前] を TTS の style に設定する（ModelController.ToAnimatedVoiceRequest）。アプリの ReportingSpeechSynthesizer が、それを /synthesize の style_info（styled_text に `[face:名前]`）として送信する。バックエンドの AniwaffleSpeechSynthesizer（AIAvatarKit の OpenAISpeechSynthesizer を継承）が、style_mapper と parse_style でタグを選び、文を `<happy>…</happy>` のように囲んで Aniwaffle に渡す。Joy は happy、Sorrow は sad、Angry は angry に対応する（angry は、同じ文を 3 回ずつ合成しても声の高さの差が再現せず、効果があるかどうかは不明である。タグは付けたままにしている）。Fun は、Aniwaffle に対応するタグが無いため、付けない。Neutral と、対応表に無い名前（Item 28 で追加する表情）にも、タグを付けない。style_info を送信しない古いビルド（349 以前）からの要求は、タグなしのまま合成する（style_info を送るのは、e07ecd6 を含む最初のビルド 350 からである。349 はアップロードしていない）。 | Aniwaffle は speed と instructions を無視し、声色は、input の中の感情タグでしか変えられない（docs/emotion-tags、docs/openai-compatible）。ChatdollKit の作者が用意した経路（style → 音声合成クラスが音声に反映する。VoicevoxSpeechSynthesizer などがこの方式）と、AIAvatarKit の作者が用意した経路（style_info → style_mapper → parse_style。VoicevoxSpeechSynthesizer などがこの方式）を、そのまま接続する。ChatdollKit の AIAvatarKitSpeechSynthesizer は style を送信せず、AIAvatarKit の OpenAISpeechSynthesizer は style_info を使わないため、どちらも継承して追加した。LLM に `<happy>` を出力させる案は、採用しなかった。ChatdollKit も AIAvatarKit も `<happy>` を取り除かないため吹き出しに表示されるうえ、ChatdollKit が文を区切る位置で、開始タグと終了タグが分かれるためである。 |
| 身振りと表情 | Anime Girl Idle Animations のうち、通常の待機 3 本（generic_01、calm_02、calm_01）と、身振り 15 個を使う。身振りの内訳は、待機に重ねる加算レイヤー 7 個（nod、nod_twice、shake_head、tilt_neck、laugh、surprise、look_away）と、1 回だけ再生する身振りと感情の姿勢 8 個（wave_hand、what、happy、angry、shy、rub_neck、sorry、listen）である。これらを、AnimatorBuilder が、ChatdollKit の Setup Animator と同じ構成（BaseParam と Additive Layer）で組み立て、AvatarGestures が ModelController.RegisterAnimation と AddIdleAnimation で名前を登録する。どのクリップをどの名前で使うかは、Avatars/IMERIS.json に書く。返答の [anim:名前] と [face:名前]（IMERIS の VRM の Joy、Fun、Angry、Sorrow、Neutral）は、ChatdollKit がそのまま解釈する。キャラクター定義（backend/character.md）に、使用できるタグの一覧を書く。うなずきと首振りの間だけ、Final IK の LookAtController の weight を 0 にする（LookAtIK が頭を見る人の方へ向け直すと、頭の向きの変化が打ち消されるためである）。会話の終了時（DialogProcessor.OnEndAsync）に ModelController.StartIdling を呼び出し、身振りを待機に戻す。返答のストリームでタグだけが先に届いた、音声の無い項目では、AIAvatar が設定する StartIdlingOnEnd を解除する（設定したままだと、身振りが始まる前に、待機アニメーションで上書きされた）。 | 購入済みの既製品、ChatdollKit の正規の API、Final IK の既存のフィールドを使う。sad（両手で顔を長く覆う）、wave_arms（腕が画面の端からはみ出す）、think（拳が目にめり込む）は、5-1 のレビューで除外した。concern（右の前腕が胸にめり込み、服の破片が表示される）と point（腕を振り下ろす途中で、胸の縁が裂ける）は、Item 31 の確認で、iPhone 14 Plus と iPad の原寸のスクリーンショットに破綻が見つかったため、除外した。wave_hand は、手を上げ始める 0.5 秒の時点の 1 フレーム（0.1 秒おきにキャプチャしたとき）で、胸の縁の線が小さく折れる。ただし、手は胸にめり込まず、等倍で動かした状態では見えないことをレビューで確認したため、残した。除外した名前の [anim:] が返答に付いても、ChatdollKit は未登録の名前としてスキップするだけで、会話は止まらない。Item 34 では、未使用のクリップから、rub_neck（AGIA_Idle_boyish_01_right_hand_on_neck。手は首の後ろではなく、頭の横、耳の後ろに行く）、sorry（AGIA_Idle_pitiable_01_right_hand_on_back_head）、listen（AGIA_Idle_calm_01_hands_on_back）の 3 本を追加した。等倍のレビューに合格したためである。listen は、iPhone と iPad の上半身の画面では腕がほとんど映らず、待機と区別が付かない（ELF-MN1 の全身表示では見える）。待機に混ぜるクリップは、当初 calm_02 と cute_01（AGIA_Idle_cute_01_hands_on_front）の 2 本だった。cute_01 は、クリップ全体で両手を肩の高さに上げ、手のひらを前に向ける。2026-12-17 にオーナーが「立ち姿に両手を上げるポーズがあるが、他のと差し替えて」「ニュートラルな状態でとる姿勢じゃない」と指示したため、cute_01 を待機から外し、listen と同じ calm_01 に差し替えた。cute_01 は、shy の身振りとしてだけ使う。proud（classy_01）と pout（look_away_angry）は、実際の LLM との 15 往復で 1 回も付かず、等倍のレビューもしていないため、見送った（ブランチ ymat19/more-gestures に残している）。cute_02 は、動作の開始時に胸の服が裂けて破片が表示されるため、除外した。what_01、swing_body、shake_body、laugh_down、turn_left、turn_right は、破綻は無いが、登録済みの身振りと重複するか、会話での用途が少ないため、登録しない。cat_01（袖口の帯の伸び）、energetic_03（力こぶの姿勢がキャラクターに合うか）、cute_03（全身の構図）は、確認が残っているため、保留にした。 |
| IMERIS の作者の表情 | 作者が VRChat 用に作ったパッケージ（IMERIS (SDK3).unitypackage）に含まれる表情の .anim から、モーフと Weight の組み合わせを IMERIS.json の faces にコピーする。読み込み時に、VRM の BlendShapeAvatar に BlendShapeClip として追加し、VRMBlendShapeProxy.Reinitialize() を呼び出す。VRM のファイルは変更しない。登録するのは 24 個である。いずれも、髪が欠ける問題の修正（「IMERIS のマテリアルの描く順」）を適用した状態で、ELF-MN1 の箱からはみ出さない。先に登録した 15 個は、iPhone（iPhone 17 Pro Max と iPhone 14 Plus の画面サイズで測定した）と iPad の画面で、記号が画面の端で切れない。追加した 9 個（Smile、Doya、Shy、Awawa、Nice、Sleep、emotion_question、emotion_music、emotion_yuge）が画面の端で切れるかどうかは、2026-12-15 に、ローカルのエディターでスクリーンショットを取得し、等倍で確認した。iPad の 2048×2732（縦）では、9 個とも切れない（Sleep の「zzZ…」は、右端の約 16 ピクセル手前まで来る）。オーナーの iPad15,7 の縦向き（1640×2360）では、Sleep の「zzZ…」の「…」が右端で切れ、ほかの 8 個は切れない。iPad15,7 の横向き（2360×1640）では、9 個とも切れない。iPhone 14 Plus（1284×2778）では、Smile、Doya、Shy、Awawa、Sleep、emotion_question、emotion_music の記号が切れ、Nice の「!」は切れない。emotion_yuge の薄い湯気が切れるかどうかは、スクリーンショットでは判断できなかった。オーナーの決定の原文は「切れたままで登録する（本番は iPad と ELF-MN1）」であり、切れるものも登録する。emotion_question のモーフ名は emotion_? である。しかし、? は ChatdollKit の LLMContentProcessor が文の区切りとして扱うため、返答のタグが途中で分割される。そのため、名前は emotion_question にする。VRM に既にある Angry は、新しく追加せず、プリセットのクリップの内容を、作者の表情に置き換える。音声の感情タグとの対応は、backend/face_emotions.json に書く。 | VRM の BlendShapeAvatar には Joy などしか無く、作者が作成した表情を、返答のタグから呼び出せなかった。組み合わせには、作者が作ったものをそのまま使い、独自には考えない。Heart は、モーフのほかに、舌のオブジェクトの Renderer を表示しており、BlendShapeClip では扱えない。エモートの記号を含む表情は、表示すると髪が四角く欠けていたが、「IMERIS のマテリアルの描く順」の修正で欠けなくなった。原因は次のとおりである。作者の VRM では、記号（Imeris_option_mtoon）と髪（Imeris_hair_mtoon）が、同じ renderQueue 3000 の TransparentWithZWrite であり、Unity がカメラからの距離で描画順を決める。MToon は、アルファ 0 のピクセルを、D3D11 のときにしか破棄しない（MToonCore.cginc の clip は、SHADER_API_D3D11 の中にある）。そのため、記号が先に描画されると、iOS の Metal では、記号の透明な四角形も深度を書き込み、あとから描画する髪が描かれない。修正方法は次の行に書く。 |
| IMERIS のマテリアルの描く順 | AvatarProfile が、IMERIS.json の materials（マテリアル名、MToon の Render Mode、Render Queue のオフセット）を、読み込み時に MToon の Utils.GetMToonParametersFromMaterial と SetMToonParametersToMaterial で適用する。記号（Imeris_option_mtoon）は ZWrite なしの Transparent（3000）に、髪（Imeris_hair_mtoon）と下着（Imeris_underwear_mtoon）は TransparentWithZWrite の 2501 にして、髪と下着を記号より先に描画する。MToon の Utils を呼び出すため、app/Assets/SrdCompanion/Runtime に SrdCompanion.asmdef を置く。 | 前の行の、髪が欠ける問題を修正するためである。記号を ZWrite なしの Transparent にすれば、透明な四角形は深度を書き込まない。作者の VRM では、髪と下着が 3000 で、MToon の TransparentWithZWrite の範囲（2501〜2550、MToon の Utils.cs）の外にあるため、範囲内に変更する。この順序は、作者が VRChat 用に作った lilToon のマテリアル（髪と下着 2450、記号 3000）と同じである。MToon.asmdef は autoReferenced: false であり、asmdef の無いコード（Assembly-CSharp）からは参照できない。Managed Stripping Level は設定しておらず、IL2CPP の既定の Minimal である。Unity の文書（managed-code-stripping/configure）に「Unity doesn't remove any user-written code」とあるとおり、asmdef に移したコードも削除されない。採用しなかった案と理由: 記号を Cutout にすると、湯気（emotion_yuge）が硬い白い粒になり、Tear の半透明の涙が消える。描画順を変えずに記号を Transparent にするだけでは、Angry の記号の上に髪が描画される。 |
| 椅子に座る身振り（Item 64） | IMERIS.json で seated を書いたアクティビティ（work）の間だけ、AvatarSeat が Unity の ParentConstraint で、アバターのルートを家具（Item 62）の SeatPoint（座面の中ほどの真下の床）に置く。座るクリップは、Root Transform の Bake Into Pose を Rotation、Position (Y)、Position (XZ) の 3 つともオンにし、Position (Y) は Based Upon Original にする（SceneBuilder が検査する。Position (XZ) の Based Upon は問わない）。家具は、VRSuya の「VRChat AFK 3種セット」の、アバター別の配置のプレハブから取り出した Working の木（机、椅子、ノートパソコン）を、アバターのルートの子に置き、アバターの Animator の同期レイヤーで、VRSuya の Working の Intro、Loop、Outro の Object のクリップのまま動かす。アバターも、VRSuya の Working の Intro、Loop、Outro の Action のクリップを順に再生する（椅子を出し、ノートパソコンを開いてから、タイピングする）。家具の大きさは VRSuya のプレハブのまま（Animator.humanScale を掛けない）。椅子と机は見る人の側へ 45 度向ける。Loop の間だけ、椅子の座面を UniVRM の SpringBone の Collider にして、エプロンの帯が座面を突き抜けないようにする（Intro と Outro の間は椅子が動き、Collider が帯をはじく）。Intro へは 0.5 秒で移り、Outro を最後まで再生してから、0.5 秒で次の状態へ移る（VRSuya の Animator Controller の値）。端末の画面は、ELF-MN1 と同じ部屋と倍率で映す（Item 74 の設計の 5 節。README の「構成」の「端末の画面」の行）。調べ物の間は LookAtIK を外さない。返答のタグ research は、IMERIS.json の work の tag と character.md に登録してある | 座る位置の Transform に利用者を置き、座る姿勢のアニメーションを再生するのは、VRChat の VRC Station のパターンである。端末の画面の構図は、ELF-MN1 と同じ計算で決める（Item 74 の設計の 5 節）。 |
| アバターのアクション（Item 74） | 姿勢と場所を持つ行動を、IMERIS.json の activities に 1 件ずつ書く（stand、work、drink、sleep）。stand は Anime Girl Idle Animations の待機 3 本、work、drink、sleep は VRSuya の「VRChat AFK 3種セット」の作業のモード、飲むモード、寝るモードで、Intro、Loop、Outro と家具のクリップ、遷移の値（VRSuya_AFK_ActionLayer.controller のモードごとの値）を持つ。AvatarActivity が、ベースのレイヤーの状態から、いまのアクティビティとフェーズを決め、AvatarSeat、AvatarLookAt、SrdViewSpaceFit、AvatarRoutine はこの値だけを読む。会話の無い間（ChatdollKit の AIAvatar の Sleep のモード）は、AvatarRoutine が IMERIS.json の routine（ポモドーロ・テクニックの周期。work と休憩（drink か stand）を交互に 4 回、そのあと sleep。長さと休憩の内容は、ステップごとに乱数で決める）を順に行う。手段は ChatdollKit の待機のモード（ModelController.AddIdleAnimation の mode と ChangeIdlingModeAsync）で、AIAvatar のモードと既定の秒数（conversationTimeout 10 秒、idleTimeout 60 秒）は変えない。話しかけられると待機のモードが "normal" に戻り、Loop から Outro を経て立つ（VRSuya の「AFK が切れたら Outro」と同じ）。日課の位置は PlayerPrefs に保存し、前面で動いている間だけ数える。sleep の Loop の間だけ、表情 Sleep（IMERIS の作者の表情）で目を閉じる（オーナーの了承は Item 74 の e2639） | ChatdollKit は待機のモードの API だけを、VRSuya は利用者がメニューで選ぶモードだけを提供し、会話の無い間に何をするかの定義はどちらにも無い。そのため、日課の順序と長さはデータ（routine）にし、数える処理だけを AvatarRoutine に置く。寝る動きを待機の抽選に混ぜる前の方式（Shimeji-ee と同じ）は、横になって 13 秒で起き、70 秒ごとに寝ることがあった（オーナーの「寝すぎだろ」） |
| 自発的な発話（Item 79） | ProactiveSpeech が 2 種類の合図を送る。短い間隔は、DialogProcessor.Status が Idling のまま 120〜240 秒（interval。数え直すたびに引き直す）経ち、その間に利用者の発話（SpeechAnalyzer の partial と turn）も無いとき、`AIAvatar.Chat("$proactive")` を送る。最後の利用者の発話から 600〜1200 秒（sleepAfter。利用者が話すたびに引き直す）経つと送らず、利用者が話すと再開する。長い間隔は、キャラが話し終えるたびに、端末の時計（DateTime.Now）で 60〜120 分後を引き直し、その時刻を過ぎて Idling のとき `AIAvatar.Chat("$proactive_long")` を送る。22:00〜8:00 は送らず、時間帯を出てから 1 回だけ送る。この境目は、開始と終了のそれぞれに ±30 分の一様乱数の幅を持たせ、時間帯を出るたびに引き直す。ELF-MN1 に接続している間は、時間帯の代わりに、SRDManagerBase.OnFaceTrackStateEvent（顔を追跡できたかを毎フレーム通知する）で人がいるかを見る。最後に true を通知してから 7 秒以内（presenceTimeout）は人がいるとみなし、いない間は、短い間隔も長い間隔も送らずに待ち、人がいる状態になったらすぐ送る。接続していない間は、検出できないので、人がいるものとして時間帯を使う。人がいる状態といない状態が切り替わるたびに、ログに出す。人の状態は、合図の文字列に " present=<人が来てからの秒> absent=<来る前にいなかった秒>" を付けてバックエンドに渡す（ELF-MN1 に接続している間だけ）。server.py の presence_line が、これを文にしてプロンプトに入れる。人が来てから 60 秒以内（ARRIVED_WITHIN_SECONDS）は「いま来たところ」とし、来たことを踏まえた一言にするよう指示する。それより長いときは「（参考）前からいる」とし、話しかけの内容に反映しなくてもよいと伝える（オーナーの指示: 「今来た」のときは、それに基づいた発話が望ましい。それ以外は参考情報）。バックエンドは、server.py の `on_before_llm` で合図を backend/proactive.md と proactive_long.md の本文に置き換え、通常の返答と同じ経路で話させる。長い合図の本文には、現在時刻（日本時間）、利用者が最後に話してからの時間（server.py のプロセスが終了して値が消えたときは省く）、利用者が返事をしていない回数を入れる。合図は、ChatdollKit の BackgroundRequestPrefix（`$`）で始まるので、利用者の吹き出しが出ない | Open-LLM-VTuber の Proactive Speak（IDLE から一定の秒数で合図を送り、バックエンドがプロンプトに置き換える）と、Amica の Amica Life の sleep（最後の入力から一定の秒数で自発的な動作を止める）に倣う。長い間隔は astrbot_proactive_reply の random_interval と sleep_hours に倣い、時間は「時間周りはランダム性を持たせろ」（オーナーの指示）により、すべて一様乱数にした。短い間隔の最小値は伺か（sanajk）の既定値 120 秒、sleepAfter の最小値は ChatdollKit の LLMServiceBase.contextTimeout の 600 秒で、最大値は最小値の 2 倍（SillyTavern の Extension-Idle と astrbot_proactive_reply に倣う）。時間帯の境目の幅は、調べた実装がどれも固定の時刻で手本が無いので、オーナーの指示で足した。人の検出は、AITuberKit の presence（顔を見失ってから presenceDepartureTimeout の 7 秒は人がいるとみなす）に倣い、検出の元を iPad の前面カメラではなく Sony の SDK の顔の追跡にした（カメラを使う機能が README の「仕様」に無いため）。ELF-MN1 の正面にいない人は、「いる」とみなされない。ChatdollKit の AIAvatar に、利用者の発話が無い間に話す機能は無く、数える処理だけを自前にした |

## ChatdollKit に重ねている所

ChatdollKit（v0.8.16、app/Assets/ChatdollKit/VENDOR.md）は、改変せずにコピーしている。動作を変えたい箇所は、公開されている delegate に、元の処理を残したまま処理を追加するか、継承でメソッドを置き換えている。ChatdollKit をバージョンアップするときは、次の表の箇所で、元の動作が変わっていないかを確認する。問題が修正されていれば、こちらの対処を削除する。動作が変わっていれば、処理が二重に適用されないかを確認する。

| 重ねているクラス | 重ねる先 | 何への対処か | 上げるときに見る所 |
|---|---|---|---|
| AvatarGestures | DialogProcessor.OnEndAsync | 会話の終了時に ModelController.StartIdling を呼び出し、身振りを待機に戻す。ModelController.AnimatedSay は、話し終えたあと、再生中の身振りの残り時間だけ待ってから待機に戻す。そのため、感情の姿勢が、音声認識の再開後も続いていた | AnimatedSay が待機に戻す方法。AIAvatar が Awake で設定する OnEndAsync |
| AvatarGestures | LLMContentProcessor.HandleSplittedText | 返答のストリームでタグだけが先に届くと、LLMContentProcessor がそれを音声の無い項目として切り分け、AIAvatar がその項目に StartIdlingOnEnd を設定する。そのため、身振りが始まる前に、待機アニメーションで上書きされていた。音声の無い項目では、StartIdlingOnEnd を解除する。あわせて、再生した身振りと表情の名前をログに出力する | LLMContentProcessor が文を切り分ける処理と、AIAvatar が StartIdlingOnEnd を設定する条件 |
| CompanionScreen | DialogProcessor.OnErrorAsync | 返答を受信できなかったことを、画面に表示する。AIAvatar が Awake で設定する既定の処理（エラー時に音声と表情を返す）は残す | AIAvatar の Awake の OnErrorAsync |
| ReportingSpeechSynthesizer | AIAvatarKitSpeechSynthesizer を継承し、DownloadAudioClipAsync(text, parameters, token) と GetCacheKey をオーバーライドする | 基底クラスは、POST /synthesize が失敗しても、LogError に出力して null を返すだけで、OnErrorAsync が呼ばれない。そのため、失敗を画面に表示する。また、基底クラスは [face:名前]（parameters["style"]）を送信しない。そのため、要求の本文を組み立て直して style_info を追加し、送信は基底クラスの DownloadAudioClipAsync(url, data, headers, token) を呼び出して行う。選択した声の ID も、style_info の voice に追加する。基底クラスの SpeechSynthesizerBase は、合成した音声を、文と parameters をキーにしてキャッシュし、再利用する。声の ID はそのキーに含まれないため、GetCacheKey で、キャッシュのキーに声の ID を追加する。さらに、SpeechSynthesizerBase はキャッシュのキーを、警告（`Download task ends with no cache: `、`Download task for … timed out.`、`Download task for … canceled.`）と Debug.Log（`Return cached audio clip: `、`Start downloading: `、`Return downloaded audio clip: `、`Download task for … ends.`）に出力し、どちらも Sentry の構造化ログに送信される。AIAvatarKitSpeechSynthesizer.GetCacheKey が返すキーは返答の文を含むため、そのキーに声の ID を足した文字列を、HMAC-SHA256 の 16 進（64 文字）にして返す。HMAC の鍵は、起動ごとに RandomNumberGenerator で 32 バイトを生成し、保存もログ出力もしない。キーはプロセスの中の audioCache と audioDownloadTasks でしか使わないため、起動ごとに変わっても動作は同じである。鍵の無い SHA-256 は、短い文を候補の文のハッシュと比べて推測できるため、採用しなかった。SpeechSynthesizerBase.GetCacheKey と同じ string.GetHashCode（32 ビット）は、audioCache を起動から保持し続けると、異なる文が同じキーになって別の文の音声が鳴る確率を無視できないため、採用しなかった | 基底クラスが作る要求の本文（text、language）と、空の文の判定。この 2 つは、こちらにコピーしているため、基底クラスが変わっても気付けない。AIAvatarKitSpeechSynthesizer.GetCacheKey の実装（現在は、style と文を `{style}: {text}` の形式でつないだ文字列） |
| ReportingSpeechSynthesizer | Application.lowMemory と DialogProcessor.OnEndAsync | ChatdollKit の SpeechSynthesizerBase は、合成した返答の音声の AudioClip を audioCache に保持したまま解放しない。そのため、メモリが、アプリを終了するまで増え続ける。Unity の Application.lowMemory（iOS の applicationDidReceiveMemoryWarning に対応する）を受けたら、audioCache の全部の AudioClip に Object.Destroy を呼び、そのあと ClearCache を呼ぶ。ClearCache だけでは、Dictionary が空になるだけで、AudioClip のメモリは減らない（Unity 6000.3.30f1 のエディタで、50 本を読み込んで計測した）。会話の途中で解放すると、先読みした文の音声が鳴らなくなる。そのため、DialogProcessor.Status が Idling のときだけ、その場で解放する。Idling でなければ、DialogProcessor.OnEndAsync に重ねた処理で、token が取り消されていない（最後まで終わった会話の）ときに解放する。割り込みと「止める」で取り消された会話では解放せず、次に最後まで終わった会話で解放する。AIAvatar が Awake で設定する OnEndAsync は残す。メモリ不足の通知が無い間は、会話をまたいで同じ文の音声を再利用する動作は変わらない | DialogProcessor が Status を Idling に戻す時期と、OnEndAsync を呼ぶ時期（DialogProcessor.StartDialogAsync の finally）。SpeechSynthesizerBase の audioCache（protected）と ClearCache。AIAvatar が Awake で設定する OnEndAsync |
| SentryFilter | Sentry の SetBeforeSendLog（ChatdollKit の LogWarning のメッセージを前方一致で調べる） | ChatdollKit の AIAvatarKitService.ReceiveData は、SSE の 1 行が 2 回の受信に分かれると、JSON として解釈できなかった行（返答の文の一部）を、`Deserialize error: ` で始まる警告に出力する。警告は構造化ログとして Sentry に送信されるため、会話の本文を送信しない決まり（[delivery.md](delivery.md#ログ収集)）に反する。`Deserialize error: ` で始まる構造化ログは、送信しない。Sentry の SDK は、送信しなかった数を client report に数える。SSE の行が分かれたときに返答の文が欠ける問題は、修正していない（修正するには、ChatdollKit の StartStreamingAsync と ReceiveData をコピーして書き換えることになる） | AIAvatarKitService.cs の ReceiveData の catch にある LogWarning のメッセージ。メッセージが変わると前方一致に該当しなくなり、返答の文の一部が Sentry に送信される状態に戻る |
| SentryFilter | Sentry の SetBeforeSend（ChatdollKit の LogError のメッセージを前方一致で調べる） | 停止したときのキャンセルを、ChatdollKit が catch して LogError に出力するため、Sentry のエラーになる。次の 2 つのメッセージで始まるイベントは、送信しない。"Error at Say: The operation was canceled."（SpeechController.cs の Say の catch）と、"Error occured while processing AIAvatarKit text-to-speech: System.OperationCanceledException"（AIAvatarKitSpeechSynthesizer.cs の DownloadAudioClipAsync の catch） | 2 つの catch にある LogError のメッセージ。メッセージが変わると前方一致に該当しなくなり、キャンセルのたびに Sentry のエラーになる状態に戻る。キャンセルが TaskCanceledException で発生した場合も、該当しない |
| SentryFilter | Sentry の SetBeforeSend と SetBeforeSendLog（ChatdollKit の LogError のメッセージを前方一致で調べる） | ChatdollKit の AIAvatarKitStreamDownloadHandler は、aiavatar が返した type が error の JSON の行を、`Error in AIAvatarKit: ` に続けてそのまま AIAvatarKitService の LogError に出力する。JSON は context_id（会話の鍵）と session_id を含み、Sentry のイベントと構造化ログの両方に送信されていた（SRDCOMPANION-APP-B）。イベントは送信するが、メッセージを固定の文字列 `Error in AIAvatarKit` に置き換える。構造化ログは送信しない。SentryLog の Message は init 専用で、SetBeforeSendLog の中で書き換えられないためである。失敗した会話は、時刻で backend のログと突き合わせて特定する。Sentry の Unity SDK 4.13.0 は、エラーイベントを間引くか（EnableErrorEventThrottling）を、SetBeforeSend より前に、置き換える前のメッセージで判定する（UnityApplicationLoggingIntegration の ProcessError）。context_id は会話ごとに異なるので、このエラーは間引かれない | AIAvatarKitService.cs の AIAvatarKitStreamDownloadHandler にある `Error in AIAvatarKit: ` のメッセージ。メッセージが変わると前方一致に該当しなくなり、context_id と session_id が Sentry に送信される状態に戻る |
| ConversationContextStore | AIAvatar.GetPayloads と、DialogProcessor.LLMServiceExtensions.OnStreamingEnd（先に設定されていた処理は残す） | AIAvatarKitService は、context_id をメモリー上にしか保持しないため、アプリを開き直すと新しい会話になる。そこで、成功した返答の llmSession.ContextId を PlayerPrefs に保存する。ChatdollKit が context_id を保持していない間（起動してから返答を受信するまで、contextTimeout で破棄したあと、返答を取り消した要求のあと）は、要求のたびに、CustomParameters の context_id に設定する。CustomParameters は、AIAvatarKitService が設定する context_id を上書きするので、ChatdollKit が保持している間は設定しない。起動後の最初の要求だけに設定していたときは、10 分以上話さなかったあとに割り込みで返答を取り消し続けると、要求のたびに新しい会話になり、取り消した発話が AI の会話に入らなかった（ビルド 503、Item 36）。OnStreamingEnd は、要求のたびに LLMServiceExtensions から設定し直されるため、LLMServiceExtensions の側に設定する | AIAvatarKitService.StartStreamingAsync が、context_id と CustomParameters を要求に設定する順序（現在は CustomParameters があと）。GetContextId の contextTimeout の判定。DialogProcessor が OnStreamingEnd を呼び出す条件（現在は、成功した返答だけ）と、SetExtentions |
| SpeechAnalyzerListener | ISpeechListener.StopListening と StartListening（MicrophoneMuteBy が None なので、AIAvatar は対話の前後に呼び出さない） | 呼ばれたらログを 1 行出力し、音声認識の状態は変えない（前述の「返答の処理中と再生中の発話」） | AIAvatar の OnRequestRecievedAsync と OnEndAsync が、MicrophoneMuteBy が StopListener のときだけ StopListening と StartListening を呼び出すこと |
| SpeechAnalyzerListener | DialogProcessor.OnEndAsync | 対話の終わりに SrdSpeech_DialogEnded を呼び出し、VAD の開始を数え始める位置を進める（前述の「VAD による区切り」の「対話の終わり」）。MicrophoneMuteBy を None にしてから、AIAvatar が StartListening を呼び出さなくなったためである | DialogProcessor が OnEndAsync を呼び出す時点（StartDialogAsync の finally）。AIAvatar が Awake で設定する OnEndAsync |
| SpeechAnalyzerListener | ISpeechListener.ChangeSessionConfig（AIAvatar が、Awake と、状態が変わるたびに呼び出す） | 発話の終了を判断する値（無音時間と最短の録音時間）を、ChatdollKit の AIAvatar の既定値として受け取り、Swift に渡す。最長の録音時間は使わない（前述の「発話の区切り」） | AIAvatar の Awake と Update で ChangeSessionConfig を呼び出す箇所と、その引数（conversation と idle の、3 つずつのフィールド）。RecordingSession が、無音・最短・最長をどう使うか |
| SpeechAnalyzerListener | SpeechController.AudioSource の isPlaying（SpeechController.Say が、次の文の再生を待つ条件） | 返答の再生の開始と終了をログに出力し、その間の入力音量を Swift に測らせる（前述の「返答の再生中だけの入力音量」） | SpeechController.Say が、AudioSource.PlayOneShot で再生し、isPlaying の間待つ処理 |
| FaceBlendShapeSum | VRMFaceExpressionProxy.Update（ChatdollKit）が使う、UniVRM の VRMBlendShapeProxy.ImmediatelySetValue | 表情を切り替える間、VRMFaceExpressionProxy は、すべてのクリップに ImmediatelySetValue で値を書き込む。UniVRM は、クリップのモーフを上書きし、加算しない。モーフを共有するクリップの組（IMERIS で 87 組。作者の表情を追加した f89a956 から、ビルド 350 以降）では、並び順が後ろのクリップの値が残り、切り替え先の表情が描画されなかった（Smile → Joy の eye_joy が 0/100）。そこで、LateUpdate で、全クリップの現在の値を、VRMBlendShapeProxy の AccumulateValue と Apply（加算して書き込む）で適用し直す。uLipSyncBlendShape（口の母音のモーフ）と VRMBlink（まばたきの Blink）は、どちらも LateUpdate（実行順 0）で書き込む。これらがあとから書き込めるよう、実行順を -100 にする | VRMFaceExpressionProxy.Update が ImmediatelySetValue のままかどうか（加算する実装になっていれば、こちらの対処を削除する）。UniVRM の BlendShapeBindingMerger の AccumulateValue と Apply が、加算のままかどうか。uLipSyncBlendShape の updateMethod（LateUpdate）、VRMBlink が Blink を書き込む箇所（LateUpdate）、それぞれの実行順 |

AvatarGestures.Register は、AvatarBootstrap.Start が 1 回だけ発行する AvatarReady から呼び出される。2 回呼び出すと、上の 2 つの処理が二重に登録される。そのため、アバターを読み込み直す実装にするときは、Register が 1 回だけ実行されるようにする。

## 実機で最初に確認すること

次の点は、ドキュメントからは判断できない。結果が想定と異なると、構成が変わる。そのため、[ロードマップ](roadmap.md)の、該当する機能を実装するフェーズで確認する。

| 確認すること | 外れた場合 | いつ |
|---|---|---|
| Unity が再生した音声を、iOS のエコーキャンセルで除去できるか（アバター自身の音声で、割り込みが誤って発生しないか） | 返答の音声も Swift 側の AVAudioEngine で再生し、リップシンク用の音量だけを Unity に返す（2〜5 日の追加） | 5-2 |
| SRD プラグインが、起動後に ELF-MN1 を抜き差ししても復帰できるか | iOS の外部アクセサリーの通知を監視し、自前で再接続する（1 日程度） | 3 |
| ELF-MN1 の電源を入れたときに、このアプリが起動するか。SrdDisplaySwitch は、ELF-MN1 と接続したとき（OnSRDManagerReadyEvent）に、表示を切り替えたあとで、PortraitSRDManager.SetIOSAutoLaunchApplicationName に Bundle ID（Application.identifier）を渡す。渡した名前の種類、値、戻り値を、「[SRD] 自動起動のアプリを設定した」の行に出力する。SRD プラグインの文書は「Application name」とだけ書いており、形式を示していない。C# の側は、文字列を加工せずにネイティブ（iOS の静的ライブラリ）に渡す。ネイティブの実装は読んでおらず、ライブラリに含まれる文字列にも、形式の手がかりは無い | 次のビルドで、表示名（SrdCompanion）を渡す。1 回の起動で両方を続けて渡すと、後の値で上書きされ、どちらが有効だったか分からない。そのため、ビルドを分ける | 6（Bundle ID を渡す実装で、2026-12-17 にオーナーが確認した。Item 42） |
| ビルド 459、460 が didEnterBackground で送った BlackScreen が、ELF-MN1 に残っているか。BlackScreen を送る処理は、オーナーの指示（Item 42 の e1651）で外した。アプリを終了して ELF-MN1 の電源を入れ直しても BlackScreen が残るかは、SRD プラグインの文書に記載が無い。SrdDisplaySwitch は、接続した時点で ELF-MN1 が返した表示モードを「[SRD] 接続した時点で ELF-MN1 が返した表示モード」の行に出力し、そのあと Normal を送る | 接続しても Normal に戻らなければ、別の方法を調べる | 6（Item 42） |
| 端末のロックの間だけ ELF-MN1 を黒一色にできるか。オーナーは、スリープのときにだけ ELF-MN1 を黒一色にすることを求め（Item 42 の e1651）、黒が残る場合があることを了承した（e1747）。ビルド 463 では、スリープと推定した区間に `UIApplicationProtectedDataWillBecomeUnavailable` と `UIApplicationProtectedDataDidBecomeAvailable` が届き、willResignActive と didEnterBackground は届かなかった。ホーム画面への移動では、その逆だった。その区間では Unity のフレームが 4.1 秒止まったが、SrdScreenDisplay.mm がメインキューに積んだ C# のコールバックは実行された。そこで SrdDisplaySwitch は、前面で接続している間に Will が来たら、このコールバックで `PortraitSRDManager.SetScreenDisplayMode` に BlackScreen を渡し、Did かライフサイクルの通知が来たら Normal を渡す。「[SRD] アプリの通知」の行に、送った結果と所要時間、`UIApplication.applicationState`、バックグラウンドかロック中かを出力する。確認するのは 3 つである。ロック中のコールバックで BlackScreen が True を返すか、と所要時間。ロックを解除すると Did が必ず来るか。バックグラウンドの間にロックと解除をしたとき、通知が Will、Did の順で届くか | Did が来ないか、Did、Will の順で届いて前面で黒が残るなら、ログを見てから対応を設計し、オーナーに報告する。BlackScreen が False なら、ロック中は main と同じく最後のフレームのまま | 6（Item 42） |

## MVP の進め方

互いに無関係なコアを同じ回に含めない単位で TestFlight にデプロイし、オーナーが実機で確認してから、次の機能を追加する。回の分け方の原則と進捗は、[roadmap.md](roadmap.md) に書いている。
