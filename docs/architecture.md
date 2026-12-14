# 構成

2026-12-13 にオーナーと決めた、MVP を作る前の、アプリとバックエンドの分担。図の色で、既製品をそのまま使う部分（灰）、既製品を設定だけで使う部分（緑）、自前で書く部分（青）を区別している。

## アプリとバックエンドの分担

アプリの土台は ChatdollKit に任せる。アプリで自前で書くのは、端末上の音声認識（SpeechAnalyzer）を ChatdollKit に差し込む橋渡し、ELF-MN1 と端末画面の切り替え、ELF-MN1 の View Space にアバターを収める計算、ビルド時の VRM インポートと、実行時に UniVRM で読んだ VRM を ChatdollKit に渡す数行だけ。

バックエンドは AIAvatarKit の HTTP サーバー（AIAvatarHttpServer）をそのまま立て、Aniwaffle は設定だけで使う。自前で書くのは、サーバーの起動スクリプトとキャラクター定義、それに Claude への中継の 3 つ。中継は Agent SDK を常駐させ、OpenAI 互換のエンドポイント POST /v1/chat/completions でトークン単位に流す。claude-code-openai-wrapper は返答が全文そろうまで何も返さず、音声会話では無言の間ができるので使わない。バックエンドは api と relay（Claude 中継）の 2 サービスで、作りと実測は [backend.md](backend.md) にある。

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
    TTSA["Aniwaffle 接続<br/>OpenAI 互換の音声合成を設定で使う"]:::config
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

声は端末上で文字にしてから送る。返答は文ごとに SSE で受信し、文ごとに合成した音声を受け取って順に再生するので、全文ができあがるのを待たずに話し始められる。利用者が話しかけると、途中経過の認識結果を受け取った時点で再生と生成を止め、次の発話の処理に移る。

音声のセッション（AVAudioSession）は、マイクを持つ Swift 側（SrdSpeech.swift）が 1 か所で決める。playAndRecord の既定の出力は受話口なので、defaultToSpeaker を付けて、Unity が鳴らす返答の声を内蔵スピーカーから出す。Unity の Player Settings の Prepare iOS for Recording と Force iOS Speakers when Recording は、Unity が自分でセッションを設定し直すときに Swift の設定と食い違わないよう、同じ向き（録音つき、スピーカー）にそろえておくだけで、決めるのは Swift である。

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
| ELF-MN1 につないでいる間の画面 | iPad の画面（Unity の 1 つめの画面）には操作と会話の文字を出し、アバターは ELF-MN1 の側だけに出す。つながっていないときは、端末の画面にアバターを出す。 | オーナーの決定。ELF-MN1 の側は立体の映像で、Screen Space の UI は出せない（SRD プラグインの Tips）。 |
| iPad と iPhone の画面の UI | UI Toolkit を基盤に、Unity 公式の App UI（com.unity.dt.app-ui 2.3.3）の出来合いのコンポーネントと既定のテーマ（dark）をそのまま使う。上端の AppBar に状態と確認用のボタン、その下にアバター、下に会話（ScrollView に ThreadMessage）を並べ、失敗は Toast、確認用の値は Modal の Dialog に出す。大きさのコンテキストは large（モバイル向けの公式のサンプル Navigation と同じ）。アバターはカメラを RenderTexture に描いて UI Toolkit の Image に出し、Panel の既定のバックグラウンドの上に並べる（App UI には、バックグラウンドを持って画面の下に常に出しておくパネルのコンポーネントが無く、文字をアバターの上に重ねると読めなかった）。日本語は、App UI の文書（custom-typography）のとおり、フォントの変数 --appui-font-weights-100 と 200 を Noto Sans JP に差し替える（CompanionTheme.tss）。 | 見た目を自作しない決まり（AGENTS.md）を満たす、Unity 公式のデザインシステム。エディタの再生モードで確認できる。3.0 系にあるチャット用のコンポーネント（ChatMessageBubble）は、プレリリースなので使わない。SwiftUI を重ねる形は、Unity 6000.3 の文書に手順が無く、エディタで見えないので採らない（6 回目のレビューの節 1 と、フェーズ 4 の基盤の確認）。 |
| ELF-MN1 の立体表示の中の吹き出し | フェーズ 3 の最初は出さない（会話の文字は iPad の画面だけ）。 | 実機で使ってから、オーナーが決める。 |
| ELF-MN1 がつながっていないとき | SRD プラグインの設定を「Run with SRDisplayManager disabled」にし、同じビルドが端末の画面だけで動く。 | 確認に使っている iPhone 14 Plus は USB-C を持たず、ELF-MN1 につなげない。 |
| SRD プラグインのインストール方法 | 同梱の package.json を使い、UPM の tarball のローカルパッケージ（manifest.json の file:）としてインストールする。tarball は素材リポジトリに置き、CI が取る。 | Sony は unitypackage でデプロイするが、ライブラリを Assets に手で写さない決まりなので、Unity の公式のパッケージの形を使う。 |
| 見る人の方を向く | 頭と上半身を見る人の位置へ向けるのは、Final IK 2.5 の LookAtIK（同梱の説明書とデモ「LookAt Controller」のとおり）。目は UniVRM の VRMLookAtHead のままにし、同じ目標を渡す。LookAtIK に目の骨は渡さず、同じ骨を二重に動かさない。 | 自前で骨を回転させない。Final IK は購入済みの既製品。 |
| ELF-MN1 に出すアバターの大きさと位置 | ビルドのときに SceneBuilder が、そのビルドの VRM を UniVRM で読み、待機アニメーションの 1 周（AnimationClip.SampleAnimation と SkinnedMeshRenderer.BakeMesh）の範囲を数え、その全体が View Space の箱に収まるように、SRDViewSpaceScale とマネージャーの位置を決める。つながるたびに同じ値を当て、表示の途中では変えない。余白は取らない。 | Sony の文書は、オブジェクトを View Space から出さないように置くよう求めていて、手前の面より手前は Spatial Clipping で切られる（ビルド 338 で断面が見えた）。余白の指針は Sony の文書に無い。配置と見た目はオーナーが後で詰める。範囲は、アバターを読み込んだときに数えると iPad で 6.7 秒画面が止まった（ビルド 341）ので、ビルドのときに数える。 |
| 身振り | Anime Girl Idle Animations（53 本。加算のレイヤー、一度きりの身振り、感情ごとの待機）を、ChatdollKit の ModelController の API（BaseParam、加算のレイヤー、RegisterAnimation、AddIdleAnimation）にそのまま登録する。 | 購入済みの既製品と、ChatdollKit の正規の API を使う。 |

## 実機で最初に確認すること

次の 2 点は、ドキュメントからは判断できない。ここで外れると構成が変わるので、[ロードマップ](roadmap.md)のそれが出るフェーズで確認する。

| 確認すること | 外れた場合 | いつ |
|---|---|---|
| Unity が鳴らした音を、iOS のエコー除去が打ち消せるか（自分の声で割り込みが誤発火しないか） | 返答の音声も Swift 側の AVAudioEngine で鳴らし、口パク用の音量だけを Unity に返す（2〜5 日の追加） | 5-2 |
| SRD プラグインが、起動後に ELF-MN1 を抜き差ししても復帰できるか | iOS の外部アクセサリ通知を監視し、自前で接続し直す（1 日程度） | 3 |

## MVP の進め方

別件のコアを混ぜない単位で TestFlight でデプロイして、オーナーが実機で確認してから次を足す。回の切り方の原則と進み具合は [roadmap.md](roadmap.md) にある。
