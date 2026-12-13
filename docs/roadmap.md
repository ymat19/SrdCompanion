# MVP ロードマップ

2026-12-13 時点の案。各段で TestFlight に配り、オーナーが実機で触って確かめてから次の段へ進む。自動テストは作らず、各段の終わりはオーナーの実機確認が通った時点とする。構成は [architecture.md](architecture.md) のとおり。図の色は、青が自前で書く段、黄がオーナーが実機で確かめることを表す。

2026-12-13 の時点で、段 0 はオーナーの実機確認が済んでいる。段 1 は実機確認で、向き・構図・呼吸・まばたき・視線・ロゴなしが通り、指摘はツノと羽を消すことだけだった。これはアバターごとの設定（app/Assets/Resources/Avatars/IMERIS.json）で隠し、再確認を待っている。

## 段の並びと、それぞれで確かめること

段 0 と段 1 で、配って触れる道を先に通す。段 2 で、話して返事が来るところまでをつなぐ。そのあと ELF-MN1 への表示、表情と割り込み、仕上げと進む。ドキュメントからは判断できない 2 つのリスクは、それが出る段で確かめる。ELF-MN1 の抜き差しは段 3、返答の音声が自分の割り込みを誤って起こさないかは段 4 で見る。

```mermaid
flowchart LR
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  classDef check fill:#fff1c9,stroke:#b08a1e,color:#1b2230
  S0["段 0　配る道<br/>空の Unity 6.3 プロジェクト<br/>push → macOS ランナー → TestFlight<br/>自宅に新しいバックエンド用ホスト<br/>GHCR → 自宅側が pull"]:::custom
  C0["確かめる：TestFlight から入れたアプリが起動する<br/>iPhone の Safari からバックエンドの<br/>/health が開ける"]:::check
  S1["段 1　IMERIS が立つ<br/>ビルド時に素材リポジトリから VRM を取り込む<br/>まばたき・待機アニメ・視線"]:::custom
  C1["確かめる：端末画面で IMERIS が<br/>呼吸し、まばたきし、こちらを見る"]:::check
  S2["段 2　話して返事が来る<br/>SpeechAnalyzer ブリッジ・Claude 中継<br/>AIAvatarKit＋Nagi の声・吹き出し・口パク<br/>（話している間はマイクを止める）"]:::custom
  C2["確かめる：話しかけると吹き出しに文字が出て<br/>Nagi の声で答え、口が合う<br/>最初の声が出るまでの秒数"]:::check
  S3["段 3　ELF-MN1 に立体表示<br/>接続を見て、SRD 描画と端末画面を<br/>自動で切り替える"]:::custom
  C3["確かめる：つなぐと立体になり、抜くと端末画面に戻る<br/>起動後の抜き差しでも戻る"]:::check
  S4["段 4　表情・身振り・割り込み<br/>#91;face:#93; と #91;anim:#93; のタグ・キャラクター定義<br/>話している最中に話しかけて止める"]:::custom
  C4["確かめる：返答に合った表情と身振りになる<br/>割り込むと止まる<br/>自分の声で誤って止まらない"]:::check
  S5["段 5　仕上げ<br/>アプリを再起動しても会話が続く<br/>ビルド時に 2〜3 体を切り替える"]:::custom
  C5["確かめる：昨日の話の続きができる<br/>別の VRM のビルドが届く"]:::check
  S0 --> C0 --> S1 --> C1 --> S2 --> C2 --> S3 --> C3 --> S4 --> C4 --> S5 --> C5
```

## 段ごとの中身

| 段 | 自前で書くもの | 設定だけで使うもの | 確かめるのに必要なもの | うまくいかなかったとき |
|---|---|---|---|---|
| 0 配る道 | workflow 2 本（アプリ、バックエンド）、Unity のシリアルをログで伏せる処理、自宅側の pull の timer | Unity プロジェクトの作成（Built-in RP、bundle id com.ymat19.srdcompanion）、fastlane match、自宅のバックエンド用ホスト（docker、age 鍵） | iPhone と TestFlight。自宅の Wi-Fi。 | ディスクは足りた。配布が遅ければ、書き出しを Linux に移して macOS と並行させ、送信を API 直送にする（済み。段 1 の内容で push から約 6 分半）。 |
| 1 IMERIS が立つ | アバターごとの設定（描画しないノード。IMERIS はツノと羽のメッシュ）、VRM と待機アニメの取り込みスクリプト（素材リポジトリ → StreamingAssets と Assets、CI では読み取り専用のデプロイ鍵で取得）、実行時に VRM を読み込んで待機・まばたき・視線・構図を付ける AvatarStage、素材を含む Library と Xcode プロジェクトの暗号化 | UniVRM 0.x（v0.127.2）、ChatdollKit v0.8.16 の VRMBlink（ソースを写した）、AnimeGirlIdleAnimations の AGIA_Idle_generic_01、VRMLookAtHead の Target | iPhone。 | ChatdollKit と Unity 6.3 の組み合わせは書き出せた（ビルド 298）。実機でモデルが後ろを向く、構図がずれるなら AvatarStage のカメラ位置を直す。 |
| 2 話して返事が来る | SpeechAnalyzer の Swift プラグインと ChatdollKit への差し込み、Claude 中継（約 200 行）、AIAvatarKit の server.py とキャラクター定義 | AIAvatarKit の HTTP サーバー、Aniwaffle（Nagi）、吹き出し、uLipSync、二重に音声を合成しない設定、Bearer 認証 | iOS 26 の iPhone（SpeechAnalyzer が iOS 26 から）。日本語の認識モデルを初回にダウンロードするための回線。 | 最初の声が遅ければ、中継とバックエンドのどこで時間がかかっているかをログの時刻で見る。 |
| 3 ELF-MN1 | 表示切り替えのコントローラ | SRD プラグインの PortraitSRDisplayManager、ELF-MN1 がつながっていなくても起動する設定、External accessory の許可 | ELF-MN1 と、USB-C で映像を出せる iPhone。 | 起動後の抜き差しから戻れなければ、iOS の外部アクセサリ通知を見て自前でつなぎ直す（1 日程度）。 |
| 4 表情・割り込み | キャラクター定義に表情タグの指示を足す、身振りの登録 | ChatdollKit の割り込み（話している間もマイクを止めない）、IMERIS 独自の表情はそのまま使える | iPhone（ELF-MN1 はあってもなくてもよい）。 | 返答の音声で割り込みが誤って起きるなら、返答も Swift 側で鳴らし、口パク用の音量だけを Unity に返す（2〜5 日の追加）。 |
| 5 仕上げ | 再起動後に会話をつなぐ処理（約 10 行）、VRM を選ぶビルド引数とアバターごとの設定 | AIAvatarKit の会話履歴（SQLite） | 2 体目以降の VRM（今は IMERIS だけ）。 | — |

## 進み具合

| 段 | 部分 | 状態 |
|---|---|---|
| 0 配る道 | バックエンド | 2026-12-13 に通った。main への push で GHCR にイメージが置かれ、約 2 分で自宅のバックエンド用ホストに反映される。iPhone の Safari での /health の確認はオーナー待ち。 |
