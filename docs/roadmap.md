# MVP ロードマップ

TestFlight でデプロイし、オーナーが実機で確認して通ってから次を足す。1 回の確認に何を含めるかは、次の 2 つで決める。自動テストは作らない。アプリとバックエンドの分担は [architecture.md](architecture.md)、デプロイの方法は [delivery.md](delivery.md) にある。

別件のコアを、同じ回に 2 つ含めない。コアとは、それ自体が動くかが不確かで、動かないと後ろが確認できないものを指す。2 つ含めると、動かなかったときにどちらが悪いのかを実機で切り分けられない。

切り分け上、互いに干渉しないものは、まとめて確認してもらう。失敗しても画面の表示や操作の違いでどれが悪いかを区別できるものまで回を分けると、オーナーの確認の回数が増えるだけになる。

## 回の並び

フェーズ 0 とフェーズ 1 で、デプロイして触れる経路と、IMERIS が立つところまでを通した。そのあと、話して返事が来るところ、ELF-MN1 への表示、UI の基盤と画面、表情と割り込み、仕上げと進む。ドキュメントからは判断できない 2 つのリスク（ELF-MN1 の抜き差しと、返答の声で割り込みが誤って起きないか）は、それがコアになる回で確認する。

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
  SE["エモートと作者の表情<br/>Item 28"]:::now
  SC["声色<br/>Item 30"]:::now
  SG["未使用の身振りの追加"]:::now
  S52["5-2<br/>割り込み"]:::now
  S6["6<br/>仕上げ"]:::now
  SV["声の選択"]:::now
  SO["服装の切り替え"]:::next
  SL["家具と暮らしの動き"]:::next
  S0 --> S1 --> S21 --> S22 --> S3 --> S4 --> SR --> S51 --> SE --> SC --> SG --> S52 --> S6 --> SV --> SO --> SL
```

緑は済んだ回、黄は作っている回かデプロイしてオーナーの確認を待っている回、青はまだの回を表す。アプリのログ（Sentry）は 2026-12-14 のビルド 348 のものが最新で、ビルド 350 以降はまだ実機で起動されていない（2026-12-15 に確認）。

## 進み具合

「確認すること」が、オーナーが 1 回のデプロイで実機で見ることである。見出しに「（案）」が付いた回は、切り方の案で、オーナーの確認を待っている。

| 回 | 確認すること | この切り方の理由 | 状態 |
|---|---|---|---|
| フェーズ 0 デプロイの経路 | TestFlight からインストールした空のアプリが起動する。iPhone の Safari から自宅のバックエンドの GET /health が開ける | デプロイの workflow と自宅のバックエンド用ホスト | 済み |
| フェーズ 1 IMERIS が立つ | 端末画面で IMERIS が、ロゴなしで正面を向いて立ち、呼吸し、まばたきし、こちらを見る。ツノと羽は出ない | VRM と待機アニメのインポート | 済み |
| 2-1 文字起こし | 話しかけると、SpeechAnalyzer が認識した文字が画面に出る | SpeechAnalyzer は、実機でしか確認できないコア。バックエンドにも ChatdollKit の AIAvatar にもつながない | 済み（ビルド 318 と 325 でオーナーが確認） |
| 2-2 AI の返答 | AI の返答が、文字と Nagi の声で返る。口が動き、吹き出しが出る。返答の間は聞き取らず、終わるとまた聞き取る | コアは AI の返答（POST /chat）。声（POST /synthesize）、口の動き（uLipSync）、吹き出しは、失敗しても画面の表示で区別できる。バックエンドの api と relay は自宅のホストで既に動いている | 済み（ビルド 325 でオーナーが確認） |
| 3 ELF-MN1 | ELF-MN1 に iPad をつなぐと、アバターが ELF-MN1 に立体で出て、見る人の方を向く。iPad の画面には操作と会話の文字が出る。つながなければ端末画面にアバターが出る。途中で抜き差しすると切り替わる | コアは Sony の SRD プラグイン。同じビルドで、別々の操作として確認できる。最初のビルドでは、SRD プラグインを含むビルドが TestFlight に受け付けられるかと、つながっていない端末でフェーズ 1 とフェーズ 2 が壊れていないかだけを確認する。見る人の方を向くのは Final IK 2.5 の LookAtIK で、その次のビルドで実装する。ELF-MN1 の立体表示の中には吹き出しを出さず、使ってから決める。抜き差しから戻れなければ、iOS の外部アクセサリ通知を見て自前でつなぎ直す | 済み（オーナーが実機で、立体表示、抜き差し、View Space への収まりを確認） |
| 4 UI の基盤と画面 | UI の基盤を導入し、UI をリライトする。確認用の文字の枠が消え、アバターが主役の画面になる。会話は読みやすい吹き出しで出て、いま聞いているのか・考えているのか・話しているのかが一目で分かる。失敗の理由は読める形で出る | 2-2 までの画面は、確認用の即時描画（OnGUI）と、SceneBuilder がコードで組んだ吹き出しで、画面を作るための土台がなかった。基盤の正規の資産で画面の構造と見た目を持ち、あとで設定の画面（声の選択など）を足せるようにする。確認用の表示は消さずに隠す。見た目は自作せず、既製の UI フレームワークとデザインシステムを選び、その出来合いのコンポーネントと既定のテーマをそのまま使う（色、余白、角の丸み、書体の大きさをこちらで決めない） | 済み（ビルド 348 でオーナーが確認。通話型の UI、パステル調、接続中はダーク、下の帯なし） |
| ELF-MN1 の部屋（簡易） | ELF-MN1 の立体表示の中で、IMERIS がパステル調の壁紙（ピンクの水玉）と木目の床の部屋に立っている。頭の上に背の高さの 10% の壁が見え、足は床に立ち、足元に影が落ちる。見る位置を左右・上下に動かしても、部屋の外は見えない。iPad の画面には部屋は出ない | 壁と床は View Space の箱の奥・左・右・下の面に置く（Sony の Spatial Clipping の文書の「View Space から出さない」のとおり、箱の外には何も置かない）。面の並びは SRD プラグイン同梱の PortraitSRDisplayBox と同じだが、そのメッシュには UV が無くテクスチャを貼れないので、Unity の Quad で組み、SRD のマネージャーの Presence の子に置く（マネージャーごと、つないでいる間だけ出る）。壁紙は Pixabay（Pixabay Content License）の画像を素材リポジトリの room/wallpaper/ に置き、assets.txt で 1 枚を取る。床は Poly Haven の Laminate Floor 02（CC0）。壁は既定の Directional Light の影の側になるので、壁を Room のレイヤーにして既定のライトから外し、部屋の面だけの環境光（光のプローブ）と、見る人の位置からのスポットで照らす。床は既定のライトのままで、足元に淡い影（Shadow Strength 0.4、Soft、High）を受ける。アバター（MToon）の当たり方は変えない。品質ゲートの合格の条件（10 項目）で見る | 済み（ビルド 348 でオーナーが確認） |
| 5-1 表情と身振り | 返答に合った表情と身振りになる | どちらも、返答に付くタグ（`[face:Joy]` など）で決まる。身振りは Anime Girl Idle Animations（53 本。うなずきや首かしげなどの加算のレイヤー 13 本、手を振るなどの一度きりの身振り、感情ごとの待機 30 本）を、ChatdollKit の ModelController にそのまま渡す | 済み（ビルド 346） |
| エモートと作者の表情（Item 28） | 返答に合わせて、IMERIS の作者が作った表情（VRChat 用の 19 個）とエモートが出る | 作者の VRChat 用のパッケージの表情の .anim の、モーフと Weight の組み合わせを、IMERIS.json から読み込み時に VRM の BlendShapeClip として足し、5-1 と同じく返答のタグ [face:名前] で出す | 作っている。15 個はオーナーの確認待ち（main 712e01d のビルド 351 から）。残りの 9 個（Smile、Doya、Shy、Awawa、Nice、Sleep、emotion_question、emotion_music、emotion_yuge）も足して 24 個にした（レビューに合格して main に入れた。TestFlight のビルドはまだ）。作者の表情が 18 個（Niko、Wink、Close eye、Ha、Hau、Jito、Jito 2、Tehe、Angry（VRM の Angry の中身を作者のものに差し替え）、Shock、Surprised、Tear、Smile、Doya、Shy、Awawa、Nice、Sleep）、エモート単独が 6 個（emotion_spark、emotion_sweat、emotion_sweat 2、emotion_question、emotion_music、emotion_yuge）。ELF-MN1 では 24 個とも記号が箱に収まる。足した 9 個のうち、オーナーの iPad15,7 の縦向き（1640×2360）では Sleep の「…」が画面の右端で切れ、横向き（2360×1640）では 9 個とも切れない。iPhone 14 Plus では 7 個の記号が切れる（[architecture.md](architecture.md) の「IMERIS の作者の表情」）。オーナーの決定の原文「切れたままで登録する（本番は iPad と ELF-MN1）」のとおり、切れるものも登録する |
| 声色（Item 30） | 返答の表情（Joy、Sorrow、Angry と、作者の表情のうち 7 個）に合わせて、Nagi の声色が変わる | アプリが [face:名前] を /synthesize の style_info で送り、バックエンドが Aniwaffle の感情タグ（happy、sad、angry など）で文を包む（architecture.md の「声色」）。Fun は Aniwaffle に当たるタグが無いので付けない。作者の表情の対応（Niko、Wink、Tehe は happy、Hau は embarrassed、Tear は sad、Surprised と Shock は surprised。あとから Smile と Nice は happy、Shy は embarrassed を足した）は backend/face_emotions.json に置く（c676fcd） | 入れた。オーナーの確認待ち（アプリの側は main e07ecd6 で、ビルド 350 から入っている。バックエンドは本番に出ている） |
| 返答を待つ間の動き（採らない） | 話し終えてから返答が始まるまでの間、IMERIS が考えている表情と身振りになり、固まって見えない | ChatdollKit の AIAvatar.ProcessingPresentations（LLM の応答を待つ間に出す表情・身振り）。いまの待ち（本物のバックエンドで、最初の声まで 2.4〜3.0 秒）に合う形が無かった。作者のデモの形（concern + nod を 20 秒）は、最初の文に [anim:] の無い返答で、2 つ目の文の声が身振りの終わりまで止まる（約 15 秒）。待ちより短い形（0.3 秒 + 2.5 秒）は、声の直前か話の途中で腕を下ろし、concern は前腕が胸にめり込む。待ちより長い頭だけの形（tilt_neck、look_away、nod を 3.5 秒）は、待ち 1.5 秒で [anim:] の無い返答の文の間が 0.10 秒から 0.30〜0.40 秒に延びる。作者のコメントのとおり、返答に時間がかかるとき向けの機能 | 採らない（Item 31。ブランチ ymat19/processing-presentation に残す） |
| 未使用の身振りの追加（Item 34） | 返答に合う身振りが増える | Anime Girl Idle Animations の未使用のクリップから、5-1 と同じ形で IMERIS.json に足す。rub_neck、sorry、listen の 3 本を足して身振りは 15 個。proud と pout は会話で付かず、レビューもしていないので見送った（ブランチ ymat19/more-gestures） | 入れた（3 本）。オーナーの確認待ち（main 314b27b のビルド 358 から入っている） |
| 返答の間（Item 32。外した） | 返答の文と文の間に、自然な間が入る | ChatdollKit の ModelController は `[pause:秒]` のタグで次の声の前に間を入れる（ModelController.cs:271-278、SpeechController.cs:56-80）。character.md に間のタグの書き方を足して入れた（7dc5df7、a5c5c55）が、オーナーの指示で 2026-12-15 に character.md から外した。そのとき書いていた、タグの数の制約（合わせて 2 個まで）は、了承も根拠も無く入れたものだったので、同じ日に外した。アプリの側の処理は残っているが、タグが出ないので働かない | 外した（間のタグは、オーナーの指示。経緯は [backend.md](backend.md) の「形」） |
| 5-2 割り込み（案） | 返答の途中で話しかけると止まる。返答の声を聞いているだけでは止まらない。物音や聞き違いで会話が始まらない | ビルドを分ける。ビルド 1 のコアは、内蔵の経路（入力が内蔵マイク、出力が内蔵スピーカー）で、マイクのエンジン（AVAudioEngine）に入れた voice processing（inputNode.setVoiceProcessingEnabled）が、Unity の鳴らす返答の声を消すか。Apple の文書に条件が書いておらず、実機でしか分からない。会話の動きは変えず（返答の間は聞き取りを止めたまま）、聞き取りを止めていた間に捨てた結果の文字数をログに出す。確認は iPhone 14 Plus か iPad 単体で行う。ビルド 364〜370 では、Sentry の「voiceProcessing: enabled=true」の行が出たあとの、「discarded:」の行を読む（聞き取りに戻すときの 1 行と、そのあとに遅れて届いた確定の行。「ほかに止める前の音声の結果」は利用者自身の発話なので、数に入れない）。黙って返答を最後まで聞いた回で文字数がほぼ 0、返答の間に話しかけた回で文字数が出れば合格。Item 46（ブランチ ymat19/speech-turn-official）からは、返答の間の音声を解析器に渡さないので、discarded の文字数は、エコーキャンセルが効いていてもいなくてもほぼ 0 になり、この読み方では合否を読めない。同じ行の、止めていた間の level の最大（voice processing のあとの入力の音量）は出るが、合否を決める基準の値は無い。割り込みのブランチで、返答の間も聞き取る（音声を解析器に渡す）経路ができたら、その経路の返答の間の partial と turn の行で読む。内蔵の経路で「voiceProcessing: enabled=false 理由: …」が出たら、その端末では voice processing を使えず、会話はいまどおり動く。ELF-MN1 の経路（出力が HDMI、入力が USB）では、このビルドは voice processing を試さない（使えるかが Apple の文書で分からず、内蔵の経路と同じ回に入れるとコアが 2 つになる）。同じビルドで、iPad 単体で有効にしたあと ELF-MN1 をつなぎ、「voiceProcessing: enabled=false 理由: この経路では試さない（in=…, out=…）」が出て、会話がいまどおり動くことを確認する。ELF-MN1 の経路で試すのは、内蔵の経路の結果を見てから、別のビルドにする。その次のビルドのコアは割り込みの配線（ChatdollKit の MicrophoneMuteBy を None にし、途中経過の文字で OnBargeIn を呼ぶ）で、voice processing で返答の声が消えると分かった経路だけに入れる。誤反応は、割り込みを入れたビルドで物音や聞き違いが問題になったときだけ、別のビルドでSpeechAnalyzer の SpeechDetector（声の有無の判定）を足す。SpeechTranscriber の transcriptionConfidence（信頼度）は、Apple の文書にしきい値がないので、値をログに出してからオーナーが決める。ビルド 1 で返答の声が消えなければ、返答も Swift 側で鳴らす（2〜5 日の追加。先にオーナーの了承を取る） | 作っている。ビルド 1 は main d20d901 のビルド 364 でデプロイ済みで、オーナーの確認待ち。ビルド 2（割り込みの配線）はブランチ ymat19/phase5-2-barge-in で、レビューに合格し、main には入れていない |
| 6 仕上げ（案） | アプリを開き直しても前の話の続きができる。別の VRM を選んだビルドがデプロイされ、その VRM 独自の表情と待機アニメで立って話す。ELF-MN1 の電源を入れると iPhone のこのアプリが起動し、待機中や切断の前の ELF-MN1 は黒か決めた絵になる。バックエンドを更新しても、会話が止まらない（いまは、ホストの切り替えの間に約 7 秒止まる） | 互いに独立。ELF-MN1 の分は SRD プラグインの PortraitSRDManager の SetIOSAutoLaunchApplicationName、SetScreenDisplayMode、IdleTexture、EFMSettings（Easy Fusion Mask）を使う。どれもいまは使っていない。IdleTexture が iOS で効くかは文書に書かれていない。バックエンドの無停止の切り替えの方法は、まだ調べていない。前の話の続き: バックエンドは履歴の期限を外した（main 148f426）。アプリは context_id を PlayerPrefs に残して次の起動で付ける（ConversationContextStore）。ChatdollKit の 10 分（contextTimeout）は変えていない | 作っている（アプリを開き直しても続く分と、ELF-MN1 の電源で起動する分。バックエンドの側は main 148f426 で、1 時間より古い履歴も LLM に渡す。アプリの側の、context_id を残して次の起動で付ける分（ConversationContextStore）も main に入れた。ELF-MN1 の電源を入れるとこのアプリが起動する分は、SetIOSAutoLaunchApplicationName を呼ぶブランチ ymat19/srd-auto-launch にあり、main には入れていない。ほかの分はまだ） |
| 声の選択（Item 45） | アプリの中で Aniwaffle の女性の声を試し聞きし、選んだ声に切り替えると、返答がその声になる。男性の声は一覧に出ない | バックエンドは入れた: /synthesize の style_info の `voice` に声の ID があれば、その声で合成し、無いか一覧に無ければ Nagi のまま（AIAvatarKit の SpeechSynthesizerRouter。[backend.md](backend.md)）。一覧は女性の声 11 人（Nagi、Poppy、Shiho、Indie、Yukino、Reika、Kohana、Ritsuka、Chinatsu、Maki、Miharu）で、Aniwaffle の声の一覧（GET /v1/voices、22 件）に性別の項目が無いので、こちらで持つ。アプリの側（右上のメニューの「声」の一覧、試し聞き、選んだ ID の PlayerPrefs への保存と、style_info の voice で送る所）はブランチ ymat19/voice-select で、レビュー待ち（[architecture.md](architecture.md) の「声の選択（アプリ）」） | 作っている（バックエンドは main。アプリはブランチ ymat19/voice-select） |
| 服装の切り替え（案） | イメリスの服を、アプリの中で別の服（素材リポジトリの outfits/IMERIS_maid.unitypackage のメイド服）に切り替えられる | メイド服は VRM ではなく、VRChat 向けの FBX とプレハブ（lilToon と UTS のマテリアル、PhysBone）なので、Unity の Editor で IMERIS に着せ、VRM 0.x でエクスポートし直す 1 回きりの作業が要る | まだ（急がない。必須のフェーズが済んでから） |
| 家具と暮らしの動き（案） | 部屋に椅子などの家具があり、IMERIS が椅子に座ったり立ったりして暮らしているように見える | 家具は CC0 の Kenney Furniture Kit（OpenGameArt の kenney_furniturePack.zip。chair、chairCushion、chairRounded、loungeChair、loungeSofa、bench などの椅子と、wall、floorFull など。CC0 なので公開リポジトリに置ける）。座る・立つ動きは、購入済みの Anime Girl Idle Animations（54 本）には無い（待機・加算のレイヤー・身振り・walk と run だけ）。座りの待機と、座る・立ち上がる遷移のアニメーションを、既製品から別に用意する必要がある（候補は未調査。Mixamo の座りのアニメーションなどが考えられるが、ライセンスと Humanoid での使い方は確認していない）。View Space の箱は小さいので、家具を置くとアバターを小さくすることになり、大きさの釣り合いをオーナーと決める | まだ（簡易な部屋のあと） |

確認するには、iOS 26 の iPhone か iPadOS 26 の iPad（SpeechAnalyzer が 26 から）と自宅の Wi-Fi が要る。2-1 の初回は、日本語の認識モデルをダウンロードする回線も要る。3 には ELF-MN1 と、それにつなぐ iPad（本番の端末。対応の機種はフェーズ 3 で公式の一覧で確認する）が要る。6 には 2 体目の VRM が要る（今は IMERIS だけ）。

## 確認が済んだら外すもの

実機で値を測るために一時的に追加しているもの。確認が済んだら外し、この一覧からも消す。

| もの | 何を測るか | 外す条件 |
|---|---|---|
| SrdViewSpaceFit の Check（接続中に 5 秒ごとの「[SRD] 確認: 収まっている: …、はみ出し …」） | 待機アニメーションの範囲で合わせたアバターが、揺れもの（SpringBone）と LookAtIK の動きを含めて View Space の箱に収まっているか。はみ出すなら、どの向きにどれだけか | ELF-MN1 での実測で、はみ出しが無いと分かるか、はみ出しの量を合わせに足し終えたとき |
| SrdSpeech.swift の discarded の行（聞き取りを止めていた間に届いて捨てた結果の件数と文字数、止めたときに区切る前だった発話の文字数） | 5-2 のビルド 1 で、voice processing が返答の声をマイクから消すか。文字数で読めるのはビルド 364〜370 だけで、Item 46 からは返答の間の音声を解析器に渡さないので、文字数は効いていてもいなくてもほぼ 0 になる（止めていた間の level の最大は出る） | 5-2 のビルド 1 の実機の結果が出たとき |
| SrdSpeech.swift の turnInfo の行のうち、区切りを測る数（区切ったときの無音、語と語の間の無音の最大と 0.5 秒以上の間の回数、区切ってから 3 秒以内に次の発話が始まった回数と間の秒、finalize の秒、語の終わりを audioTimeRange と range のどちらで取ったかの件数） | ChatdollKit の作者の無音の値（会話中 0.4 秒、待機中 0.3 秒）で、話の途中で区切っていないか。finalize に何秒掛かるか。volatile の結果に audioTimeRange が付くか | 実機のデータで、値と取り方を決めたとき |
