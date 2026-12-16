# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けの AI コンパニオンである。VRM アバターを表示し、音声で会話できる。アプリは iPhone と iPad で動作する。ELF-MN1 に接続する本番の端末は iPad で、iPhone はこれまでの動作確認に使っている。

## 構成

アプリは、ChatdollKit をベースにした Unity 製の iOS アプリである。バックエンドは、AIAvatarKit の HTTP サーバーと、自前で実装した Claude への中継サーバーで構成し、自宅の LAN 内で Docker Compose を使って動かす。

自前で実装する範囲は、次の表に限る。

| 自前で実装するもの | 内容 |
|---|---|
| マイクの接続（SrdMicrophone） | Swift プラグイン（SrdMicrophone.swift）が AVAudioEngine でマイクの音声を録り、16000Hz、1ch に変換する。C# の SrdMicrophone が、ChatdollKit の IMicrophoneProvider として、その音声を MicrophoneManager に渡す。MicrophoneManager の音声は、ChatdollKit の AIAvatarKitStreamSpeechListener がバックエンドの /ws/stt に送る（Item 47） |
| 聞き取りの接続（ListenerSession） | ChatdollKit の AIAvatarKitStreamSpeechListener は、/ws/stt の WebSocket が切れても、接続し直さない。ListenerSession が、Listener の接続の状態を毎フレーム読み、切れていれば、ResetSession と StartListening を呼び出す。返答、ミュート、試し聞きの開始でも ResetSession を呼び出し、サーバーに録音の途中のセッションを残さない（Item 47） |
| 表示先の切り替え | ELF-MN1 と端末の画面とで、表示先を切り替える |
| View Space に収める計算 | アバター全体が ELF-MN1 の View Space に収まるように、大きさと位置を計算する |
| 部屋の壁と床 | View Space の箱の面に配置する。部屋の面、マテリアル、スポットライト、ライトの設定値は、Unity の Prefab（Room.prefab）で定義する。コードは、ELF-MN1 を接続するたびに面を箱に合わせる数十行だけを RoomFaces に書く |
| 実行時に VRM を読み込む処理 | UniVRM の VrmUtility で VRM を読み込み、ChatdollKit の ModelController に渡す数行 |
| UI（CompanionScreen） | Unity 公式の App UI のコンポーネントに、ChatdollKit と音声認識の状態を渡す。レイアウトは通話アプリ製品の画面を、色はパステル調のアバターアプリの画面を、それぞれリファレンスにする。ELF-MN1 を接続している間は、ChatGPT の音声会話画面（ダーク）をリファレンスにする。下の帯は表示しない |
| ビルド時の VRM のインポート | ビルド時に VRM をインポートする |
| AvatarGestures | 返答のタグ `[anim:名前]` で再生する身振りを、ChatdollKit の ModelController に登録する。あわせて、Final IK の LookAtIK のウェイトを制御する処理と、会話の終了時に待機アニメーションへ戻す処理を接続する |
| SentryFilter | Sentry の Unity SDK の SetBeforeSend を使い、「止める」による意図したキャンセルのエラーだけを Sentry に送らない |
| ReportingSpeechSynthesizer | ChatdollKit は、返答の [face:名前] から TTS の style を作る。この style を、AIAvatarKit の /synthesize の style_info として送る。選択した声の ID も、同じ style_info の voice に設定して送る。合わせて数行である（声の一覧は Voices.json に定義し、選択用の一覧と試聴は CompanionScreen に実装する） |
| 感情タグを付ける音声合成クラス | AIAvatarKit の style_mapper で選んだ Aniwaffle の感情タグで、合成する文を囲む |
| 声を選ぶ処理 | AIAvatarKit の SpeechSynthesizerRouter に、要求の style_info にある声の ID から声を選ばせる数行（オーナーの求めの「声の選択」のために追加した） |
| AvatarProfile | アバターごとの設定（IMERIS.json）に書いた、モデルの作者による表情と、マテリアルの Render Mode を、読み込み時に UniVRM と MToon の関数で適用する（MToon を参照するため、Runtime を SrdCompanion.asmdef に含める） |
| ConversationContextStore | バックエンドが返す会話の context_id を Unity の PlayerPrefs に保存し、次回の起動後、最初の要求に、ChatdollKit の CustomParameters で付与する |
| api の server.py | バックエンドの api |
| ReazonSpeech を呼ぶ音声認識クラス | AIAvatarKit の SpeechRecognizer を継承し、sherpa-onnx の ReazonSpeech（日本語）で認識する十数行。AIAvatarKit の認識のクラスは、どれもクラウドの API を呼ぶためである。api の /ws/stt（AIAvatarKit の StreamSpeechRecognitionServer）が、マイクの音声の認識に使う。アプリは、まだ /ws/stt を使っていない（[docs/backend.md](docs/backend.md)） |
| ReceivedAudioMeter | AIAvatarKit の AudioFilter を継承し、/ws/stt の接続ごとに、受信した音声の秒を数える数行。音声は変えない。AIAvatarKit の検出器と AGCFilter の診断は、受信した音声の量を返さないためである。実機の音声を VAD が検出したかを、ログで判定するのに使う（[docs/backend.md](docs/backend.md) の「/ws/stt」） |
| relay | Claude への中継 |

各文書の内容は次のとおりである。

| 文書 | 書いてあること |
|---|---|
| [docs/architecture.md](docs/architecture.md) | アプリとバックエンドのそれぞれで、既存の製品と自前の実装が受け持つ範囲。1 回の会話の流れ。決定事項とその理由。実機で最初に確認すること |
| [docs/roadmap.md](docs/roadmap.md) | 進め方の原則、フェーズの順序、進捗（進捗を書く表は、この文書の 1 つだけである） |
| [docs/delivery.md](docs/delivery.md) | アプリを TestFlight に、バックエンドを自宅のホストにデプロイする経路。シークレットの保管場所（1Password）。高速化の施策と実測値 |
| [docs/backend.md](docs/backend.md) | バックエンド（api と relay）の実装、実測値、ローカルでの確認方法 |
| [docs/development.md](docs/development.md) | ローカルマシンでの手順（シークレットの取得方法、Unity でコンパイルだけを確認する方法、デプロイのトリガー） |

| ディレクトリ | 置いているもの |
|---|---|
| [app/](app/) | Unity 6000.3.30f1 のプロジェクト（Built-in RP、iOS のみ、iOS 26.0 以上）。シーンは、CI の Unity がビルドのたびに生成し、コミットしない |
| [backend/](backend/) | バックエンドの compose、api、relay、キャラクター定義 |
| [deploy/host/](deploy/host/) | 自宅のバックエンド用ホストを作成するスクリプトと、ホストの中で main に追従するスクリプト |
| [.github/](.github/) | デプロイのワークフローと、その処理を実装したスクリプト |
| [secrets.op.env](secrets.op.env) | シークレットの参照（1Password の op:// だけで、値は書かない） |

ライブラリは、パッケージマネージャー（UPM、pip など）でインストールする。[app/Assets/ChatdollKit/](app/Assets/ChatdollKit/) だけは例外で、ソースをコピーして置いている。uezo/ChatdollKit が unitypackage でしか提供されておらず、UPM でインストールできないためである（コピーした範囲と除外したものは VENDOR.md に記載している）。

## 仕様

### 音声・会話

音声には Aniwaffle の Nagi を使う。話し終えたかの判断と音声認識は、バックエンドの AIAvatarKit（/ws/stt）で行う。アプリは、マイクの音声を、自宅の LAN にあるバックエンドに送り続ける（返答の間、ミュートの間、試し聞きの間は送らない）。1 回の発話は 20 秒までで、20 秒を超えると、最後に声がとぎれた位置までの文で確定し、残りは破棄する。LLM には、サブスクリプション（OAuth トークン）の Claude を使う。AIAvatarKit からは、自前の中継サーバーを介して、OpenAI 互換 API として呼び出す。会話履歴はバックエンドが保持し、再接続しても引き継ぐ。

マイクは常に有効にしておく。利用者が話しかけると、返答の再生と生成を停止して割り込める。返答は文ごとに受信し、文ごとに音声を合成して順に再生するため、全文がそろう前に話し始める。利用者の発話と返答は、吹き出しに表示する。発話の途中経過は、声がとぎれた時点で更新する（話している間は更新しない）。

### 表示

ELF-MN1 が接続されていれば ELF-MN1 に立体表示し、接続されていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現

VRM モデル（VRM 0.x）は利用者が用意し、リポジトリには含めない。VRM は、ビルド時に素材リポジトリからインポートする。2〜3 体を、ビルド時に切り替えられる。VRMA は使わない。

表情と身振りは、LLM が返答に付けるタグ（`[face:Joy]` など）で指定し、ボーンを直接は制御しない。アバターごとに設定ファイルを用意し、そのモデルに固有の表情を使う。口の動きは、再生する音声に同期させる。待機中は、呼吸、まばたき、視線の動きを続ける。

### 開発・デプロイ

シークレットは 1Password に保管し、リポジトリには参照だけを書く。ネットワーク構成も、リポジトリには書かない。VRM、Sony 製の Unity プラグイン、試聴用の音声、署名用の証明書は、非公開の素材リポジトリ（SrdCompanion-assets）に置き、ビルド時にだけインポートする。アプリは、main へのプッシュをきっかけに、TestFlight へデプロイされる（app/ か、ios-testflight が使うファイルを変更したプッシュだけ）。main にマージする前のブランチは、手動でワークフローをトリガーしてデプロイできる。バックエンドも、main へのプッシュをきっかけに、自宅のホストへデプロイされる（[docs/delivery.md](docs/delivery.md)）。MVP では、バックエンドを自宅の LAN 内からだけ利用する。利用者が自分のキーと VRM を用意すれば使える状態を目指す（ベストエフォート）。

## 開発方針

MVP は、互いに無関係なコアを同じ回に含めない単位で TestFlight にデプロイし、オーナーが実機で確認してから、次の機能を追加する。品質保証は自動化せず、単体テストも E2E テストも書かない。自動化するのはデプロイだけである。外観も実装も自作しない。既存のフレームワーク、ライブラリ、またはプラットフォームの提供元（Apple、Unity など）が用意している方法を、提供されているコンポーネントと既定の設定のまま使う（ルールの全文は [AGENTS.md](AGENTS.md) にある）。
