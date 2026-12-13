# 構成

2026-12-13 にオーナーと決めた、MVP を作る前の部品分担。図の色で、既製品をそのまま使う部分（灰）、既製品を設定だけで使う部分（緑）、自前で書く部分（青）を区別している。

## 全体の部品と分担

アプリの土台は ChatdollKit に任せる。アプリで自前で書くのは、端末上の音声認識（SpeechAnalyzer）を ChatdollKit に差し込む橋渡し、ELF-MN1 と端末画面の切り替え、ビルド時の VRM 取り込みの 3 つだけ。

バックエンドは AIAvatarKit の HTTP サーバー（AIAvatarHttpServer）をそのまま立て、Aniwaffle は設定だけで使う。自前で書くのは、サーバーの起動スクリプトとキャラクター定義、それに Claude への中継の 3 つ。中継は Agent SDK を常駐させ、OpenAI 互換の口でトークン単位に流す。claude-code-openai-wrapper は返答が全文そろうまで何も返さず、音声会話では無言の間ができるので使わない。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230

  subgraph phone["iPhone アプリ（Unity 6.3・Built-in RP）"]
    STT["SpeechAnalyzer ブリッジ<br/>Swift＋C#：マイク・エコー除去・逐次認識"]:::custom
    CDK["ChatdollKit v0.8.16<br/>会話制御・割り込み・タグ解釈・吹き出し"]:::config
    VRM["UniVRM 0.x ＋ uLipSync<br/>描画・まばたき・リップシンク"]:::stock
    IDLE["待機モーション<br/>AnimeGirlIdleAnimations・視線"]:::config
    SW["表示切り替え<br/>ELF-MN1 の接続を見てカメラを切り替える"]:::custom
    SRD["Sony SRD プラグイン v3<br/>PortraitSRDisplayManager"]:::stock
    INJ["VRM 取り込み（ビルド前のスクリプト）<br/>素材リポジトリ → StreamingAssets"]:::custom
  end

  subgraph be["バックエンド（Docker Compose）"]
    AAK["AIAvatarKit AIAvatarHttpServer<br/>/chat（SSE）・/synthesize・会話履歴（SQLite）"]:::config
    SRV["server.py と Dockerfile<br/>キャラクター定義・表情タグの指示"]:::custom
    TTSA["Aniwaffle 接続<br/>OpenAI 互換の音声合成を設定で使う"]:::config
    LLM["Claude 中継<br/>Agent SDK を常駐させ、OpenAI 互換の口でトークン単位に流す<br/>サブスクの OAuth トークンを使う"]:::custom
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

声は端末上で文字にしてから送る。返答は文ごとに SSE で届き、文ごとに合成した音声を受け取って順に再生するので、全文ができあがるのを待たずに話し始められる。利用者が話しかけると、途中経過の認識結果が届いた時点で再生と生成を止め、次の発話の処理に移る。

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
  S-->>C: 途中経過が届く
  C->>C: 再生と生成を止め、次の発話へ
```

## デプロイの流れ

自動化するのはこの図だけで、テストは挟まない。アプリは main に push すると、GitHub の macOS ランナーでビルド番号を決めて fastlane match（readonly）で署名の素材を取り、Unity から iOS に書き出して Xcode でビルドし、TestFlight まで届く。ビルド番号は TestFlight にある最新の番号に 1 を足すので、手で数える必要はない。バックエンドはイメージを GHCR に置き、自宅側のホストが systemd timer で自分から取りに行く。自宅の LAN を外から開けず、公開リポジトリに自宅用のランナーも置かないためである。バックエンドの秘密は age 鍵と sops で復号する。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  PUSH["main に push"]:::stock
  subgraph gha["GitHub Actions"]
    PREP["macOS ランナー<br/>ビルド番号を TestFlight の最新＋1 に<br/>fastlane match（readonly）"]:::config
    MAC["Unity 6.3 有効化 → iOS 書き出し<br/>→ ライセンス返却"]:::config
    SIGN["Xcode ビルド → TestFlight<br/>Apple の処理は待たずに終える"]:::config
    CONF["Linux ランナー<br/>処理が済み、内部テスターに<br/>配られたことを確かめる"]:::config
    IMG["Linux ランナー<br/>バックエンドのイメージ → GHCR"]:::config
    WF["workflow 2 本<br/>ios-testflight.yml（アプリ）<br/>Unity のシリアルはログから伏せる"]:::custom
  end
  TF["TestFlight → iPhone"]:::stock
  subgraph home["自宅のバックエンド用ホスト"]
    PULL["systemd timer（2 分ごと）<br/>main の backend/ を git で取得<br/>→ docker compose pull ＆ up"]:::custom
    KEY["age 鍵 ＋ sops で秘密を復号"]:::config
  end
  PUSH --> WF
  WF --> PREP --> MAC --> SIGN --> TF
  SIGN -.-> CONF
  WF --> IMG -.->|"2 分ごとに取りに行く"| PULL
  KEY --> PULL
```

### バックエンドが自宅のホストに届くまで

backend/ か workflow を変えて main に push すると、[backend-image.yml](../.github/workflows/backend-image.yml) がイメージを作り、`latest` とコミットの SHA の 2 つのタグで GHCR に置く。パッケージは公開で、イメージに秘密は入れない。自宅のバックエンド用ホストは 2 分ごとに main の backend/ だけを git で取り直し、compose の定義とイメージの両方に追従する。2026-12-13 に測ったところ、push から自宅のホストで新しいイメージが動き出すまで約 2 分（CI が約 35 秒、残りは timer の待ち）だった。動いているイメージのコミットは `/health` の `revision` で見分けられる。

```mermaid
sequenceDiagram
  autonumber
  participant D as 開発者
  participant G as GitHub（main）
  participant A as GitHub Actions
  participant R as GHCR（公開）
  participant H as 自宅のバックエンド用ホスト
  D->>G: backend/ を変えて push
  G->>A: backend-image.yml を起動
  A->>R: イメージを push（latest と SHA）
  loop 2 分ごと（systemd timer）
    H->>G: main の backend/ を git fetch（認証なし）
    H->>H: sops と age 鍵で秘密を /run に復号
    H->>R: docker compose pull（認証なし）
    H->>H: docker compose up -d
  end
```

ホストは Proxmox 上の LXC（Debian 13、nesting 有効、2 コア、2GB）で、[deploy/host/create.sh](../deploy/host/create.sh) を開発機から実行すると作れる。名前は avahi で LAN 内に `<ホスト名>.local` として広告するので、iPhone の Safari から `http://<ホスト名>.local:8000/health` で開ける。ホストに置く物は次のとおり。

| 置き場所 | 中身 | 権限 |
|---|---|---|
| /etc/srdcompanion/age-keys.txt | 開発機の age 鍵の写し | root だけが読める |
| /etc/srdcompanion/secrets.enc.env | sops で暗号化した秘密（git 管理外のファイルの写し） | root だけが読める |
| /run/srdcompanion/secrets.env | 上の復号結果。メモリ上にだけ置き、compose の env_file で渡す | root だけが読める |
| /usr/local/lib/srdcompanion/ | 取得と起動のスクリプト、systemd の unit と timer | 作ったときの写し。変えたら create.sh を再実行する |
| /var/lib/srdcompanion/repo | main の backend/ だけを取った浅いクローン | timer が毎回 main に合わせる |

秘密の暗号文を更新したときは、create.sh を再実行すれば写し直される（既にある VMID なら作成を飛ばす）。

## 決めたこと（2026-12-13）

| 論点 | 決定 | 理由 |
|---|---|---|
| Claude への経路 | 中継を自前で書く。サブスクの OAuth トークンのまま使う。 | wrapper は返答が全文そろうまで何も返さず、音声会話では無言の間ができる。中継を自前で書けば、トークン単位で流せる。サブスクのトークンを自作の仕組みから使う点は、規約の文面と境界上にあることを承知のうえで選んだ。 |
| VRM の版 | VRM 0.x のまま。VRMA は使わない。 | ChatdollKit が 0.x 専用だから。VRMA_01〜07 は VRoid の見せるためのポーズ集で、会話には向かない。身振りは AnimeGirlIdleAnimations などの Humanoid アニメで賄う。 |
| バックエンドに届く範囲 | MVP は自宅の LAN 内だけ。 | 外からの入口を作らずに済む。外からつなぐのは後で足す。 |
| 品質保証 | 自動化しない。単体テストも E2E も書かない。 | MVP の各段で TestFlight に配り、実機で触って確かめる。自動化するのはデプロイだけ。 |

## 実機で最初に確かめること

次の 3 点は、ドキュメントからは判断できない。ここで外れると構成が変わるので、[ロードマップ](roadmap.md)のそれが出る段で確かめる。

| 確かめること | 外れた場合 | いつ |
|---|---|---|
| Unity が鳴らした音を、iOS のエコー除去が打ち消せるか（自分の声で割り込みが誤発火しないか） | 返答の音声も Swift 側の AVAudioEngine で鳴らし、口パク用の音量だけを Unity に返す（2〜5 日の追加） | 段 4 |
| SRD プラグインが、起動後に ELF-MN1 を抜き差ししても復帰できるか | iOS の外部アクセサリ通知を監視し、自前で接続し直す（1 日程度） | 段 3 |
| GitHub の macOS ランナーのディスクに、Unity の iOS 書き出しが収まるか | 不要な事前インストールを削除してから書き出す | 段 0。2026-12-13 に確かめ、収まった。macos-26 ランナーは開始時に 96GB 空いていて、Unity と iOS モジュールを入れても 85GB 残る。 |

## MVP の進め方

各段で TestFlight に配って、オーナーが実機で触って確かめてから次へ進む。段ごとに作るもの、確かめること、うまくいかなかったときの手は [roadmap.md](roadmap.md) にある。

```mermaid
flowchart LR
  classDef step fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  S0["段 0　配る道<br/>空のアプリが TestFlight に届き<br/>バックエンドが自宅で動く"]:::step
  S1["段 1　IMERIS が立つ<br/>端末画面でまばたき・待機・視線"]:::step
  S2["段 2　話して返事が来る<br/>Nagi の声で答え、口が合う"]:::step
  S3["段 3　ELF-MN1 に立体表示<br/>つないだら自動で切り替わる"]:::step
  S4["段 4　表情・身振り・割り込み<br/>タグで表情、話しかけて止まる"]:::step
  S5["段 5　仕上げ<br/>会話の引き継ぎ・VRM の切り替え"]:::step
  S0 --> S1 --> S2 --> S3 --> S4 --> S5
```
