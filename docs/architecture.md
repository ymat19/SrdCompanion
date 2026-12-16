# 構成

2026-12-13 に決定した、MVP を実装する前の時点での、アプリとバックエンドの役割分担である。図では、色で次の 3 つを区別している。既製品をそのまま使う部分（灰）、既製品を設定だけで使う部分（緑）、自前で実装する部分（青）。

## アプリとバックエンドの分担

アプリの基盤には、ChatdollKit を使う。アプリで自前で実装するのは、次のものである。

- マイクの音声を ChatdollKit の MicrophoneManager に渡す接続（SrdMicrophone。話し終えたかの判断と音声認識は、バックエンドの AIAvatarKit が行う）
- ELF-MN1 と端末画面の切り替え
- ELF-MN1 の View Space にアバターを収める計算
- ビルド時の VRM インポートと、実行時に UniVRM で読み込んだ VRM を ChatdollKit に渡す数行
- あとから追加した UI（CompanionScreen）、身振りの登録（AvatarGestures）、アバターごとの設定の適用（AvatarProfile）、部屋（RoomFaces）
- ChatdollKit と Sentry の処理を拡張するクラス（後述の「ChatdollKit に重ねている所」）

すべての一覧は、README の「構成」にある。

バックエンドでは、AIAvatarKit の HTTP サーバー（AIAvatarHttpServer）をそのまま起動する。Aniwaffle は、AIAvatarKit の OpenAI 互換の音声合成クラスから利用する。自前で実装するのは、サーバーの起動スクリプト、キャラクター定義、表情を声色に反映するためにその音声合成クラスを継承した数行、および Claude への中継サーバーである。中継サーバーは、Agent SDK を常駐させ、OpenAI 互換のエンドポイント POST /v1/chat/completions で、トークン単位でストリーミングする。claude-code-openai-wrapper は、返答の全文がそろうまで何も返さないため、音声会話では無言の時間が生じる。そのため、使わない。バックエンドは、api と relay（Claude への中継）の 2 つのサービスで構成する。実装と実測値は [backend.md](backend.md) に書いている。

api には、マイクの音声を受け取って、音声認識と発話の区切りを行う WebSocket のエンドポイント /ws/stt もある（Item 47 の再設計）。AIAvatarKit の StreamSpeechRecognitionServer、SileroStreamSpeechDetector、AGCFilter、turn end gate（FillerOnlyTurnEndGate と NamoTurnEndGate）を、既定の値で組み合わせたものである。自前で実装するのは、sherpa-onnx の ReazonSpeech を AIAvatarKit の SpeechRecognizer に載せるクラスだけである。アプリは、ChatdollKit の AIAvatarKitStreamSpeechListener で、マイクの音声をここに送信する（後述の「1 回の会話で起きること」）。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230

  subgraph phone["iPad / iPhone アプリ（Unity 6.3・Built-in RP）"]
    STT["マイクの接続（SrdMicrophone）<br/>Swift＋C#：マイクの音声を MicrophoneManager に渡す"]:::custom
    CDK["ChatdollKit v0.8.16<br/>会話制御・割り込み・タグ解釈・吹き出し"]:::config
    VRM["UniVRM 0.x ＋ uLipSync<br/>描画・まばたき・リップシンク"]:::stock
    IDLE["待機モーション<br/>AnimeGirlIdleAnimations・視線"]:::config
    SW["表示切り替え<br/>ELF-MN1 の接続を見てカメラを切り替える"]:::custom
    SRD["Sony SRD プラグイン v3<br/>PortraitSRDisplayManager"]:::stock
    INJ["VRM インポート（ビルド前のスクリプト）<br/>素材リポジトリ → StreamingAssets"]:::custom
  end

  subgraph be["バックエンド（Docker Compose：api と relay）"]
    AAK["AIAvatarKit AIAvatarHttpServer<br/>/chat（SSE）・/synthesize・会話履歴（SQLite）"]:::config
    STTS["AIAvatarKit StreamSpeechRecognitionServer<br/>/ws/stt：Silero VAD・AGCFilter・turn end gate・ReazonSpeech"]:::config
    SRV["server.py と character.md<br/>STSPipeline と AIAvatarHttpServer の組み立て・キャラクター定義"]:::custom
    TTSA["Aniwaffle 接続<br/>OpenAI 互換の音声合成を継承し、表情の style_info を感情タグにする"]:::config
    LLM["Claude 中継（relay.py）<br/>Agent SDK を常駐させ、POST /v1/chat/completions でトークン単位に流す<br/>サブスクの OAuth トークンを使う"]:::custom
  end

  ELF["ELF-MN1"]:::stock
  AW["Aniwaffle（Nagi）"]:::stock
  CL["Claude"]:::stock
  ASSET["SrdCompanion-assets<br/>VRM・SRD・FinalIK・署名"]:::stock

  STT -->|"マイクの音声"| CDK
  CDK --> VRM
  IDLE --> VRM
  SW --> SRD
  SRD -->|"USB-C"| ELF
  INJ -.->|"ビルド時"| VRM
  ASSET -.-> INJ
  CDK <-->|"HTTP＋Bearer"| AAK
  CDK <-->|"WebSocket＋Bearer<br/>音声を送信し、確定した文を受信"| STTS
  SRV --- AAK
  SRV --- STTS
  AAK --> TTSA --> AW
  AAK --> LLM --> CL
```

## 1 回の会話で起きること

音声は、バックエンドの /ws/stt に送り、バックエンドが話し終えたかの判断と認識を行う。返答は、文ごとに SSE で受信する。文ごとに合成した音声を受信し、順に再生するため、全文の生成を待たずに話し始められる。利用者が話しかけると、認識の途中結果を受信した時点で再生と生成を停止し、次の発話の処理に移る。この割り込みは、[ロードマップ](roadmap.md)の 5-2 で実装する。現在の main では、AIAvatar が要求を受けた時点から対話が終わるまで、マイクの音声を /ws/stt に送らない（SrdMicrophone が音声を渡さず、ListenerSession がサーバーのセッションを破棄して接続し直す。ChatdollKit の MicrophoneMuteBy は None である。後述の「返答の処理中と再生中の発話」）。

会話履歴は、バックエンドの api が、SQLite に context_id ごとに保存する。問い合わせのたびに、新しい順に 100 行（50 往復）までを LLM に渡す。履歴に有効期限は設定していない（[backend.md](backend.md)）。アプリでは、サーバーが返した context_id を、ChatdollKit の AIAvatarKitService がメモリー上に保持し、10 分間発話が無いと破棄する（contextTimeout 600 秒）。あわせて、ConversationContextStore が、成功した返答の context_id を Unity の PlayerPrefs に保存し、次回の起動後、最初の要求に付与する（ChatdollKit が context_id を保持していない間だけ）。そのため、アプリを開いたまま 10 分間発話が無いと、新しい会話になる。一方、アプリを閉じて開き直した場合は、10 分を過ぎていても、前の会話の続きになる（保存した値は、経過時間を確認せずに、起動後の最初の要求に付与するため）。サーバーに無い context_id を付与した場合（ボリュームを再作成した場合など）は、サーバーが新しい context_id を返し、保存した値もそれで上書きされる（エラーにはならない）。アプリを再インストールすると PlayerPrefs が消え、新しい会話になる。

オーディオセッション（AVAudioSession）は、マイクを扱う Swift 側（SrdMicrophone.swift）の 1 か所で設定する。playAndRecord の既定の出力先は、受話口である。そのため、defaultToSpeaker を指定して、Unity が再生する返答の音声を内蔵スピーカーから出力する。Unity の Player Settings にある Prepare iOS for Recording と Force iOS Speakers when Recording は、Swift の設定と同じ内容（録音あり、スピーカー出力）にそろえている。Unity が自分でセッションを設定し直すときに、Swift の設定と食い違わないようにするためである。設定を決めるのは、あくまで Swift 側である。

AVAudioSession の設定か有効化（setCategory か setActive(true)）に失敗しても、音声認識を停止したままにしない。アプリがフォアグラウンドにいる間に、再設定と再有効化を試みる。

- **起動直後**: 失敗しても run を抜けず、通知の登録と 250ms ごとの確認に進む。実際に起きた例は Sentry の SRDCOMPANION-APP-7（ビルド 368、setActive が 561015905 で失敗）。
- **再有効化のタイミング**: フォアグラウンドに戻ったとき（didBecomeActive）と、フォアグラウンドにいて割り込み中でなければ、250ms ごとの確認のたびに、setCategory と setActive を呼び直す。回数や時間で打ち切らない。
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

発話の区切り（話し終えたと判断して、文を ChatdollKit に渡す時点）と音声認識は、バックエンドの AIAvatarKit が行う（Item 47。設計は drum の item47-redesign.md）。アプリは、ChatdollKit に同梱の AIAvatarKitStreamSpeechListener で、マイクの音声を `/ws/stt` に送り続け、サーバーが返す確定の文を ChatdollKit の AIAvatar に渡す。

- **経緯**: ビルド 422 までは、端末の SpeechAnalyzer で認識し、無音の長さ（AIAvatar の既定値。会話中 0.4 秒、待機中 0.3 秒）と sherpa-onnx の VAD で区切っていた。無音の長さだけで決める方式は、VAD が正しく動いても、話の途中の間で区切った（ビルド 422）。ELF-MN1 のマイクでは、VAD が発話を検出しないこともあった（ビルド 414）。無音の長さ以外で判断する方法（turn end gate）を提供しているのは、調べた範囲では AIAvatarKit だけだった。
- **マイクの音声**: Swift プラグイン（SrdMicrophone.swift）が AVAudioEngine で録り、16000Hz、1ch、Float32 に変換してためる。C# の SrdMicrophone は、ChatdollKit の IMicrophoneProvider を実装する。MicrophoneManager が Start で作らせる 1 秒のループの AudioClip に、ためた音声を GetPosition の中で書く（SetData）。MicrophoneManager の SampleRate は 16000 にする。AIAvatarKitStreamSpeechListener は、MicrophoneManager の OnSamplesReceived から音声を受け、512 サンプルごとに Int16 の PCM を base64 にして送る。
- **Unity の Microphone API を使わない理由**: MicrophoneManager の既定は Unity の Microphone API である。iOS で ELF-MN1 のマイク（in=USBAudio）から録るかは、Unity の文書（Microphone、Microphone.devices、Microphone.Start、Microphone.GetDeviceCaps）に書かれていない。Swift の経路は、実機で ELF-MN1 のマイクから録れている。
- **ためる量**: Swift は、C# が読むまで音声をためる。上限は 1 秒（AudioClip の長さ）で、Unity のフレームが止まって読まれない間は、古い音声から破棄する。
- **接続先**: WebSocketUrl は、BACKEND_URL のスキームを ws か wss に替え、`/ws/stt` を付けたもの。ApiKey は APP_TOKEN（Listener は Authorization ヘッダーで送る）。SceneBuilder が設定する。
- **値**: 無音時間などの値は、サーバーの側で決める。AIAvatarKitStreamSpeechListener.ChangeSessionConfig は何もしない（AIAvatar が会話の状態ごとに呼ぶと、警告を 1 行出す）。
- **途中経過**: 吹き出しの途中経過は、サーバーが返す partial を、Listener の OnPartialRecognized で表示する。サーバーが partial を送信するのは、声が 0.05 秒（segment_silence_threshold）とぎれ、発話の先頭からそこまでを認識し終えた時点である（aiavatar 0.9.2 の sts/vad/stream.py）。とぎれずに話している間は、吹き出しを更新しない。ビルド 422 までは、端末の SpeechAnalyzer の volatile の結果を、話している間に逐次表示していた。この違いは、AIAvatarKit の動作として受け入れる。
- **発話の最長**: 1 回の発話は 20 秒までである（バックエンドの max_duration。AIAvatarKit の既定は 10 秒）。録音が 20 秒に達すると、サーバーは、最後に声がとぎれた位置までを認識した文で確定し、セッションを初期化する。その位置より後の音声は、文に含まれない。確定を受けたアプリは要求を送信し、返答の間は音声を渡さないので、後続の発話は破棄される。20 秒の間に声が一度もとぎれなかった場合は、認識した文が無いので、サーバーは何も送信せずに録音を破棄する。ビルド 422 までは、sherpa-onnx の VAD に最長 20 秒（maxSpeechDuration）を設定していた。VAD が発話区間の終わりを返した時点で、そこまでに渡した音声の全体を認識した文で確定していた（SrdSpeech.swift の finishTurnByVad）。違いは 2 つある。1 つ目は、確定する文に入る範囲である。20 秒の時点までだったものが、最後に声がとぎれた位置までになる。2 つ目は、上限が掛かる発話である。VAD が検出した発話だけだったものが、すべての発話になる。
- **接続と切断**: Listener の StartListening、StopListening、ResetSession は、ListenerSession だけが呼び出す（Listener の AutoStart は false）。Listener は、切断を検出せず、接続に失敗してもそのままになる。失敗を通知するイベントやコールバックも無い（ChatdollKit v0.8.16）。そこで ListenerSession が、毎フレーム、Listener の private のフィールド webSocketAdapter と、その WebSocketClient が保持する ClientWebSocket の State を、リフレクションで読む。聞き取り中（IsRecording が true）に State が Open でなければ、ResetSession を呼び出し、新しい session_id で接続し直す。同じ session_id で接続し直すと、サーバーに残った古い接続の終了処理が、新しい接続の登録を削除するためである（aiavatar 0.9.2 の adapter/stt/server.py）。
- **接続の失敗**: 接続に失敗した場合は、3.1 秒後に接続し直す。失敗が続く間は、間隔を 1.618 倍ずつ、90 秒まで延ばす。値は、Python の websockets 17.4 が再接続に使う値である（[client.py](https://github.com/python-websockets/websockets/blob/17.4/src/websockets/client.py) の BACKOFF_MIN_DELAY、BACKOFF_FACTOR、BACKOFF_MAX_DELAY）。失敗のたびに、Listener がログに error を 1 行出す（Failed to connect WebSocket）。画面は、IsRecording が false の間、聞き取り中ではなく準備中の表示になる（CompanionScreen.PhaseOf）。「声を聞き取れませんでした」は出ない。
- **フィールドを読めないとき**: ChatdollKit の更新でフィールドの名前か型が変わると、リフレクションで読めなくなる。その場合、ListenerSession は、error を 1 行出して StartListening を 1 回だけ呼び出し、切れても接続し直さない。
- **検出できない切断**: 相手から Close も RST も届かない切断（Wi-Fi の途絶）では、State は Open のままで、通信が戻るまで検出できない。その間、画面は聞き取り中の表示のままである。サーバーは、ping に応答しない接続を閉じるので、通信が戻った時点で、アプリは切断を検出する。
- **ログ**: 確定した結果を Listener から受けるたびに、`[Speech] final: N 文字` を出す（本文は出さない）。WebSocket の接続と切断は、Listener が出す行（WebSocket connected to …、Session connected、WebSocket Speech Listener started と stopped）で分かる。Listener の PrintResult は false のままにする（true にすると、認識した文をログに出す）。
- **待ち**: 話し終えてから確定までは、ローカルの計測で中央値 0.64 秒だった（無音 0.5 秒、認識は ReazonSpeech。drum の計測）。Wi-Fi の遅れは含まない。実機では測っていない。

接続と切断の動作は、2026-12-16 に、エディタの再生モードで、ws-stt-backend のイメージ（ローカルの docker）に接続して確認した。エディタは約 10fps で動作したので、1 フレームは約 0.1 秒である。切断は、エディタとサーバーの間に置いた TCP の中継で発生させた。実機では確認していない。

| 場面 | 結果 |
|---|---|
| StartListening から Session connected まで（30 回） | 30 回とも、2 フレーム後だった。通信そのもの（TCP の接続、WebSocket のハンドシェイク、start の送信から connected の受信まで）は、Python のクライアントで中央値 2ms だった |
| 発話の途中でミュート | ResetSession から Session connected まで、5 フレームだった。解除後に、止める前の発話は確定しなかった。ResetSession を呼ばない場合は、音声を 20 秒止めて再開すると、0.66 秒後に、止める前の発話の前半が final で届いた（Python のクライアント） |
| final のあと、音声を 90 秒送らない | 接続は切れず、次の発話は確定した |
| サーバー側からの切断（RST） | 次のフレームで検出し、0.40 秒後に接続した |
| クライアント側だけの切断（サーバーに古い接続が 15 秒残る） | 新しい session_id で接続し、古い接続が残っている間の発話の final を受信した |
| api のコンテナの停止と起動（停止から /health の 200 まで 14.5 秒） | 接続の失敗は 3 回だった。/health が 200 を返してから 2.4 秒後に接続した |
| 起動時にバックエンドに接続できない（26 秒間） | 接続の失敗は 4 回だった。接続できるようになってから 4.8 秒後に接続した |
| 通信の途絶 30 秒（Close も RST も届かない） | 切断にならなかった。通信が戻ったあとの発話は確定した |
| 通信の途絶 60 秒 | 通信が戻って 0.1 秒後に検出し、0.5 秒後に接続した。その間に、Listener が warning（Error sending audio data）を 362 行出した |
| 通信の途絶の間にミュート | StopListening は 1 フレームで終わり、新しい接続は、通信が戻って 0.13 秒後に完了した |

受信の処理（WebSocketClient.ReceiveLoopAsync）は、エディタでは 1 フレームに 1 メッセージだった。サーバーは、声を検出している間、音声の 1 チャンク（512 サンプル）ごとに voiced を送信するので、毎秒 31.25 メッセージ（16000 ÷ 512）になる。フレームレートがこれより低いと、話している間に未受信のメッセージが増え、final の受信が遅れる。10fps のエディタでは、3.3 秒の発話の final を、サーバーが送信してから約 7 秒後に受信した。

フレームレートを f、声が続いた秒を T とすると、話し終えた時点で (31.25 − f) × T メッセージが未受信で、受信し終えるまでに、その数 ÷ f 秒かかる。サーバーが final を送信するのは、声がとぎれてから 0.5 秒以上あとなので、final の遅れは、この秒から 0.5 秒を引いた値である（10fps、3.3 秒では 6.5 秒で、上の実測と合う）。

フレームレートごとの遅れは、2026-12-16 に、描画なし（-batchmode -nographics）のエディタで測った。この実行方法では、エディタが Application.targetFrameRate のとおりに動作する。「受信の遅れ」は、サーバーが final を送信した時刻（turn のログ）から、アプリが受信するまでの秒である。「言い終えてから」は、声の終わりから、アプリが final を受信するまでの秒である。声が 14.6 秒の発話は、文の途中で終わる音声で、サーバーの turn end gate が確定を 0.8〜0.9 秒保留した。

| フレームレート | 声が 3.3 秒の発話: 受信の遅れ | 言い終えてから | 声が 14.6 秒の発話: 受信の遅れ | 言い終えてから |
|---|---|---|---|---|
| 60fps | 0.01 秒 | 0.70 秒 | 0.02 秒 | 1.65 秒 |
| 30fps | 0.00 秒 | 0.63 秒 | 0.03 秒 | 1.64 秒 |
| 25fps | 0.42 秒 | 1.08 秒 | 2.24 秒 | 3.89 秒 |
| 20fps | 1.44 秒 | 2.05 秒 | 6.75 秒 | 8.37 秒 |

30fps 以上では遅れず、30fps を下回ると遅れる。

アプリは、SrdDisplaySwitch の Start で Application.targetFrameRate を 60 にする。SRD プラグイン 3.0.0 のモバイルのサンプル（Samples~/Mobile/Shared/Scripts/AppController.cs の Start）と同じ値である。ビルド 414 までは設定しておらず、Sentry のイベントのコンテキスト（unity.target_frame_rate）は -1 だった。Unity の文書（[Application.targetFrameRate](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/application/targetframerate)）によると、既定値（-1）で vSyncCount が 0 のとき、モバイルでは 30fps で描画する。iOS が使う品質設定（Medium）は vSyncCount が 1 で、このときに iOS がどう動作するかは、文書で確認できていない。実機のフレームレートは、どちらの設定でも測っていない。実機の値を確認できるよう、CompanionScreen が 5 秒ごとに出す summary の行に、フレームレート（fps）を出す。

Listener が出す warning（Error sending audio data、Error closing WebSocket）は、Sentry のイベントにはならず、構造化ログ（Logs）になる（SentryConfig の EnableStructuredLogging）。1 行が 1 件で、SDK は、同じ文が続いても抑制しない。Sentry の Unity SDK 4.13.0 では、EnableErrorEventThrottling が抑制するのは error のイベントだけで（ErrorEventThrottler.ShouldCaptureStructuredLog は常に true を返す）、EnableLogDebouncing は既定の false である（種類ごとに間隔を空ける設定で、SDK が廃止を予告している）。通信の途絶 60 秒での 362 行は、切断を検出した時点で送信を待っていたチャンクの数である。上限は、途絶していた秒 × 31.25 行になる。そこで、SentryFilter が、SDK の SetBeforeSendLog で、Error sending audio data で始まるログだけを 1 秒に 1 行にする（SDK のサンプル samples/unity-of-bugs の SentryOptionConfiguration.cs と同じ方法）。1 秒は、SDK が同じ error のイベントを抑制する時間（ScriptableSentryUnityOptions の ThrottleDedupeWindow）の既定値と同じである。SDK が廃止を予告しているログのデバウンス（DebounceTimeWarning）の既定値も、1 秒である。この処理は、実機でも、Sentry に送信する経路でも確認していない。接続の失敗の error（Failed to connect WebSocket）は、1 回が 1 件のイベントになる（同じ error を抑制する時間は 1 秒で、接続し直す間隔の 3.1 秒より短い）。バックエンドに接続できない間だけ出るもので、api のコンテナの入れ替えで 3 件、間隔が 90 秒に達したあとは 1 時間に 40 件である。実際の異常なので、そのまま Sentry に送信する。

返答の処理中と再生中の発話: AIAvatar が要求を受けてから対話が終わるまでに話した発話は、送らない。

- **音声を渡さない間**: 返答の間（DialogProcessor の Status が Idling でない間）、利用者のミュート中、試し聞きの再生中は、SrdMicrophone が Swift に知らせ、Swift は音声をためない（止めるときに、ためていた音声も破棄する）。返答の間かどうかは、ListenerSession が、DialogProcessor の Status を毎フレーム読んで、SrdMicrophone に設定する。Status が Idling に戻るのは、AIAvatar の OnEndAsync の直後である。対話中にミュートを解除しても、対話が終わるまで音声を渡さない。
- **セッションの破棄**: 音声を渡さなくなった時点で、ListenerSession が ResetSession を呼び出して WebSocket を閉じ、続けて新しい session_id で接続し直す。サーバーは、受け取った音声の長さで無音を数える。そのため、話している途中で音声が止まると、録音の途中のセッションが残り、音声が再開したあとに、止める前の発話を確定する。接続し直す処理は、音声を渡さない間に終わるので、聞き取りに戻る時点では、接続の完了を待たない。
- **StopListener にしない理由**: AIAvatar の MicrophoneMuteBy を StopListener にすると、AIAvatar が、要求を受けた時点（OnRequestRecievedAsync）で StopListening を、対話の終了時（OnEndAsync）で StartListening を呼び出す。StartListening は接続からやり直すので、聞き取りに戻るたびに、接続が完了する（Session connected）までの音声を失う。MicrophoneMuteBy は None にし、AIAvatar には、Listener も MicrophoneManager も止めさせない。
- **Mute にしない理由**: ChatdollKit の作者（uezo）のプレハブ（Prefabs/AIAvatar.prefab）の既定は Mute である。MicrophoneManager は、ミュートの間は AudioClip を読む位置を進めない。そのため、解除したときに、ループの AudioClip に残った最大 1 秒の古い音声（返答の末尾）を送る（MicrophoneManager.GetAmplitudeData）。利用者のミュートと試し聞きにも、同じ理由で、MicrophoneManager のミュートを使わない。
- **エディタ**: エディタでは Swift のプラグインが動作しないので、返答、ミュート、試し聞きの間も、Unity の Microphone API の音声が Listener に渡る。
- **理由**: ChatdollKit の README の Echo Cancelling の手順は、返答中も音声認識を続ける設定（MicrophoneMuteBy を None）で、エコーキャンセルが有効なマイクを前提にしている。ビルド 364〜370 の Sentry のログでは、返答の間に破棄した認識結果に確定があった回数が、ELF-MN1 の経路（入力 USB、出力 HDMI。voice processing 無効）で 5 回中 5 回（確定 3〜82 文字）、内蔵の経路（voice processing 有効）で 10 回中 5 回（確定 1〜35 文字）だった。ログでは、利用者の発話とアバターの音声を区別できない。前提（アバターの音声を認識しないこと）を確認できていないので、返答の間は音声を渡さない。
- **削除した処理**: ビルド 383〜388 では、返答の音声を再生する前に確定した後続の発話を前の発話と連結して送り直し、利用者の吹き出しを連結後の文に書き換えていた。どちらも ChatdollKit の手段ではなく、根拠を確認しないまま決めたものだったので、削除した。

AVAudioEngine のマイク入力で voice processing（inputNode.setVoiceProcessingEnabled）を有効にするのは、次の 1 つの経路だけである。返答の間も音声認識を続けて割り込みを受け付けるには、返答の音声を iOS のエコーキャンセルで除去する必要があるためである。

| 経路 | 入力 | 出力 | 有効にする理由 |
|---|---|---|---|
| 内蔵 | builtInMic だけ | builtInSpeaker だけ | 5-2 のビルド 1 |

ほかの経路（ELF-MN1 の経路を含む USB と HDMI、イヤホン、Bluetooth、受話口）では、有効化を試みない。有効にした経路から別の経路に変わった場合は、経路変更の通知を受けてエンジンを停止し、エンジンを再開する処理（restartEngineIfStopped）の中で voice processing を無効にする。受話口を対象から除いているのは、defaultToSpeaker を指定しており、返答の音声が受話口から出力されるのは意図した経路ではないためである。

ELF-MN1 の経路で voice processing を有効にすると、iOS は、入力を USBAudio から builtInMic（VoiceChat、48000Hz）に変える。ビルド 414 では、有効にした直後にこの経路に変わった。Apple Developer Forums の thread 125457 にも、VoiceProcessingIO を使うと USB の機器が availableInputs と currentRoute から消える、という報告がある（Apple の回答は無い）。Apple の文書（AVAudioSession.Mode.voiceChat）は、voiceChat が使える経路を絞るとだけ書いており、USB を外すとは書いていない。利用者は、ELF-MN1 に映るキャラクターに向かって話すので、ELF-MN1 を接続している間は、iPad の内蔵マイクでは聞き取らない。返答の間は音声を /ws/stt に送らないので、エコーキャンセルを使う場面も無い。そのため、ELF-MN1 の経路では voice processing を有効にしない（Item 47 の再設計で、ビルド 422 までの「起動ごとに 1 回だけ有効にして、内蔵マイクに変わったら外す」処理を削除した）。入力は、voice processing の自動の音量調整を通らない。ビルド 414 では、ELF-MN1 のマイクで拾った声の peak が −34〜−44 dBFS で、雑音との差は約 8 dB だった。

エンジンを再開するたびに、停止しているエンジンに対して voice processing を有効にし、状態（enabled、bypassed）と、オーディオセッションの mode と経路、availableInputs をログに出力する。無効にする規則は 1 つである。次のいずれかに当たる場合に無効にする。有効にできない。有効にするとエンジンを開始できない。有効にしたあと、入力の形式が 0Hz か 0ch のまま 3 秒続く。有効にした経路から変わった。この場合は、voice processing を無効にしてマイクを開始する（導入前と同じ動作）。オーディオセッションの mode が変わっていれば、元の設定に戻す。ログには、enabled=false と理由を出力する。経路の入力か出力が空の間は、有効にも無効にもせず、3 秒も数えない。

無効にした理由は保持し、次の有効化を止める。保持を解除する条件は、経路によって異なる。

| 経路 | 保持を解除する条件 |
|---|---|
| 内蔵 | 機器が抜き差しされる（経路変更の通知の理由が newDeviceAvailable か oldDeviceUnavailable である） |

理由を限定しているのは、無効にする操作や、設定を戻す操作そのものが、別の理由による経路変更の通知を発生させることがあるためである。

無効にする処理（setVoiceProcessingEnabled(false)）が例外を投げた場合は、エンジンを新しく生成する。この処理は、有効にした経路から別の経路に変わった場合（内蔵の経路で有効にしたあとに ELF-MN1 を接続した場合など）に実行される。無効にできないまま、マイクが開始されない状態で終わることを防ぐためである。

3 秒の根拠は、導入前のビルドが Sentry に送信したログ（2026-12-15 までの 30 日間）である。フォアグラウンドに復帰してから、または経路が変更されてから、エンジンを再開するまでが 1 秒以内で、「入力の経路を待っている」が 1 件も出力されていなかった。

Unity が再生する音声に効果があるかどうかは、Apple の文書に書かれていないため、実機で確認する（[roadmap.md](roadmap.md) の 5-2）。出力に何も接続していないエンジンを、voice processing を有効にしたまま開始できるかどうかも、実機で分かる（開始できなければ、上の規則によって無効にしてから開始し、理由がログに出力される）。

マイクの音量を、次のログに出力する。どの行にも、認識した文字は出さない。

| 行 | 出力する値 | 出力する時点 |
|---|---|---|
| obsLevel | 16000Hz に変換したあとの音声（/ws/stt に送る音声と同じ）を 512 サンプル（32ms）の区間に分け、区間ごとの peak と RMS（dBFS、整数）。行の末尾に、C# に読まれないまま破棄したサンプルの数 | 31 区間（約 1 秒）ごとに 1 行。ミュートの間も出力する |
| [Speech] final | AIAvatarKitStreamSpeechListener から確定した結果を受けた時刻（ログの時刻）と文字数 | 確定した結果を受けるたび |

- 送る量: obsLevel だけで 1 時間に 3,600 行で、1 日動かし続けると約 86MB と見積もっている（仮説。デプロイ後に Sentry の利用量で確認する）。Sentry のログの枠は月 5GB である。

```mermaid
sequenceDiagram
  autonumber
  participant U as 利用者
  participant S as マイクと Listener（SrdMicrophone、AIAvatarKitStreamSpeechListener）
  participant C as ChatdollKit
  participant A as AIAvatarKit
  participant L as Claude
  participant W as Aniwaffle
  U->>S: 話す（マイクは常に開いたまま）
  S->>A: 音声（WebSocket /ws/stt）
  A-->>S: partial（吹き出しに表示）と final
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
  Note over U,C: ここから下は 5-2 で入れる割り込み（いまの main では、返答の間は音声を送らない）
  U->>S: 返答の途中で話しかける
  A-->>S: partial を受信
  C->>C: 再生と生成を止め、次の発話へ
```

## デプロイとシークレット

アプリもバックエンドも、main へのプッシュで自動的にデプロイされる。アプリは、app/ か、ios-testflight が使うファイルを変更したプッシュで、TestFlight にデプロイされる。バックエンドは、backend/ を変更したプッシュで、自宅のホストにデプロイされる。それぞれの経路と、シークレットの保管場所（1Password）は、[delivery.md](delivery.md) に書いている。

## 決めたこと（2026-12-13）

| 論点 | 決定 | 理由 |
|---|---|---|
| Claude への経路 | 中継サーバーを自前で実装する。サブスクリプションの OAuth トークンをそのまま使う。 | wrapper は、返答の全文がそろうまで何も返さないため、音声会話では無言の時間が生じる。中継サーバーを自前で実装すれば、トークン単位でストリーミングできる。サブスクリプションのトークンを自作のプログラムから使うことが、規約の文言に照らして境界上にあることは、承知のうえで選択した。 |
| 実行時の VRM 読み込み | UniVRM の VrmUtility.LoadBytesAsync に、UniVRM が提供する ImmediateCaller を渡して、一度に読み込む。返された RuntimeGltfInstance を ChatdollKit の ModelController.ActivateAvatar に渡し、ShowMeshes を呼び出す。読み込みの間（ローカルのエディターで約 1.2 秒）はメインスレッドが停止するが、起動直後で、アバターがまだ表示されていない時間なので、許容する。 | ChatdollKit の VRMLoader は、UniVRM の RuntimeOnlyAwaitCaller を既定のまま（1 フレームに 1 ms だけ処理する）使い、待機方法を指定する手段が無い。IMERIS（78 MB）の読み込みは約 500 フレームに分割され、起動からアバターの表示までに、実機で約 19 秒かかっていた（ビルド 317〜339 の Sentry）。ローカルで同じ VRM を ImmediateCaller で読み込むと 1.22 秒、既定では 47.79 秒・497 フレームだった。 |
| VRM の版 | VRM 0.x のままにする。VRMA は使わない。 | ChatdollKit が 0.x 専用であるため。VRMA_01〜07 は、VRoid の鑑賞用のポーズ集で、会話には適さない。身振りには、AnimeGirlIdleAnimations などの Humanoid アニメーションを使う。 |
| バックエンドに接続できる範囲 | MVP では、自宅の LAN 内だけとする。 | 外部からの入口を設けずに済む。外部からの接続は、あとで追加する。 |
| 品質保証 | 自動化しない。単体テストも E2E テストも書かない。 | MVP の各フェーズで TestFlight にデプロイし、実機で操作して確認する。自動化するのはデプロイだけである。 |

## 決めたこと（2026-12-14）

| 論点 | 決定 | 理由 |
|---|---|---|
| ELF-MN1 につないでいる間の画面 | iPad の画面（Unity の 1 つ目のディスプレイ）には、操作用の UI と会話のテキストを表示し、アバターは ELF-MN1 側にだけ表示する。ELF-MN1 が接続されていないときは、端末の画面にアバターを表示する。 | ELF-MN1 側は立体映像で、Screen Space の UI は表示できない（SRD プラグインの Tips）。 |
| iPad と iPhone の画面の UI | UI Toolkit をベースに、Unity 公式の App UI（com.unity.dt.app-ui 2.3.3）のコンポーネント（Heading、Text、FloatingActionButton、Icon、IconButton、Menu、Tray、ExVisualElement の elevation の影）を使う。テーマは、アバターを表示している間は light、ELF-MN1 を接続している間は dark にする（Panel の theme で切り替える。ELF-MN1 を見ている間に端末の画面がまぶしくならないようにし、バッテリーの消費も抑えるためである）。レイアウトは製品の画面を、色は、パステル調でアニメ調のアバターアプリの画面（REALITY の配信画面、IRIAM の白い吹き出し、Cotomo の淡い地色）を、リファレンスにする。アバターを表示しているとき（ELF-MN1 を接続していないとき）は、通話画面のパターン（Replika の通話画面と Character.AI の通話画面）を採用する。アバターを画面全体に描画し、顔の下に、最新のやりとりの吹き出しを表示する（並べ方は Replika のチャット画面に合わせる。相手の吹き出しは左側で、白地に、App UI のパレットにある purple の淡い縁を付ける。利用者の吹き出しは右側で、purple の淡い地色にする）。下の帯は表示しない（Replika と Character.AI の通話画面と同じである）。人物の上に直接、状態を示すテキスト、ラベル付きの丸いボタン（ミュート、止める）、波形のアイコンを配置する。ミュートの丸いボタンには、リファレンスの暗い丸いボタンに合わせて、App UI の dark テーマのクラス（appui--dark）を付ける。吹き出しを表示する領域の上端は、アバターの Neck ボーンの高さに固定し、そこからはみ出す吹き出しは、古い順に非表示にする。ELF-MN1 を接続している間は、ChatGPT の音声会話画面（ダーク）のパターンを採用する。会話の一覧と同じ下の欄を配置し、利用者の吹き出しは、dark の灰色の地色に白いテキストにする。アバターは、カメラの映像を RenderTexture に描画し、Panel 全体に広げた Image に表示する。アバターの後ろには、Asset Store の Farland Skies - Cloudy Crown に含まれる Sunset の Skybox を表示し、Skybox/6 Sided の Exposure を、Cotomo の地色の明るさに合わせて上げる（端末画面用のカメラの Skybox コンポーネントにだけ設定し、ELF-MN1 側は変更しない）。App UI には、吹き出しのコンポーネントが無い。そのため、吹き出しは、VisualElement の中に App UI の Text を配置して作り、色、余白、角丸は、App UI のテーマのトークンから選ぶ（UI/CompanionScreen.uss に、対応するリファレンスの要素とあわせて書く）。日本語については、App UI の文書（custom-typography）に従い、フォントの変数 --appui-font-weights-100 と 200 を Noto Sans JP に置き換える（CompanionTheme.tss）。行頭の句読点の禁則処理には、TMP Essential Resources の改行規則（LineBreaking Leading/Following Characters）を使う。TMP Essential Resources は、ugui の公式メニューと同じインポート処理でインポートする。 | 外観を自作しないルール（AGENTS.md）に従い、Unity 公式のデザインシステムを使い、レイアウトは App Store の同種の製品に合わせる。344 の App UI の画面（AppBar、アバターの領域、会話の一覧）は、品質ゲートで製品と比較した結果、不合格になった。SwiftUI での再実装は、確認のたびにクラウドの Mac で十数分かかるため、中止した。代わりに、ローカルの Unity エディターで、1 回 1 分以内にスクリーンショットを取得して確認できる、Unity の UI にした。3.0 系にあるチャット用のコンポーネント（ChatMessageBubble）は、プレリリースであるため使わない。 |
| ELF-MN1 の立体表示内の吹き出し | フェーズ 3 では、最初は表示しない（会話のテキストは、iPad の画面にだけ表示する）。 | 実機で使用してから、オーナーが決定する。 |
| ELF-MN1 がつながっていないとき | SRD プラグインの設定を「Run with SRDisplayManager disabled」にする。これにより、同じビルドが端末の画面だけで動作する。 | 動作確認に使っている iPhone 14 Plus は USB-C 端子が無く、ELF-MN1 に接続できない。 |
| SRD プラグインのインストール方法 | 同梱の package.json を使い、UPM の tarball 形式のローカルパッケージ（manifest.json の file:）としてインストールする。tarball は素材リポジトリに置き、CI が取得する。 | Sony は unitypackage で提供しているが、ライブラリを Assets に手作業でコピーしないルールがあるため、Unity 公式のパッケージ形式を使う。 |
| SRD プラグインのプレハブにあるカメラの、欠けたスクリプト | SceneBuilder が、配置した PortraitSRDisplayManager の WatcherCamera・LeftEyeCamera・RightEyeCamera から、Unity の GameObjectUtility.RemoveMonoBehavioursWithMissingScript で、参照先の無いスクリプトを削除する。Sony のプレハブ本体は変更しない。 | プレハブの 3 つのカメラには、URP の UniversalAdditionalCameraData が付いている。しかし、このアプリは Built-in RP で、URP をインストールしていないため、起動のたびに「referenced script is missing」が出力されていた（ビルド 346）。これは、Built-in では読み込まれないコンポーネントである。SRD プラグイン自体は、Built-in RP に対応している（Plugin-Installation.md）。 |
| 読み込んだ VRM の影の受け方 | AvatarBootstrap は、読み込んだ VRM の SkinnedMeshRenderer の receiveShadows を変更せず、UniVRM の既定値（影を受ける）のままにする。 | 以前は、VRMLoader で読み込んでいたころの外観に合わせて、false にしていた。しかし、この上書きを削除しても、iPhone・iPad の画面と、ELF-MN1 の部屋の画像で、外観の差は 0 ピクセルだった（同じ姿勢で比較した）。標準の読み込み処理に追加していた上書きなので、削除した。 |
| 見る人の方を向く | 頭と上半身を見る人の位置へ向ける処理には、Final IK 2.5 の LookAtIK を使う（同梱のマニュアルと、デモ「LookAt Controller」のとおりに設定する）。目は、UniVRM の VRMLookAtHead のままにし、同じターゲットを渡す。LookAtIK には目のボーンを渡さず、同じボーンを二重に動かさないようにする。 | 自前でボーンを回転させない。Final IK は、購入済みの既製品である。 |
| ELF-MN1 の中の部屋 | View Space の箱のうち、奥・左・右の壁と床を、Unity の Prefab（app/Assets/SrdCompanion/Room/Room.prefab。Quad 4 枚、マテリアル 2 つ、スポットライト、レイヤー）として用意し、SceneBuilder が、PortraitSRDManager の Presence の子として配置する。箱（DisplayEdges）は、接続時に機器の寸法で決まる。そのため、面の位置と大きさ、壁紙と床の並べ方、スポットライトの位置と届く距離、面ごとの環境光は、Prefab のルートにある RoomFaces が、接続のたびに SrdViewSpaceFit から呼び出されて設定する。値は、Prefab とマテリアルに定義する。壁紙には Pixabay の画像（素材リポジトリ）を、床には Poly Haven の CC0 のテクスチャを使う。壁紙については、Unity が生成した .meta も素材リポジトリに置き、CI が画像と一緒にコピーする（これにより、guid とインポート設定が固定され、Prefab のマテリアルから参照できる）。壁（Room のレイヤー）は、既定のライトの対象から外す。そして、環境光（Renderer の CustomProvided のライトプローブで #A8A0A4）と、スポットライトで照らす。スポットライトは、見る人の位置から、奥の壁の、上から 3 分の 1 の位置へ向ける（Spot Angle 30、強さ 0.3。円の縁の減衰で、壁の下部を暗くする）。床（RoomFloor のレイヤー）は、既定のライトのままにして、足元の影を受け、環境光は色だけを暖かい白にする。接続中は、影を Soft、解像度を High にし、Shadow Distance を、見る人から箱の遠い角までの距離を 2 倍した値にする。また、既定のライトの Shadow Strength を 0.4 にする（アバターのピクセルが変わらないことを、前後の比較で確認した）。壁紙と床のテクスチャには、トライリニアと異方性 16 を設定する（浅い角度で見る左右の壁で、水玉のモアレを抑えるため。品質ゲートの R4）。壁紙は、奥の壁の幅に 7/6 枚並べる（水玉が横に 7 個になる。品質ゲートの合格の条件 5 は、水玉の直径が、頭の幅の 1/4〜1/3、1 面に横 6〜8 個である）。実在の壁紙のリピート（水玉で約 23cm）では、ELF-MN1 の小さなパネルでは柄が細かすぎて見えない。壁紙を変更した場合は、その柄 1 枚あたりの個数で数え直す。床は、テクスチャ 1 枚を実寸 1.7 m（Poly Haven の API の dimensions）として、アバターの VRM の実寸に合わせて並べる。 | Sony の PortraitSRDisplayBox は、箱と同じ寸法だが、UV が無い。その SRDViewSpaceScaleFollower は、位置と大きさにしか追従しない。PortraitSRDManager の 180 度の回転と、機器ごとの Presence の補正には追従しないため、Presence の子にする。既定のライトは奥から当たるため、そのままでは壁が暗く沈む。影だけを落とす、仰角の高いライトは使わない。Built-in では、Culling Mask にアバターを含めないと影が落ちず、含めるとアバターが白飛びするためである。値は、品質ゲートのレビュー（room-gate1）が示した範囲から選んだ。スポットライトは、room-gate2 の指定（強さ 0.6〜0.8、環境光 #C8C0C4 前後、Angle 90）では、奥の壁が上から下まで白飛びした（ピクセル値 255）。見る人の位置からは、奥の壁の上端までと下端までとで、距離が 1.1 倍しか違わず、距離による減衰では上下の差が付かない。そこで、円の縁の減衰が、壁の下端にかかる 30 度にし、白飛びしない強さを測定して選んだ。環境光は、#E8E0E4 では、明るさの大半を環境光が一様に決めてしまい、スポットライトによる上下の差が埋もれた。#C8C0C4 でも、スポットライトと合わさって、奥の壁が白飛びした。そのため、#A8A0A4 にした。スポットライトの届く距離は、Built-in の減衰（およそ 1 / (1 + 25 (d / range)^2)）で、奥の壁の下端で光が 65%（R2 の 6〜7 割）になる値として、その距離の 6.8 倍にした。部屋は、以前は SceneBuilder がビルドのたびにコードで生成していた。シーン内の固定オブジェクトであるため、Unity の Prefab にした（全体レビュー 7 回目）。Prefab にする前後で、部屋の画像（正面・左右・上下と、表情 15 個）のピクセルの差が 0 であることを確認した。 |
| ELF-MN1 に出すアバターの大きさと位置 | ビルド時に、SceneBuilder が、そのビルドの VRM を UniVRM で読み込む。AnimatorController のすべてのクリップ（待機と身振り）について、1 周分（AnimationClip.SampleAnimation と SkinnedMeshRenderer.BakeMesh）の範囲を計算する（クリップごとの範囲もログに出力する）。その全体が View Space の箱に収まるように、SRDViewSpaceScale と PortraitSRDManager の位置を決める。接続のたびに同じ値を適用し、表示中には変更しない。箱の中を部屋にしたため、足を箱の下面（床）に接地させ、頭の上に、身長の 10% の余白を取る（品質ゲートの合格の条件）。 | Sony の文書は、オブジェクトを View Space からはみ出さないように配置することを求めている。手前の面より手前にある部分は、Spatial Clipping で切り取られる（ビルド 338 で断面が見えた）。余白の指針は、Sony の文書に無い。配置と外観は、オーナーがあとで調整する。範囲をアバターの読み込み時に計算すると、iPad で画面が 6.7 秒停止した（ビルド 341）。そのため、ビルド時に計算する。 |
| 声の選択（バックエンド） | /synthesize の style_info にある `voice` に、声の ID があれば、その声で合成する。ID が無いか、一覧（女性の声 11 人）に無い ID であれば、Nagi で合成する。AIAvatarKit の SpeechSynthesizerRouter に、声ごとの音声合成クラスのインスタンスを登録し、数行の route 関数で、要求ごとに選択する。一覧を返すエンドポイントは追加せず、アプリが自身の設定として保持する（[backend.md](backend.md)）。アプリ側は次の行に書く。 | AIAvatarKit には、/synthesize の要求にも、音声合成クラスにも、声の ID を指定する項目が無い。声は、音声合成クラスのインスタンスごとに決まる。要求ごとに決まる方式であれば、アプリの設定と 1 対 1 で対応し、ホストの再起動にも影響されない。管理画面で実行中の設定の speaker を書き換える方式は、採用しなかった。設定がメモリー上にしか保持されず、会話の本文を閲覧できる管理画面も同時に有効になるためである。 |
| 声の選択（アプリ） | 右上のメニューの「声」を選ぶと、履歴と同じ Tray に、App UI の RadioGroup と Radio を使って、app/Assets/SrdCompanion/Voices.json の 11 人の名前を縦に並べ、選択中の ID の行に印を付ける。行をタップすると、その声の ID を PlayerPrefs（SrdCompanion.VoiceId）に保存し、ReportingSpeechSynthesizer に渡す。そして、その声の、アプリに同梱した音声ファイルを、アバターの AudioSource で再生する（試聴）。音声ファイルは、Voices.json の sample に書いた名前のファイルである。ビルド時に、assets.sh が素材リポジトリの voices/ から Assets/VoiceSamples にコピーし、SceneBuilder が CompanionScreen に渡す。音声ファイルが無い声の場合だけ、同じ ID を style_info の voice に付けて、「おかえり。今日はどんな一日だった？」を /synthesize で合成して再生する。ビルド時に、Voices.json の sample の音声ファイルが 1 つでも無ければ、SceneBuilder が例外を投げて停止する。音声は、Preload Audio Data を有効、Load Type を Decompress On Load にしてインポートする（.meta は素材リポジトリに置く）。返答の途中で行をタップした場合は、AIAvatar.StopChatAsync で返答を停止し、停止処理の完了を待ってから再生する。再生中は、音声認識を停止する（ISpeechListener.IsEnabled）。試聴中に別の行をタップした場合は、前の合成と再生を停止し、新しい ID で再生する。以後の返答では、文ごとの /synthesize の要求すべてに、その ID を style_info の voice で付ける。起動時は、保存した ID を使う。保存した ID が無いか、一覧に無い ID であれば、Voices.json の defaultVoice（builtin_voice_062、Nagi）を使う。選択した ID は、ログに 1 行出力する。試聴の合成に失敗した場合は、返答の音声の合成に失敗した場合と同じく、CompanionState.RaiseError で画面に表示する。Tray は Panel のポップアップのレイヤーに表示されるため、画面の safeArea 要素の padding（CompanionScreen.ApplySafeArea が Screen.safeArea から設定する）が適用されない。そのため、声と履歴の一覧（ScrollView）のコンテンツの下に、safeArea 要素の下側の padding と同じ値を設定する。Tray を開いている間は、safeArea の下端に配置した下の欄（dock）の GeometryChangedEvent で設定し直す（端末を回転させたとき）。Tray の dismissed で、イベントの登録を解除する。 | バックエンドは選択された声を保持しないため、アプリが文ごとに ID を付ける。一覧の UI は、縦の一覧から 1 つを選ぶ、ChatGPT の Settings > Voice と、iPhone の設定 > Siri > 声をリファレンスにした。実装方法は、App UI の Navigation サンプルにある設定画面（RadioGroup に Radio を追加する）に合わせた。返答の途中でタップしたときに返答を停止するのは、試聴の音声が返答の音声と重ならないようにし、1 つの返答の途中で ID が変わらないようにするためである。音声認識を停止するのは、試聴の音声をマイクが拾って会話が始まることを防ぐためである。停止処理の完了を待つ理由は、次のとおりである。AIAvatar.StopChat は、停止処理の完了を待たずに戻る。その停止処理に含まれる OnStopAsync は、アバターの AudioSource を Stop する。そのため、試聴の合成が先に終わると、再生が始まった試聴の音声が停止されてしまう（合成の遅延を 0 秒にした場合、4 回とも 0.01 秒以内に停止された）。App UI には、Tray のセーフエリアを扱う設定が無い。設定し直すきっかけを、safeArea 要素ではなく dock で受け取っているのは、safeArea 要素は padding が変わってもサイズが変わらず、GeometryChangedEvent が発生しないためである（エディターで 21pt → 34pt に変更したとき、safeArea は 0 回、dock は 1 回だった）。 |
| 声色 | 返答の [face:名前] を、声色にも反映する。ChatdollKit は、[face:名前] を TTS の style に設定する（ModelController.ToAnimatedVoiceRequest）。アプリの ReportingSpeechSynthesizer が、それを /synthesize の style_info（styled_text に `[face:名前]`）として送信する。バックエンドの AniwaffleSpeechSynthesizer（AIAvatarKit の OpenAISpeechSynthesizer を継承）が、style_mapper と parse_style でタグを選び、文を `<happy>…</happy>` のように囲んで Aniwaffle に渡す。Joy は happy、Sorrow は sad、Angry は angry に対応する（angry は、同じ文を 3 回ずつ合成しても声の高さの差が再現せず、効果があるかどうかは不明である。タグは付けたままにしている）。Fun は、Aniwaffle に対応するタグが無いため、付けない。Neutral と、対応表に無い名前（Item 28 で追加する表情）にも、タグを付けない。style_info を送信しない古いビルド（349 以前）からの要求は、タグなしのまま合成する（style_info を送るのは、e07ecd6 を含む最初のビルド 350 からである。349 はアップロードしていない）。 | Aniwaffle は speed と instructions を無視し、声色は、input の中の感情タグでしか変えられない（docs/emotion-tags、docs/openai-compatible）。ChatdollKit の作者が用意した経路（style → 音声合成クラスが音声に反映する。VoicevoxSpeechSynthesizer などがこの方式）と、AIAvatarKit の作者が用意した経路（style_info → style_mapper → parse_style。VoicevoxSpeechSynthesizer などがこの方式）を、そのまま接続する。ChatdollKit の AIAvatarKitSpeechSynthesizer は style を送信せず、AIAvatarKit の OpenAISpeechSynthesizer は style_info を使わないため、どちらも継承して追加した。LLM に `<happy>` を出力させる案は、採用しなかった。ChatdollKit も AIAvatarKit も `<happy>` を取り除かないため吹き出しに表示されるうえ、ChatdollKit が文を区切る位置で、開始タグと終了タグが分かれるためである。 |
| 身振りと表情 | Anime Girl Idle Animations のうち、通常の待機 3 本（generic、calm、cute）と、身振り 15 個を使う。身振りの内訳は、待機に重ねる加算レイヤー 7 個（nod、nod_twice、shake_head、tilt_neck、laugh、surprise、look_away）と、1 回だけ再生する身振りと感情の姿勢 8 個（wave_hand、what、happy、angry、shy、rub_neck、sorry、listen）である。これらを、AnimatorBuilder が、ChatdollKit の Setup Animator と同じ構成（BaseParam と Additive Layer）で組み立て、AvatarGestures が ModelController.RegisterAnimation と AddIdleAnimation で名前を登録する。どのクリップをどの名前で使うかは、Avatars/IMERIS.json に書く。返答の [anim:名前] と [face:名前]（IMERIS の VRM の Joy、Fun、Angry、Sorrow、Neutral）は、ChatdollKit がそのまま解釈する。キャラクター定義（backend/character.md）に、使用できるタグの一覧を書く。うなずきと首振りの間だけ、Final IK の LookAtController の weight を 0 にする（LookAtIK が頭を見る人の方へ向け直すと、頭の向きの変化が打ち消されるためである）。会話の終了時（DialogProcessor.OnEndAsync）に ModelController.StartIdling を呼び出し、身振りを待機に戻す。返答のストリームでタグだけが先に届いた、音声の無い項目では、AIAvatar が設定する StartIdlingOnEnd を解除する（設定したままだと、身振りが始まる前に、待機アニメーションで上書きされた）。 | 購入済みの既製品、ChatdollKit の正規の API、Final IK の既存のフィールドを使う。sad（両手で顔を長く覆う）、wave_arms（腕が画面の端からはみ出す）、think（拳が目にめり込む）は、5-1 のレビューで除外した。concern（右の前腕が胸にめり込み、服の破片が表示される）と point（腕を振り下ろす途中で、胸の縁が裂ける）は、Item 31 の確認で、iPhone 14 Plus と iPad の原寸の画像に破綻が見つかったため、除外した。wave_hand は、手を上げ始める 0.5 秒の時点の 1 フレーム（0.1 秒おきにキャプチャしたとき）で、胸の縁の線が小さく折れる。ただし、手は胸にめり込まず、等倍で動かした状態では見えないことをレビューで確認したため、残した。除外した名前の [anim:] が返答に付いても、ChatdollKit は未登録の名前としてスキップするだけで、会話は止まらない。Item 34 では、未使用のクリップから、rub_neck（AGIA_Idle_boyish_01_right_hand_on_neck。手は首の後ろではなく、頭の横、耳の後ろに行く）、sorry（AGIA_Idle_pitiable_01_right_hand_on_back_head）、listen（AGIA_Idle_calm_01_hands_on_back）の 3 本を追加した。等倍のレビューに合格したためである。listen は、iPhone と iPad の上半身の画面では腕がほとんど映らず、待機と区別が付かない（ELF-MN1 の全身表示では見える）。proud（classy_01）と pout（look_away_angry）は、実際の LLM との 15 往復で 1 回も付かず、等倍のレビューもしていないため、見送った（ブランチ ymat19/more-gestures に残している）。cute_02 は、動作の開始時に胸の服が裂けて破片が表示されるため、除外した。what_01、swing_body、shake_body、laugh_down、turn_left、turn_right は、破綻は無いが、登録済みの身振りと重複するか、会話での用途が少ないため、登録しない。cat_01（袖口の帯の伸び）、energetic_03（力こぶの姿勢がキャラクターに合うか）、cute_03（全身の構図）は、確認が残っているため、保留にした。 |
| IMERIS の作者の表情 | 作者が VRChat 用に作ったパッケージ（IMERIS (SDK3).unitypackage）に含まれる表情の .anim から、モーフと Weight の組み合わせを IMERIS.json の faces にコピーする。読み込み時に、VRM の BlendShapeAvatar に BlendShapeClip として追加し、VRMBlendShapeProxy.Reinitialize() を呼び出す。VRM のファイルは変更しない。登録するのは 24 個である。いずれも、髪が欠ける問題の修正（「IMERIS のマテリアルの描く順」）を適用した状態で、ELF-MN1 の箱からはみ出さない。先に登録した 15 個は、iPhone（iPhone 17 Pro Max と iPhone 14 Plus の画面サイズで測定した）と iPad の画面で、記号が画面の端で切れない。追加した 9 個（Smile、Doya、Shy、Awawa、Nice、Sleep、emotion_question、emotion_music、emotion_yuge）が画面の端で切れるかどうかは、2026-12-15 に、ローカルのエディターでスクリーンショットを取得し、等倍で確認した。iPad の 2048×2732（縦）では、9 個とも切れない（Sleep の「zzZ…」は、右端の約 16 ピクセル手前まで来る）。オーナーの iPad15,7 の縦向き（1640×2360）では、Sleep の「zzZ…」の「…」が右端で切れ、ほかの 8 個は切れない。iPad15,7 の横向き（2360×1640）では、9 個とも切れない。iPhone 14 Plus（1284×2778）では、Smile、Doya、Shy、Awawa、Sleep、emotion_question、emotion_music の記号が切れ、Nice の「!」は切れない。emotion_yuge の薄い湯気が切れるかどうかは、画像では判断できなかった。オーナーの決定の原文は「切れたままで登録する（本番は iPad と ELF-MN1）」であり、切れるものも登録する。emotion_question のモーフ名は emotion_? である。しかし、? は ChatdollKit の LLMContentProcessor が文の区切りとして扱うため、返答のタグが途中で分割される。そのため、名前は emotion_question にする。VRM に既にある Angry は、新しく追加せず、プリセットのクリップの内容を、作者の表情に置き換える。音声の感情タグとの対応は、backend/face_emotions.json に書く。 | VRM の BlendShapeAvatar には Joy などしか無く、作者が作成した表情を、返答のタグから呼び出せなかった。組み合わせには、作者が作ったものをそのまま使い、独自には考えない。Heart は、モーフのほかに、舌のオブジェクトの Renderer を表示しており、BlendShapeClip では扱えない。エモートの記号を含む表情は、表示すると髪が四角く欠けていたが、「IMERIS のマテリアルの描く順」の修正で欠けなくなった。原因は次のとおりである。作者の VRM では、記号（Imeris_option_mtoon）と髪（Imeris_hair_mtoon）が、同じ renderQueue 3000 の TransparentWithZWrite であり、Unity がカメラからの距離で描画順を決める。MToon は、アルファ 0 のピクセルを、D3D11 のときにしか破棄しない（MToonCore.cginc の clip は、SHADER_API_D3D11 の中にある）。そのため、記号が先に描画されると、iOS の Metal では、記号の透明な四角形も深度を書き込み、あとから描画する髪が描かれない。修正方法は次の行に書く。 |
| IMERIS のマテリアルの描く順 | AvatarProfile が、IMERIS.json の materials（マテリアル名、MToon の Render Mode、Render Queue のオフセット）を、読み込み時に MToon の Utils.GetMToonParametersFromMaterial と SetMToonParametersToMaterial で適用する。記号（Imeris_option_mtoon）は ZWrite なしの Transparent（3000）に、髪（Imeris_hair_mtoon）と下着（Imeris_underwear_mtoon）は TransparentWithZWrite の 2501 にして、髪と下着を記号より先に描画する。MToon の Utils を呼び出すため、app/Assets/SrdCompanion/Runtime に SrdCompanion.asmdef を置く。 | 前の行の、髪が欠ける問題を修正するためである。記号を ZWrite なしの Transparent にすれば、透明な四角形は深度を書き込まない。作者の VRM では、髪と下着が 3000 で、MToon の TransparentWithZWrite の範囲（2501〜2550、MToon の Utils.cs）の外にあるため、範囲内に変更する。この順序は、作者が VRChat 用に作った lilToon のマテリアル（髪と下着 2450、記号 3000）と同じである。MToon.asmdef は autoReferenced: false であり、asmdef の無いコード（Assembly-CSharp）からは参照できない。Managed Stripping Level は設定しておらず、IL2CPP の既定の Minimal である。Unity の文書（managed-code-stripping/configure）に「Unity doesn't remove any user-written code」とあるとおり、asmdef に移したコードも削除されない。採用しなかった案と理由: 記号を Cutout にすると、湯気（emotion_yuge）が硬い白い粒になり、Tear の半透明の涙が消える。描画順を変えずに記号を Transparent にするだけでは、Angry の記号の上に髪が描画される。 |

## ChatdollKit に重ねている所

ChatdollKit（v0.8.16、app/Assets/ChatdollKit/VENDOR.md）は、改変せずにコピーしている。動作を変えたい箇所は、公開されている delegate に、元の処理を残したまま処理を追加するか、継承でメソッドを置き換えている。ChatdollKit をバージョンアップするときは、次の表の箇所で、元の動作が変わっていないかを確認する。問題が修正されていれば、こちらの対処を削除する。動作が変わっていれば、処理が二重に適用されないかを確認する。

| 重ねているクラス | 重ねる先 | 何への対処か | 上げるときに見る所 |
|---|---|---|---|
| AvatarGestures | DialogProcessor.OnEndAsync | 会話の終了時に ModelController.StartIdling を呼び出し、身振りを待機に戻す。ModelController.AnimatedSay は、話し終えたあと、再生中の身振りの残り時間だけ待ってから待機に戻す。そのため、感情の姿勢が、音声認識の再開後も続いていた | AnimatedSay が待機に戻す方法。AIAvatar が Awake で設定する OnEndAsync |
| AvatarGestures | LLMContentProcessor.HandleSplittedText | 返答のストリームでタグだけが先に届くと、LLMContentProcessor がそれを音声の無い項目として切り分け、AIAvatar がその項目に StartIdlingOnEnd を設定する。そのため、身振りが始まる前に、待機アニメーションで上書きされていた。音声の無い項目では、StartIdlingOnEnd を解除する。あわせて、再生した身振りと表情の名前をログに出力する | LLMContentProcessor が文を切り分ける処理と、AIAvatar が StartIdlingOnEnd を設定する条件 |
| CompanionScreen | DialogProcessor.OnErrorAsync | 返答を受信できなかったことを、画面に表示する。AIAvatar が Awake で設定する既定の処理（エラー時に音声と表情を返す）は残す | AIAvatar の Awake の OnErrorAsync |
| ReportingSpeechSynthesizer | AIAvatarKitSpeechSynthesizer を継承し、DownloadAudioClipAsync(text, parameters, token) と GetCacheKey をオーバーライドする | 基底クラスは、POST /synthesize が失敗しても、LogError に出力して null を返すだけで、OnErrorAsync が呼ばれない。そのため、失敗を画面に表示する。また、基底クラスは [face:名前]（parameters["style"]）を送信しない。そのため、要求の本文を組み立て直して style_info を追加し、送信は基底クラスの DownloadAudioClipAsync(url, data, headers, token) を呼び出して行う。選択した声の ID も、style_info の voice に追加する。基底クラスの SpeechSynthesizerBase は、合成した音声を、文と parameters をキーにしてキャッシュし、再利用する。声の ID はそのキーに含まれないため、GetCacheKey で、キャッシュのキーに声の ID を追加する | 基底クラスが作る要求の本文（text、language）と、空の文の判定。この 2 つは、こちらにコピーしているため、基底クラスが変わっても気付けない。SpeechSynthesizerBase.GetCacheKey の実装（現在は、文と parameters の JSON のハッシュ） |
| SentryFilter | Sentry の SetBeforeSend（ChatdollKit の LogError のメッセージを前方一致で調べる） | 停止したときのキャンセルを、ChatdollKit が catch して LogError に出力するため、Sentry のエラーになる。次の 2 つのメッセージで始まるイベントは、送信しない。"Error at Say: The operation was canceled."（SpeechController.cs の Say の catch）と、"Error occured while processing AIAvatarKit text-to-speech: System.OperationCanceledException"（AIAvatarKitSpeechSynthesizer.cs の DownloadAudioClipAsync の catch） | 2 つの catch にある LogError のメッセージ。メッセージが変わると前方一致に該当しなくなり、キャンセルのたびに Sentry のエラーになる状態に戻る。キャンセルが TaskCanceledException で発生した場合も、該当しない |
| ConversationContextStore | AIAvatar.GetPayloads と、DialogProcessor.LLMServiceExtensions.OnStreamingEnd（先に設定されていた処理は残す） | AIAvatarKitService は、context_id をメモリー上にしか保持しないため、アプリを開き直すと新しい会話になる。そこで、成功した返答の llmSession.ContextId を PlayerPrefs に保存する。次回の起動後は、ChatdollKit が context_id を保持していない間だけ、要求の CustomParameters の context_id に設定する。CustomParameters は、AIAvatarKitService が設定する context_id を上書きする。そのため、毎回設定すると、ChatdollKit の context_id と contextTimeout が機能しなくなる。OnStreamingEnd は、要求のたびに LLMServiceExtensions から設定し直されるため、LLMServiceExtensions の側に設定する | AIAvatarKitService.StartStreamingAsync が、context_id と CustomParameters を要求に設定する順序（現在は CustomParameters があと）。GetContextId の contextTimeout の判定。DialogProcessor が OnStreamingEnd を呼び出す条件（現在は、成功した返答だけ）と、SetExtentions |
| SrdMicrophone | MicrophoneManager.MicrophoneProvider（ChatdollKit の IMicrophoneProvider） | Unity の Microphone API の代わりに、Swift の AVAudioEngine が録った音声を MicrophoneManager に渡す（前述の「発話の区切り」） | MicrophoneManager の StartMicrophone と GetAmplitudeData が、provider の Start と GetPosition を呼ぶ処理と、AudioClip から読む位置の扱い |
| ListenerSession | AIAvatarKitStreamSpeechListener の StartListening、StopListening、ResetSession と、private のフィールド webSocketAdapter。WebSocketClient の private のフィールド webSocket | Listener は、切断を検出せず、接続し直さない。接続の状態を毎フレーム読み、切れていれば接続し直す。返答、ミュート、試し聞きの開始では、サーバーのセッションを破棄する（前述の「発話の区切り」） | 2 つのフィールドの名前と型。StartRecognizerAsync と StopRecognizerAsync が、IsRecording と webSocketAdapter を変更する順序 |
| CompanionScreen | AIAvatarKitStreamSpeechListener.OnRecognized（AIAvatar が Awake で設定する。元の処理は残す）と OnPartialRecognized | 確定した結果を受けた時刻と文字数をログに出す。途中経過を吹き出しに表示する | AIAvatar の Awake が OnRecognized を設定する箇所と、Listener が partial と final を呼ぶ処理 |
| FaceBlendShapeSum | VRMFaceExpressionProxy.Update（ChatdollKit）が使う、UniVRM の VRMBlendShapeProxy.ImmediatelySetValue | 表情を切り替える間、VRMFaceExpressionProxy は、すべてのクリップに ImmediatelySetValue で値を書き込む。UniVRM は、クリップのモーフを上書きし、加算しない。モーフを共有するクリップの組（IMERIS で 87 組。作者の表情を追加した f89a956 から、ビルド 350 以降）では、並び順が後ろのクリップの値が残り、切り替え先の表情が描画されなかった（Smile → Joy の eye_joy が 0/100）。そこで、LateUpdate で、全クリップの現在の値を、VRMBlendShapeProxy の AccumulateValue と Apply（加算して書き込む）で適用し直す。uLipSyncBlendShape（口の母音のモーフ）と VRMBlink（まばたきの Blink）は、どちらも LateUpdate（実行順 0）で書き込む。これらがあとから書き込めるよう、実行順を -100 にする | VRMFaceExpressionProxy.Update が ImmediatelySetValue のままかどうか（加算する実装になっていれば、こちらの対処を削除する）。UniVRM の BlendShapeBindingMerger の AccumulateValue と Apply が、加算のままかどうか。uLipSyncBlendShape の updateMethod（LateUpdate）、VRMBlink が Blink を書き込む箇所（LateUpdate）、それぞれの実行順 |

AvatarGestures.Register は、AvatarBootstrap.Start が 1 回だけ発行する AvatarReady から呼び出される。2 回呼び出すと、上の 2 つの処理が二重に登録される。そのため、アバターを読み込み直す実装にするときは、Register が 1 回だけ実行されるようにする。

## 実機で最初に確認すること

次の 3 点は、ドキュメントからは判断できない。結果が想定と異なると、構成が変わる。そのため、[ロードマップ](roadmap.md)の、該当する機能を実装するフェーズで確認する。

| 確認すること | 外れた場合 | いつ |
|---|---|---|
| Unity が再生した音声を、iOS のエコーキャンセルで除去できるか（アバター自身の音声で、割り込みが誤って発生しないか） | 返答の音声も Swift 側の AVAudioEngine で再生し、リップシンク用の音量だけを Unity に返す（2〜5 日の追加） | 5-2 |
| SRD プラグインが、起動後に ELF-MN1 を抜き差ししても復帰できるか | iOS の外部アクセサリーの通知を監視し、自前で再接続する（1 日程度） | 3 |
| ELF-MN1 の電源を入れたときに、このアプリが起動するか。SrdDisplaySwitch は、ELF-MN1 と接続したとき（OnSRDManagerReadyEvent）に、表示を切り替えたあとで、PortraitSRDManager.SetIOSAutoLaunchApplicationName に Bundle ID（Application.identifier）を渡す。渡した名前の種類、値、戻り値を、「[SRD] 自動起動のアプリを設定した」の行に出力する。SRD プラグインの文書は「Application name」とだけ書いており、形式を示していない。C# の側は、文字列を加工せずにネイティブ（iOS の静的ライブラリ）に渡す。ネイティブの実装は読んでおらず、ライブラリに含まれる文字列にも、形式の手がかりは無い | 次のビルドで、表示名（SrdCompanion）を渡す。1 回の起動で両方を続けて渡すと、後の値で上書きされ、どちらが有効だったか分からない。そのため、ビルドを分ける | 6 |

## MVP の進め方

互いに無関係なコアを同じ回に含めない単位で TestFlight にデプロイし、オーナーが実機で確認してから、次の機能を追加する。回の分け方の原則と進捗は、[roadmap.md](roadmap.md) に書いている。
