# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。アプリは iPhone / iPad で動かす。ELF-MN1 につなぐ本番の端末は iPad で、iPhone はこれまでの確認に使っている。

## 構成

アプリは ChatdollKit を土台にした Unity 製の iOS アプリで、バックエンドは AIAvatarKit の HTTP サーバーと、自前で書いた Claude への中継を、自宅の LAN 内に Docker Compose で立てる。自前で書くのは、SpeechAnalyzer を ChatdollKit につなぐ Swift プラグイン、ELF-MN1 と端末画面の表示の切り替え、ELF-MN1 の View Space にアバター全体を収める大きさと位置の計算と、その箱の面に置く部屋の壁と床（部屋の面、マテリアル、スポット、光の値は Unity の Prefab の Room.prefab が持ち、つなぐたびに面を箱に合わせる数十行だけを RoomFaces に書く）、実行時に VRM を UniVRM の VrmUtility で読んで ChatdollKit の ModelController に渡す数行、Unity 公式の App UI のコンポーネントに ChatdollKit と音声認識の状態を渡す UI（CompanionScreen。レイアウトは通話のアプリの製品の画面、色はパステル調のアバターのアプリの画面がリファレンス。ELF-MN1 につないでいる間は ChatGPT の音声会話のダークの画面。下の帯は敷かない）、ビルド時の VRM のインポート、返答のタグ `[anim:名前]` で動く身振りを ChatdollKit の ModelController に登録し、Final IK の LookAtIK の重みと会話の終わりの待機への戻りをつなぐ AvatarGestures、Sentry の Unity SDK の SetBeforeSend で「止める」による意図したキャンセルのエラーだけを送らない SentryFilter、ChatdollKit が返答の [face:名前] から作る TTS の style を AIAvatarKit の /synthesize の style_info として送り、選んだ声の ID も同じ style_info の voice で送る数行（ReportingSpeechSynthesizer。声の一覧は Voices.json、選ぶ一覧と試し聞きは CompanionScreen）と、AIAvatarKit の style_mapper で選んだ Aniwaffle の感情タグで文を包む音声合成クラス、AIAvatarKit の SpeechSynthesizerRouter に、要求の style_info の声の ID から声を選ばせる数行（オーナーの求めの「声の選択」のために足した）、アバターごとの設定（IMERIS.json）の作者の表情とマテリアルの Render Mode を、読み込み時に UniVRM と MToon の関数で当てる AvatarProfile（MToon を参照するため、Runtime を SrdCompanion.asmdef に入れる）、バックエンドが返す会話の context_id を Unity の PlayerPrefs に残し、次の起動の最初の要求に ChatdollKit の CustomParameters で付ける ConversationContextStore、api の server.py と、Claude への中継の relay だけにする。どの文書に何が書いてあるかは次のとおり。

| 文書 | 書いてあること |
|---|---|
| [docs/architecture.md](docs/architecture.md) | アプリとバックエンドの、既製品と自前で書くものの分担、1 回の会話の流れ、決めたことと理由、実機で最初に確認すること |
| [docs/roadmap.md](docs/roadmap.md) | 進め方の原則、フェーズの並び、進み具合（ただ 1 つの表） |
| [docs/delivery.md](docs/delivery.md) | アプリを TestFlight に、バックエンドを自宅のホストにデプロイする経路。シークレットの置き場所（1Password）。速くした手の実測 |
| [docs/backend.md](docs/backend.md) | バックエンド（api と relay）の作り、実測、ローカルでの確認方法 |
| [docs/development.md](docs/development.md) | ローカルマシンでの手順（シークレットの読み方、Unity でコンパイルだけ確認する、デプロイのトリガー） |

| ディレクトリ | 中身 |
|---|---|
| [app/](app/) | Unity 6000.3.30f1 のプロジェクト（Built-in RP、iOS のみ、iOS 26.0 以上）。シーンは CI の Unity がビルドのたびに組み立て、コミットしない |
| [backend/](backend/) | バックエンドの compose、api、relay、キャラクター定義 |
| [deploy/host/](deploy/host/) | 自宅のバックエンド用ホストを作るスクリプトと、ホストの中で main に追従するスクリプト |
| [.github/](.github/) | デプロイの workflow と、その処理を置いたスクリプト |
| [secrets.op.env](secrets.op.env) | シークレットの参照（1Password の op:// だけで、値は書かない） |

ライブラリはパッケージ管理（UPM、pip など）でインストールする。[app/Assets/ChatdollKit/](app/Assets/ChatdollKit/) だけは、本家が unitypackage でしかデプロイしていないため、唯一の例外としてソースを写している（中身と外した物は VENDOR.md）。

## 仕様

### 音声・会話

声は Aniwaffle の Nagi を使う。音声認識は iOS 端末上の SpeechAnalyzer で行い、確定した文だけをバックエンドへ送る。LLM はサブスク（OAuth トークン）の Claude で、AIAvatarKit からは自前の中継を通して OpenAI 互換 API として呼ぶ。会話履歴はバックエンドが持ち、再接続しても引き継ぐ。

マイクは常に開いたままにして、利用者が話しかけると返答の再生と生成を止めて割り込める。返答は文ごとに受信し、文ごとに音声を合成して順に再生するので、全文がそろう前に話し始める。利用者の発話と返答は吹き出しに表示する。

### 表示

ELF-MN1 がつながっていれば ELF-MN1 に立体表示し、つながっていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現

VRM モデル（VRM 0.x）は利用者が用意し、リポジトリには含めない。VRM はビルド時に素材リポジトリからインポートし、2〜3 体をビルド時に切り替えられる。VRMA は使わない。

表情と身振りは、LLM が返答に付けるタグ（`[face:Joy]` など）で指定し、骨格を直接は制御しない。アバターごとに設定を持ち、そのモデルが持つ独自の表情を使う。口の動きは再生する音声に合わせ、待機中は呼吸・瞬き・視線の動きを続ける。

### 開発・デプロイ

シークレットは 1Password に置き、repo には参照だけを書く。ネットワーク構成も repo に書かない。VRM、Sony 製の Unity プラグイン、試し聞きの音声、署名の証明書は、非公開の素材リポジトリ（SrdCompanion-assets）に置き、ビルドのときだけインポートする。アプリはデプロイしたいときに手動でトリガーして TestFlight でデプロイし、バックエンドは main への push で自宅のホストにデプロイされる（[docs/delivery.md](docs/delivery.md)）。MVP では、バックエンドは自宅の LAN 内からだけ使う。自分のキーと VRM を用意すれば使える形を目指す（ベストエフォート）。

## 開発方針

MVP は、別件のコアを混ぜない単位で TestFlight でデプロイし、オーナーが実機で確認してから次を足す。品質保証は自動化せず、単体テストも E2E も書かない。自動化するのはデプロイだけである。見た目も仕組みも自作せず、既製のフレームワーク・ライブラリ・公式の手段を、出来合いのコンポーネントと既定の設定のまま使う（決まりの全体は [AGENTS.md](AGENTS.md)）。
