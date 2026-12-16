# MVP ロードマップ

TestFlight にデプロイし、オーナーが実機で確認して合格してから、次の機能を追加する。1 回の確認に含める範囲は、次の 2 つの方針で決める。自動テストは作成しない。アプリとバックエンドの役割分担は [architecture.md](architecture.md) に、デプロイの方法は [delivery.md](delivery.md) に記載している。

互いに無関係なコアを、同じ回に 2 つ含めない。コアとは、動作するかどうかが不確実で、動作しないと後続の項目を確認できないものを指す。2 つ含めると、動作しなかったときに、どちらが原因なのかを実機で切り分けられない。

切り分けに影響しない項目は、まとめて確認してもらう。失敗しても、画面の表示や操作の違いから、原因となった項目を区別できるなら、回を分けない。分けると、オーナーが確認する回数が増えるだけになる。

## 回の並び

フェーズ 0 とフェーズ 1 では、デプロイして実機で操作できる経路と、IMERIS の表示までを実現した。その後は、音声で話しかけて返答を得る会話、ELF-MN1 への表示、UI の基盤と画面、表情と割り込み、仕上げの順に進める。ドキュメントからは判断できないリスクが 2 つある（ELF-MN1 の抜き差しと、返答の音声による割り込みの誤検出）。どちらも、それがコアになる回で確認する。

```mermaid
flowchart LR
  classDef done fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef now fill:#fff1c9,stroke:#b08a1e,color:#1b2230
  classDef next fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  S0["フェーズ 0<br/>デプロイの経路"]:::done
  S1["フェーズ 1<br/>IMERIS が立つ"]:::done
  S21["2-1<br/>文字起こし"]:::done
  S22["2-2<br/>AI の返答"]:::done
  S3["3<br/>ELF-MN1"]:::done
  S4["4<br/>UI の基盤と画面"]:::done
  SR["ELF-MN1 の部屋（簡易）"]:::done
  S51["5-1<br/>表情と身振り"]:::done
  SE["エモートと作者の表情<br/>Item 28"]:::done
  SC["声色<br/>Item 30"]:::now
  SG["未使用の身振りの追加"]:::now
  SA["音声認識<br/>Item 46"]:::now
  S52["5-2<br/>割り込み"]:::now
  S6["6<br/>仕上げ"]:::now
  SV["声の選択"]:::done
  SO["服装の切り替え"]:::next
  SL["家具と暮らしの動き"]:::next
  S0 --> S1 --> S21 --> S22 --> S3 --> S4 --> SR --> S51 --> SE --> SC --> SG --> SA --> S52 --> S6 --> SV --> SO --> SL
```

緑は完了した回、黄は実装中の回か、デプロイ済みでオーナーの確認を待っている回、青は未着手の回を表す。Sentry には、2026-12-15 の時点で、ビルド 383 のアプリのログがある。

## 進み具合

「確認すること」の列は、オーナーが 1 回のデプロイにつき実機で確認する内容である。見出しに「（案）」が付いた回は、分割方法の案であり、オーナーの確認を待っている。

| 回 | 確認すること | この切り方の理由 | 状態 |
|---|---|---|---|
| フェーズ 0 デプロイの経路 | TestFlight からインストールした空のアプリが起動する。iPhone の Safari で、自宅で動かしているバックエンドの GET /health を開ける | デプロイ用のワークフローと、自宅に置いたバックエンド用ホスト | 完了 |
| フェーズ 1 IMERIS が立つ | 端末の画面に IMERIS が、ロゴなしで正面を向いて立ち、呼吸とまばたきをして、こちらを見る。ツノと羽は表示されない | VRM と待機アニメーションのインポート | 完了 |
| 2-1 文字起こし | 話しかけると、SpeechAnalyzer が認識したテキストが画面に表示される | SpeechAnalyzer は、実機でしか確認できないコアである。この回では、バックエンドにも ChatdollKit の AIAvatar にも接続しない | 完了（ビルド 318 と 325 でオーナーが確認） |
| 2-2 AI の返答 | AI の返答が、テキストと Nagi の音声で返る。口が動き、吹き出しが表示される。返答の再生中は音声認識を停止し、再生が終わると再開する | コアは AI の返答（POST /chat）である。音声合成（POST /synthesize）、リップシンク（uLipSync）、吹き出しは、失敗しても画面の表示で区別できる。バックエンドの api と relay は、自宅のホストで稼働済みである | 完了（ビルド 325 でオーナーが確認） |
| 3 ELF-MN1 | ELF-MN1 に iPad を接続すると、アバターが ELF-MN1 に立体表示され、見る人の方を向く。iPad の画面には、操作用の UI と会話のテキストが表示される。接続していないときは、端末の画面にアバターが表示される。途中で抜き差しすると、表示先が切り替わる | コアは Sony の SRD プラグインである。同じビルドで、別々の操作として確認できる。最初のビルドでは、次の 2 点だけを確認する。SRD プラグインを含むビルドが TestFlight に受理されること。ELF-MN1 を接続していない端末で、フェーズ 1 とフェーズ 2 の動作が壊れていないこと。見る人の方を向く動作には Final IK 2.5 の LookAtIK を使い、その次のビルドで実装する。ELF-MN1 の立体表示には吹き出しを表示せず、使用してから要否を決める。抜き差しのあとに表示が復帰しない場合は、iOS の外部アクセサリ通知を監視し、自前で再接続する | 完了（オーナーが実機で、立体表示、抜き差し、View Space への収まりを確認） |
| 4 UI の基盤と画面 | UI の基盤を導入し、UI をリライトする。確認用のテキスト枠がなくなり、アバターが主役の画面になる。会話は読みやすい吹き出しで表示され、聞き取り中・考え中・発話中のどの状態かが一目で分かる。失敗したときは、理由が分かる文で表示される | 2-2 までの画面は、確認用の即時描画（OnGUI）と、SceneBuilder がコードで生成した吹き出しで構成しており、画面を構築するための基盤がなかった。UI フレームワークが定める形式のアセットで画面の構造と外観を定義し、設定画面（声の選択など）を後から追加できるようにする。確認用の表示は削除せず、非表示にする。外観は自作しない。既存の UI フレームワークとデザインシステムを選定し、提供されているコンポーネントと既定のテーマをそのまま使用する（色、余白、角の丸み、フォントサイズを独自に決めない） | 完了（ビルド 348 でオーナーが確認。通話型の UI、パステル調、接続中はダーク、下の帯なし） |
| ELF-MN1 の部屋（簡易） | ELF-MN1 の立体表示の中で、IMERIS が部屋に立っている。部屋は、パステル調の壁紙（ピンクの水玉）と木目の床でできている。頭上には、身長の 10% にあたる高さの壁が見える。足は床に接し、足元に影が落ちる。視点を左右・上下に動かしても、部屋の外は見えない。iPad の画面には、部屋は表示されない | 壁と床は、View Space の箱を構成する面のうち、奥・左・右・下の 4 面に配置する。Sony が Spatial Clipping の文書に書いている「View Space から出さない」に従い、箱の外には何も配置しない。面の配置は、SRD プラグインに同梱されている PortraitSRDisplayBox と同じである。ただし、PortraitSRDisplayBox のメッシュには UV が無く、テクスチャを貼れない。そのため Unity の Quad で構成し、PortraitSRDManager 配下の Presence の子に配置する（ELF-MN1 を接続している間だけ、PortraitSRDManager とともに表示される）。壁紙には Pixabay の画像（Pixabay Content License）を使う。画像は素材リポジトリの room/wallpaper/ に置き、assets.txt の指定で 1 枚を取得する。床には Poly Haven の Laminate Floor 02（CC0）を使う。壁は、既定の Directional Light に対して影になる側にある。そこで壁を Room レイヤーに設定して既定のライトの対象から除外し、部屋の面だけに効く環境光（ライトプローブ）と、見る人の位置に置いたスポットライトで照らす。床には既定のライトをそのまま当て、足元に淡い影（Shadow Strength 0.4、Soft、High）を落とす。アバター（MToon）のライティングは変更しない。合否は、品質ゲートの合格条件（10 項目）で確認する | 完了（ビルド 348 でオーナーが確認） |
| 5-1 表情と身振り | 返答の内容に合った表情と身振りが出る | 表情と身振りは、どちらも返答に含まれるタグ（`[face:Joy]` など）で決まる。身振りには Anime Girl Idle Animations を使い、ChatdollKit の ModelController にそのまま渡す（53 本。内訳は、うなずきや首かしげなどの加算レイヤー用が 13 本、手を振るなどの単発の身振り、感情別の待機アニメーションが 30 本） | 完了（ビルド 346） |
| エモートと作者の表情（Item 28） | 返答に合わせて、IMERIS の作者が作成した表情（VRChat 用の 18 個）とエモートが表示される | IMERIS の作者が提供している VRChat 用パッケージには、表情の .anim が含まれる。各 .anim が指定するモーフと Weight の組み合わせを IMERIS.json に記述しておき、VRM の読み込み時に BlendShapeClip として追加する。表示には、5-1 と同じく返答のタグ [face:名前] を使う | 完了（オーナーが確認。原文「出た」）。24 個の表情と、表情の切り替えの修正（FaceBlendShapeSum）は、main 1f3a307（ビルド 369）以降のビルドに含まれる。そのうち Sentry にログがあるのは、ビルド 370 と 383 である。24 個は、最初の 15 個に、9 個（Smile、Doya、Shy、Awawa、Nice、Sleep、emotion_question、emotion_music、emotion_yuge）を追加したものである。内訳は、IMERIS の作者による表情が 18 個（Niko、Wink、Close eye、Ha、Hau、Jito、Jito 2、Tehe、Angry（VRM の Angry の定義を、IMERIS の作者による表情に差し替えた）、Shock、Surprised、Tear、Smile、Doya、Shy、Awawa、Nice、Sleep）、エモート単独が 6 個（emotion_spark、emotion_sweat、emotion_sweat 2、emotion_question、emotion_music、emotion_yuge）である。ELF-MN1 では、24 個すべてで記号が View Space の箱に収まる。追加した 9 個のうち、オーナーの iPad15,7 では、縦向き（1640×2360）のときに Sleep の「…」が画面の右端で切れる。横向き（2360×1640）では 9 個とも切れない。iPhone 14 Plus では 7 個の記号が切れる（[architecture.md](architecture.md) の「IMERIS の作者の表情」）。オーナーの決定（原文「切れたままで登録する（本番は iPad と ELF-MN1）」）に従い、切れる表情も登録する |
| 声色（Item 30） | 返答の表情（Joy、Sorrow、Angry と、IMERIS の作者による表情のうち 7 個）に応じて、Nagi の声色が変わる | アプリは、[face:名前] を POST /synthesize の style_info に設定して送る。バックエンドは、合成する文を Aniwaffle の感情タグ（happy、sad、angry など）で囲む（architecture.md の「声色」）。Fun には、対応する Aniwaffle のタグが無いため、タグを付けない。IMERIS の作者による表情と感情タグの対応は、backend/face_emotions.json に定義する（c676fcd）。対応は、Niko、Wink、Tehe が happy、Hau が embarrassed、Tear が sad、Surprised と Shock が surprised である。後から、Smile と Nice を happy に、Shy を embarrassed に追加した | マージ済み。オーナーの確認待ち（アプリ側の変更は main e07ecd6 にあり、ビルド 350 以降に含まれる。バックエンドは本番にデプロイ済み） |
| 返答を待つ間の動き（採らない） | 利用者が話し終えてから返答が始まるまでの間、IMERIS が考え中の表情と身振りをして、静止して見えない | ChatdollKit の AIAvatar.ProcessingPresentations（LLM の応答を待つ間に表示する表情と身振り）を使う案である。現在の待ち時間（実際のバックエンドで、最初の音声まで 2.4〜3.0 秒）に合う設定が見つからなかった。試した設定は 3 通りある。ChatdollKit の作者（uezo）のデモと同じ設定（concern + nod を 20 秒）では、最初の文に [anim:] が無い返答のとき、2 文目の音声が身振りの終了まで再生されない（約 15 秒）。待ち時間より短い設定（0.3 秒 + 2.5 秒）では、音声の直前か発話の途中で腕を下ろす。また、concern は前腕が胸にめり込む。待ち時間より長く、頭だけを動かす設定（tilt_neck、look_away、nod を 3.5 秒）では、待ち時間が 1.5 秒のとき、[anim:] が無い返答で文と文の間隔が 0.10 秒から 0.30〜0.40 秒に延びる。ChatdollKit の作者（uezo）のコメントにあるとおり、返答に時間がかかる場合のための機能である | 採用しない（Item 31。ブランチ ymat19/processing-presentation に残してある） |
| 未使用の身振りの追加（Item 34） | 返答に合う身振りの種類が増える | Anime Girl Idle Animations のうち未使用のクリップを、5-1 と同じ方式で IMERIS.json に追加する。rub_neck、sorry、listen の 3 本を追加し、身振りは 15 個になった。proud と pout は、会話の返答でタグが付かず、レビューもしていないため、追加を見送った（ブランチ ymat19/more-gestures） | マージ済み（3 本）。オーナーの確認待ち（main 314b27b のビルド 358 以降に含まれる） |
| 返答の間（Item 32。外した） | 返答の文と文の間に、自然な間が入る | ChatdollKit の ModelController は、`[pause:秒]` タグがあると、次の音声を再生する前に間を入れる（ModelController.cs:271-278、SpeechController.cs:56-80）。character.md にこのタグの書き方を追加して有効化した（7dc5df7、a5c5c55）が、オーナーの指示で 2026-12-15 に character.md から削除した。当時 character.md に書いていたタグ数の制約（合計 2 個まで）は、了承も根拠も無く追加したものだったため、同日に削除した。アプリ側の処理は残っているが、返答にタグが含まれないため動作しない | 削除した（間のタグの削除は、オーナーの指示による。経緯は [backend.md](backend.md) の「形」に記載） |
| 音声認識（Item 46） | 話し終えると、無音（ChatdollKit の AIAvatar の既定値。会話中 0.4 秒、待機中 0.3 秒）で発話が区切られる。無音は、sherpa-onnx の VAD が音声で測るか、VAD が発話を検出していない間に最後の語の終わりから測る（Item 47。詳細は architecture.md の「無音時間の値」と「VAD による区切り」）。区切ったら、確定結果のテキストが送信される。区切りの直後に話し始めても、次の発話の冒頭が欠けない。返答の処理中に話した発話は、次の要求として送られ、進行中の返答を止める。返答の音声が鳴っている間の音声は SpeechAnalyzer に渡さず、VAD の発話区間で割り込みを判断する（Item 47。詳細は architecture.md の「返答の処理中と再生中の発話」）。ビルド 414（ELF-MN1 の経路、voice processing 無効）では、VAD が検出しなかった発話を、carry したあと、認識結果の遅れによって、話している途中で区切った。そこで、VAD が検出しない発話は (b) の無音時間を 0.8 秒にし、carry のあとは、新しい SpeechAnalyzer が最初の結果を出すまで最大 1.7 秒待つ（詳細は architecture.md の「VAD による区切り」） | 発話の区切りを、SpeechAnalyzer の finalizeAndFinish(through:) と、結果ストリームの終了で決める。区切りごとに SpeechAnalyzer を新しく生成し、その間に入力された音声はバッファーにためて、新しい SpeechAnalyzer に渡す。詳細は、[architecture.md](architecture.md) の「1 回の会話で起きること」に書いている。割り込みの処理（MicrophoneMuteBy を None にし、SpeechAnalyzerListener が OnBargeIn を呼ぶ）は、e2c7026（Item 47）で main にマージした | 実装中（main のビルド 376、380、383、387、388 をデプロイ済み。割り込みの処理を含む最初のビルドは、main b808f7f のビルド 439） |
| 5-2 割り込み（案） | 返答の途中で話しかけると、返答が止まる。返答の音声を聞いているだけでは止まらない。物音や誤認識では会話が始まらない | ビルドを複数に分ける。ビルド 1 のコアは、内蔵の音声経路（入力が内蔵マイク、出力が内蔵スピーカー）で voice processing が効くかどうかである。具体的には、マイク入力用の AVAudioEngine で有効化した voice processing（inputNode.setVoiceProcessingEnabled）が、Unity が再生する返答の音声を除去するかを確認する。Apple の文書には条件が書かれておらず、実機でしか確認できない。会話の動作は変更しない（返答の再生中は、音声認識を停止したままにする）。音声認識を停止していた間に破棄した認識結果の文字数を、ログに出力する。確認には、iPhone 14 Plus か iPad 単体を使う。ビルド 364〜370 では、Sentry のログで「voiceProcessing: enabled=true」の行より後に出力された「discarded:」の行を読む。対象は、音声認識を再開したときの 1 行と、その後に遅れて届いた確定結果の行である。「ほかに止める前の音声の結果」は利用者自身の発話なので、集計に含めない。合格の条件は 2 つある。黙って返答を最後まで聞いたときに、文字数がほぼ 0 であること。返答の再生中に話しかけたときに、文字数が計上されること。Item 46（ブランチ ymat19/speech-turn-official。main にマージ済み）以降は、返答の再生中の音声を SpeechAnalyzer に渡さない。そのため discarded の文字数は、エコーキャンセルが効いているかどうかに関係なくほぼ 0 になり、この方法では合否を判断できない。同じ行には、停止していた間の level の最大値（voice processing 適用後の入力音量）も出力されるが、合否を決める基準値は無い。割り込みのブランチで、返答の再生中も音声認識を続ける（音声を SpeechAnalyzer に渡す）経路を実装したら、その経路で返答の再生中に出力される partial と turn の行で判断する。内蔵の音声経路で「voiceProcessing: enabled=false 理由: …」が出力された場合、その端末では voice processing を使用できない。会話は従来どおり動作する。ELF-MN1 を接続したときの音声経路（出力が HDMI、入力が USB）では、このビルドは voice processing の有効化を試みない。使用できるかどうかが Apple の文書からは分からず、内蔵の音声経路と同じ回に含めるとコアが 2 つになるためである。同じビルドで、iPad 単体で voice processing を有効にした後に ELF-MN1 を接続する。このとき「voiceProcessing: enabled=false 理由: この経路では試さない（in=…, out=…）」が出力され、会話が従来どおり動作することを確認する。ELF-MN1 接続時の音声経路（入力が USBAudio、出力が HDMIOutput）での検証は、別のビルド（Item 36）で行う。先に、返答を再生している間の入力音量について、最大値を replyLevel の行に出力するビルド 392 をデプロイした（voice processing は ELF-MN1 の音声経路で無効のまま）。Item 36 のビルドは、ELF-MN1 の音声経路でも voice processing の有効化を試みる。会話の動作は変更しない。エコーが残っているかのしきい値は置かず、ビルド 392 の 10:33 UTC の 4 件（-26、-19、-33、-19 dB）と並べて、SrdDev が判断する。その次のビルドでは、割り込みの実装がコアになる（ChatdollKit の MicrophoneMuteBy を None に設定し、認識の途中結果のテキストを受けて OnBargeIn を呼ぶ）。この実装は、voice processing で返答の音声を除去できると確認できた音声経路にだけ適用する。誤検出への対策は、割り込みを実装したビルドで物音や誤認識が問題になった場合にだけ行う。その場合は、別のビルドで SpeechAnalyzer の SpeechDetector（音声の有無を検出するモジュール）を追加する。SpeechTranscriber の transcriptionConfidence（信頼度）には、Apple の文書にしきい値の記載が無い。そのため、値をログに出力して実測してから、オーナーがしきい値を決める。ビルド 1 で返答の音声を除去できなければ、返答の音声も Swift 側で再生する（追加で 2〜5 日かかる。着手前にオーナーの了承を得る） | 実装中。ビルド 1 は、main d20d901 のビルド 364 でデプロイ済みで、オーナーの確認待ちである。ビルド 2（割り込みの実装）のブランチ ymat19/phase5-2-barge-in（057fec2）は、main と両立しないため、マージしない。Item 46 の完了後に、main を前提に設計し直す。ELF-MN1 の音声経路を確認するビルド（Item 36）は、main にマージした。ビルド 392 の値（10:33 UTC の 4 件）と並べる値は、デプロイしたあとの実機で得る。 |
| 6 仕上げ（案） | アプリを再起動しても、前回の会話を続けられる。別の VRM を指定したビルドをデプロイすると、その VRM に固有の表情と待機アニメーションで立って話す。ELF-MN1 の電源を入れると、iPhone でこのアプリが起動する。待機中と切断前の ELF-MN1 には、黒一色か、指定した絵が表示される | 各項目は互いに独立している。ELF-MN1 に関する項目には、SRD プラグインの PortraitSRDManager が持つ SetIOSAutoLaunchApplicationName、SetScreenDisplayMode、IdleTexture、EFMSettings（Easy Fusion Mask）を使う。自動起動では、ELF-MN1 と接続したときに、SetIOSAutoLaunchApplicationName に Bundle ID を渡す。渡す名前の形式は、文書に記載が無い（[architecture.md](architecture.md) の「実機で最初に確認すること」）。自動起動と待機中の表示は、別のビルドにする。どちらも ELF-MN1 のネイティブの動作に依存し、文書に記載の無い点が結果を左右するためである。SetScreenDisplayMode、IdleTexture、EFMSettings は、現在は使用していない。IdleTexture が iOS で機能するかどうかは、文書に記載が無い。バックエンドの無停止での切り替えには、対応しない。調査のうえで、Item 41 を取り下げた。バックエンドを更新すると、ホストが新しいイメージに切り替える間、会話が約 7 秒中断する。影響がこの数秒間に限られるため、目標から外した。前回の会話の継続について: バックエンドでは、履歴の有効期限を撤廃した（main 148f426）。アプリは、context_id を PlayerPrefs に保存し、次回の起動時に要求へ付与する（ConversationContextStore）。ChatdollKit の contextTimeout（10 分）は変更していない | 実装中。会話の継続（Item 38）は完了した（オーナーが確認。原文「続いた」。バックエンド側は main 148f426 で、1 時間より古い履歴も LLM に渡す。アプリ側は ConversationContextStore で、context_id を保存し、次回の起動時に付与する）。ELF-MN1 の電源投入によるアプリの起動は、SetIOSAutoLaunchApplicationName を呼ぶ実装を main にマージした。実機での確認（渡す名前の形式）は、オーナーの操作待ちである。その他の項目は未着手である |
| 声の選択（Item 45） | アプリ内で Aniwaffle の女性の声を試聴できる。選択した声に切り替えると、返答がその声で再生される。男性の声は一覧に表示されない | バックエンド側もアプリ側も、main にマージ済みである。バックエンドは、POST /synthesize の style_info に `voice`（声の ID）があれば、その声で合成する。`voice` が無いか、ID が一覧に無い場合は、Nagi で合成する（AIAvatarKit の SpeechSynthesizerRouter を使用。[backend.md](backend.md)）。一覧は女性の声 11 人（Nagi、Poppy、Shiho、Indie、Yukino、Reika、Kohana、Ritsuka、Chinatsu、Maki、Miharu）である。Aniwaffle が返す声の一覧（GET /v1/voices、22 件）には性別の項目が無いため、この一覧はリポジトリ内に定義している。アプリ側の実装は、[architecture.md](architecture.md) の「声の選択（アプリ）」に書いている。内容は、右上のメニューにある「声」の一覧、試聴、選択した ID の PlayerPrefs への保存、style_info の voice に ID を設定して送る処理である | 完了（バックエンドもアプリも main にマージ済み。オーナーの指示（原文「クローズしろ」）で、Item 45 をクローズした） |
| 服装の切り替え（案） | アプリ内で、イメリスの服を別の服に切り替えられる（素材リポジトリにある outfits/IMERIS_maid.unitypackage のメイド服） | メイド服は VRM ではなく、VRChat 向けの FBX とプレハブである（マテリアルは lilToon と UTS、揺れものは PhysBone）。そのため、Unity の Editor で IMERIS に着せて、VRM 0.x 形式でエクスポートし直す作業が 1 回だけ必要になる | 未着手（急がない。必須のフェーズが完了してから着手する） |
| 家具と暮らしの動き（案） | 部屋に椅子などの家具があり、IMERIS が椅子に座ったり立ったりして、生活しているように見える | 家具には、CC0 の Kenney Furniture Kit を使う（OpenGameArt の kenney_furniturePack.zip。chair、chairCushion、chairRounded、loungeChair、loungeSofa、bench などの椅子と、wall、floorFull などを含む。CC0 なので公開リポジトリに置ける）。座る動作と立つ動作は、購入済みの Anime Girl Idle Animations（53 本）に含まれていない（含まれるのは、待機、加算レイヤー用、身振り、walk と run だけである）。座った状態の待機アニメーションと、座る・立ち上がる遷移のアニメーションを、既存の素材から別途用意する必要がある（候補は未調査。Mixamo の座りのアニメーションなどが考えられるが、ライセンスと Humanoid での利用方法は確認していない）。View Space の箱は小さいため、家具を置くとアバターを小さくする必要がある。大きさのバランスは、オーナーと相談して決める | 未着手（簡易な部屋の後に着手する） |

確認には、iOS 26 の iPhone か iPadOS 26 の iPad と、自宅の Wi-Fi が必要である（SpeechAnalyzer は 26 以降で利用できる）。2-1 の初回は、日本語の認識モデルをダウンロードするため、インターネット接続も必要になる。3 の確認には、ELF-MN1 と、それに接続する iPad が必要である（iPad は本番の端末。対応機種は、フェーズ 3 で公式の一覧を見て確認する）。6 の確認には、2 体目の VRM が必要である（現在は IMERIS だけ）。

## 確認が済んだら外すもの

実機で値を測定するために、一時的に追加している処理の一覧である。確認が完了したら削除し、この一覧からも消す。

| もの | 何を測るか | 外す条件 |
|---|---|---|
| StartupLog.cs が起動時に出力する「[App] 起動のきっかけ」の行（SrdLaunchReason.mm が、Unity の AppDelegateListener の通知から読んだ launchOptions のキーと、その時点の applicationState。Item 42） | ELF-MN1 の電源を入れたときに、アプリが自動起動したか。ELF-MN1 による起動でどのキーと状態が入るかは、Apple の文書（UIApplication.LaunchOptionsKey）にも SRD プラグインの文書にも無いので、実機のログで確認する | 自動起動を 1 回確認できたとき |
| SrdSpeech.swift が出力する discarded の行（音声認識を停止していた間に届いて破棄した認識結果の件数と文字数、および停止した時点で区切る前だった発話の文字数） | 5-2 のビルド 1 で、voice processing がマイク入力から返答の音声を除去するか。文字数で判断できるのは、ビルド 364〜370 だけである。Item 46 以降は、返答の再生中の音声を SpeechAnalyzer に渡さないため、voice processing が効いているかどうかに関係なく、文字数はほぼ 0 になる（停止していた間の level の最大値は出力される） | 5-2 のビルド 1 について、実機での結果が得られたとき |
| SrdSpeech.swift が出力する obsLevel、obsResult、obsWords、obsCheck、obsVolatile の行と、SpeechAnalyzerListener が行末に付ける Swift の時刻と位置（Item 46 の観測。[architecture.md](architecture.md)） | 発話の途中で区切られる原因。区間ごとの音量、認識結果が到着する時刻と range、区切りを判断する処理の値、volatileRange の変化を、同じ時間軸に並べる。出力したログに、区切りの方式の候補（音量、いまの方式など）を当てはめて、発話の途中で区切られる回数を数える | 区切りの方式を決め、その方式で発話の途中で区切られないことを実機で確認したとき。Sentry の量が枠を超えそうなとき（行を減らす） |
| SrdSpeech.swift が出力する turnInfo の行のうち、発話の区切りを計測する項目（区切った時点の無音の長さ、語間の無音の最大値、0.5 秒以上の語間の回数、区切ってから 3 秒以内に次の発話が始まった回数とその間隔、finalize にかかった秒数、語の終了時刻を audioTimeRange と range のどちらから取得したかの件数） | 無音時間（AIAvatar の既定値。会話中 0.4 秒、待機中 0.3 秒。Item 47 の前は会話中と待機中とも 0.8 秒で、ビルド 392 までは既定値だった）で、発話の途中で区切っていないか。finalize に何秒かかるか。volatile の結果に audioTimeRange が付くか | 実機のデータを基に、設定値と取得方法を決めたとき |
| SrdSpeech.swift が出力する obsVad と obsVadTime の行（Item 47。[architecture.md](architecture.md) の「VAD による区切り」） | VAD が返した発話区間の位置と、確定するまでの遅れ。タップのスレッドで VAD の推論にかかる時間 | VAD で区切る動作と推論の時間を、実機のログで確認したとき |
| SrdDisplaySwitch が出力する、接続の試行の回数と経過時間、「接続の失敗の詳細」の行、Application.quitting の行と、SrdScreenLog.mm が返す UIScreen の値（Item 40。読み方は [development.md](development.md#elf-mn1-の接続の失敗を読む)） | ELF-MN1 に接続できなかった原因（ビルド 392 の 11:07 UTC の起動）。失敗の経路（SelectDevice、機器の準備、Init、StartConnection）と、直前の起動の終わり方。SrdXrInit が 6 と 8 のどちらで失敗したか | 接続の失敗の原因が確定したとき |
