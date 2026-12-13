# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。アプリは iPhone / iPad で動かす。

## アーキテクチャ

アプリは ChatdollKit を土台にした Unity 製の iOS アプリで、バックエンドは AIAvatarKit の HTTP サーバーを自宅の LAN 内に Docker Compose で立てる。自前で書くのは部品どうしのつなぎ込みと、Claude への中継だけにする。中継は Agent SDK を常駐させ、OpenAI 互換の口でトークン単位に返答を流す。部品ごとの詳細、1 回の会話の流れ、デプロイの流れ、決めたことの理由は [docs/architecture.md](docs/architecture.md) にまとめている。

```mermaid
flowchart TB
    classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
    classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
    classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
    subgraph home["自宅の LAN"]
        ELF["ELF-MN1<br/>裸眼3D表示・視線センサー"]:::stock
        subgraph app["iPhone アプリ（Unity 6.3・Built-in RP）"]
            CDK["ChatdollKit v0.8.16<br/>会話制御・割り込み・吹き出し"]:::config
            VRM["UniVRM 0.x ＋ uLipSync<br/>VRM描画・リップシンク"]:::stock
            SRD["Sony SRD プラグイン"]:::stock
            GLUE["端末上の音声認識のつなぎ込み<br/>ELF-MN1 と端末画面の自動切り替え<br/>ビルド時の VRM 取り込み"]:::custom
        end
        subgraph be["バックエンド（Docker Compose）"]
            AAK["AIAvatarKit AIAvatarHttpServer<br/>会話API・会話履歴・音声合成の呼び出し"]:::config
            CONF["起動スクリプト・キャラクター定義"]:::custom
            RELAY["Claude 中継<br/>Agent SDK 常駐・OpenAI 互換・トークン単位で流す"]:::custom
        end
        ELF --- app
        app <-->|"HTTP<br/>会話 / 音声合成"| be
    end
    subgraph ext["外部サービス"]
        CLAUDE["Claude（サブスクの OAuth トークン）"]:::stock
        TTS["Aniwaffle TTS"]:::stock
    end
    RELAY --- CLAUDE
    AAK ---|"設定で接続"| TTS
```

灰＝既製品をそのまま使う、緑＝既製品を設定だけで使う、青＝自前で書く。既製品は改変せずに使う。

## 仕様

### 音声・会話

声は Aniwaffle の Nagi を使う。音声認識は iOS 端末上の SpeechAnalyzer で行い、確定した文だけをバックエンドへ送る。LLM はサブスク（OAuth トークン）の Claude で、AIAvatarKit からは自前の中継を通して OpenAI 互換 API として呼ぶ。会話履歴はバックエンドが持ち、再接続しても引き継ぐ。

マイクは常に開いたままにして、利用者が話しかけると返答の再生と生成を止めて割り込める。返答は文ごとに届き、文ごとに音声を合成して順に再生するので、全文がそろう前に話し始める。利用者の発話と返答は吹き出しに表示する。

### 表示

ELF-MN1 がつながっていれば ELF-MN1 に立体表示し、つながっていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現

VRM モデル（VRM 0.x）は利用者が用意し、リポジトリには含めない。VRM はビルド時に素材リポジトリから取り込み、2〜3 体をビルド時に切り替えられる。VRMA は使わない。

表情と身振りは、LLM が返答に付けるタグ（`[face:Joy]` など）で指定し、骨格を直接は制御しない。アバターごとに設定を持ち、そのモデルが持つ独自の表情を使う。口の動きは再生する音声に合わせ、待機中は呼吸・瞬き・視線の動きを続ける。

### 開発・配布

| 対象 | 置き場所・扱い |
|---|---|
| 秘密情報・ネットワーク構成 | リポジトリ外。秘密の名前と置き場所は git 管理外のローカル文書で管理する。 |
| VRM・Sony 製 Unity プラグイン・署名 | リポジトリ外の素材リポジトリ（SrdCompanion-assets）。 |
| キャラクター定義 | このリポジトリ。 |
| アプリ | 配りたいときに GitHub Actions を手で起動すると、Linux ランナーで書き出し、macOS ランナーで fastlane match の署名を当ててビルドし、TestFlight で配布する。 |
| バックエンド | backend/ の Docker Compose で動かす。main への push で GitHub Actions の Linux ランナーがイメージを作って GHCR（公開）に置き、自宅のバックエンド用ホストが 2 分ごとに自分から取りに行く。MVP では自宅の LAN 内からだけ使う。 |

自分のキーと VRM を用意すれば使える形を目指す（ベストエフォート）。

## 開発方針

MVP を段階に分けて作り、各段で TestFlight に配って実機で触って確かめてから次へ進む。品質保証は自動化せず、単体テストも E2E も書かない。自動化するのはデプロイだけである。段ごとに作るものと確かめることは [docs/roadmap.md](docs/roadmap.md) にある。

## リポジトリの中身

| 場所 | 中身 |
|---|---|
| [app/](app/) | Unity 6000.3.30f1 のプロジェクト（Built-in RP、iOS のみ、bundle id com.ymat19.srdcompanion、iOS 26.0 以上）。段 1 では、起動すると IMERIS が端末画面に立ち、待機アニメで呼吸し、まばたきし、カメラを見る。画面の下に版・ビルド番号・アバター名・コミットを小さく出す。 |
| [app/Assets/Scripts/AvatarStage.cs](app/Assets/Scripts/AvatarStage.cs) | StreamingAssets の VRM を実行時に読み込み、待機アニメ・まばたき・視線・カメラの構図を付ける。 |
| [app/Assets/Resources/Avatars/](app/Assets/Resources/Avatars/) | アバターごとの設定（VRM のファイル名.json）。VRM は改変せずに使うので、見せ方の違いはここに書く。今は描画しないノードの一覧で、IMERIS ではツノと羽だけでできたメッシュ（Imeris_demon）を隠す。 |
| [app/Assets/ChatdollKit/](app/Assets/ChatdollKit/) | ChatdollKit v0.8.16 のソースの写し（Apache-2.0）。中身と外した物は VENDOR.md にある。ライブラリはパッケージ管理（UPM など）で入れるのが決まりで、ChatdollKit は本家が unitypackage でしか配っていないため、これだけを唯一の例外として写している。 |
| [app/Assets/Editor/BuildIOS.cs](app/Assets/Editor/BuildIOS.cs) | CI が呼ぶ書き出しスクリプト。Player Settings、待機アニメの AnimatorController、VRM のシェーダーはここで毎回当てる。 |
| [app/fastlane/](app/fastlane/) | 署名だけを受け持つ。match で証明書とプロファイルを鍵束に入れ、書き出した Xcode プロジェクトの Unity-iPhone にプロファイルを当てる。 |
| [.github/scripts/ios/](.github/scripts/ios/) | アプリの配布の処理。workflow は各ステップでここのスクリプトを 1 行で呼ぶ。素材リポジトリから写す物は assets.txt に書く。 |
| [secrets.op.env](secrets.op.env) | 秘密の参照（1Password の保管庫 SrdCompanion の op:// だけで、値は書かない）。CI と開発機の両方がこれを読む。 |
| [.github/scripts/op-load.py](.github/scripts/op-load.py) | CI のジョブが、secrets.op.env から要る秘密だけを 1Password で読む。 |
| [.github/workflows/ios-testflight.yml](.github/workflows/ios-testflight.yml) | 手で起動すると TestFlight まで届ける。取り込む VRM の名前を avatar で選べる（切り替えの本実装は段 5）。 |
| [.github/workflows/backend-image.yml](.github/workflows/backend-image.yml)、[.github/workflows/backend-secrets.yml](.github/workflows/backend-secrets.yml) | バックエンドのイメージと、自宅のホストに配る秘密の暗号文を作る。 |
| [deploy/host/](deploy/host/) | 自宅のバックエンド用ホストを作るスクリプトと、ホストの中で 2 分ごとに main に追従するスクリプト。 |
| [docs/](docs/) | 構成とロードマップ。 |

## アプリの配り方

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` で起動すると、3 つのジョブが同時に始まり、6〜7 分前後で内部テスターが TestFlight から入れられる状態になる。流れの図と、各手で縮めた時間は [docs/architecture.md](docs/architecture.md#アプリが-testflight-に届くまで) にある。

| ジョブ | ランナー | すること | 1Password から読む秘密 |
|---|---|---|---|
| export | Linux | 素材リポジトリから VRM（既定は IMERIS、手動実行の avatar で選べる）と待機アニメを写し、TestFlight にある最新のビルド番号に 1 を足し、Unity 入りのイメージ（unityci/editor）で有効化して iOS の Xcode プロジェクトへ書き出し、ライセンスを返却する（失敗しても必ず返す）。Library は暗号化して actions/cache に置き、Xcode プロジェクトも暗号化して ship に渡す（ライセンス素材が入り、公開リポジトリの成果物やキャッシュは外から読めるため。受け渡しの成果物は受け取ったらすぐ消す）。Unity の出力はすべてフィルタに通し、シリアルとその一部を伏せる。アプリに埋めるバックエンドの場所と Bearer も Unity に渡す | ASC_*、ASSETS_REPO_SSH_KEY、CI_ARTIFACT_KEY、UNITY_*、BACKEND_URL、APP_TOKEN |
| ship | macOS | export と並行して match（readonly）で署名の素材を鍵束に入れ、Xcode プロジェクトが上がりしだい ipa を作り（IL2CPP の C++ は ccache で前の run の結果を再利用する）、App Store Connect API の build uploads で直送する。Apple の処理は待たない。署名の有効期限をジョブのサマリに出す | ASC_*、ASSETS_REPO_SSH_KEY、MATCH_PASSWORD、CI_ARTIFACT_KEY |
| confirm | Linux | Apple の処理が済み、内部グループ「Internal」のテスターに配られたことを確かめ、ジョブのサマリに出す | ASC_* |

app/ のシーンは CI の Unity がビルドのたびに組み立て（app/Assets/SrdCompanion/Editor/SceneBuilder.cs）、コミットしない。C# を変えたら、CI を回す前に開発機の Unity 6000.7.0f1 で app/ の**コピー**を開き、コンパイルだけを確かめる。エディタを直に起動すると、NixOS ではライセンスのクライアントが libicu を見つけられずに落ちるので、Unity Hub の FHS 環境の中で動かす：`rsync -a --exclude Library --exclude fastlane app/ <作業用>/app/ && nice -n 19 taskset -c 0-3 "$(sed -n 's/.*"\(\/nix\/store\/[^"]*unityhub-fhs-env\)".*/\1/p' "$(readlink -f "$(command -v unityhub)")")" ~/Unity/Hub/Editor/6000.7.0f1/Editor/Unity -batchmode -nographics -quit -projectPath <作業用>/app -logFile <作業用>/compile.log` を実行し、ログの `error CS` を見る。ライセンスは手元の既存のもので通る。6000.7 では UniTask と UniGLTF のエディタ用コード（TreeView）が廃止扱いでエラーになるが、これは版の差で、CI の 6000.3.30f1 では出ない。それ以外の `error CS` がなく、Library/ScriptAssemblies の Assembly-CSharp.dll と Assembly-CSharp-Editor.dll ができていれば、型名や参照の誤りはない。iOS に限る `#if UNITY_IOS` の中（Xcode の後処理）は、手元に iOS モジュールがないので CI でしか確かめられない。版が違うので、コピーの ProjectSettings の差分は repo に戻さない。

## 秘密

秘密の正は 1Password の保管庫 SrdCompanion で、[secrets.op.env](secrets.op.env) に参照だけを書いている。workflow が GitHub の secret として参照するのは、1Password のサービスアカウントのトークン OP_SERVICE_ACCOUNT_TOKEN だけである。開発機では、サービスアカウントのトークンを環境変数に入れて `op run --env-file=secrets.op.env -- <コマンド>` と使う。秘密を足すときは、1Password に項目を作り、secrets.op.env に 1 行足して、使うジョブの op-load.py に名前を渡す。サービスアカウントには 1 日の読み書きの上限があるので、各ジョブは op を 1 回だけ起動して読む（理由は [docs/architecture.md](docs/architecture.md#秘密の置き場所と配り方)）。

## バックエンドの配備

[backend/](backend/) を変えて main に push すると、[.github/workflows/backend-image.yml](.github/workflows/backend-image.yml) がイメージを ghcr.io/ymat19/srdcompanion-backend に置き、約 2 分で自宅のバックエンド用ホストに反映される。ホストは、イメージが出来るまで新しい compose に切り替えない。ホストは Proxmox 上の LXC で、[deploy/host/create.sh](deploy/host/create.sh) を開発機から `create.sh <Proxmox の ssh 先> <VMID> <ホスト名>` と実行すると作れる。最後に表示されるホストの公開鍵を deploy/host/age-recipient.txt に入れて main に push すると、[backend-secrets.yml](.github/workflows/backend-secrets.yml) がその鍵あてに 1Password の秘密を暗号化して置き、ホストが 2 分ごとに取ってメモリ上に復号する。開発機から秘密を写すことはしない。仕組みの図とホストに置く物の表は [docs/architecture.md](docs/architecture.md#バックエンドが自宅のホストに届くまで) にある。
