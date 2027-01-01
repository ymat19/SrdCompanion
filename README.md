# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けの AI コンパニオンである。VRM アバターを表示し、音声で会話できる。アプリは iPhone と iPad で動作する。ELF-MN1 に接続する本番の端末は iPad で、iPhone はこれまでの動作確認に使っている。

## 構成

アプリは、ChatdollKit をベースにした Unity 製の iOS アプリである。バックエンドは、AIAvatarKit の HTTP サーバーと、自前で実装した Claude への中継サーバーで構成し、自宅の LAN 内で Docker Compose を使って動かす。

自前のコードは、アプリ、バックエンド、ビルドとデプロイのそれぞれにある。

- アプリ（app/）: SpeechAnalyzer を ChatdollKit に接続する Swift プラグイン、返答の声を参照信号にしたエコーキャンセル（SpeexDSP。Item 36）、ELF-MN1 と端末の画面の切り替え、View Space にアバターを収める計算、部屋、UI、アバターの身振りとアクティビティ、服装
- バックエンド（backend/）: AIAvatarKit を起動する server.py、Aniwaffle に感情タグを渡す音声合成の設定、Claude への中継（relay）
- ビルドとデプロイ（.github/、deploy/host/、tools/outfit/）: CI で Unity を動かして TestFlight にアップロードするスクリプト、バックエンドのホストを main に追従させるスクリプト、服を足した VRM の変換

CI とデプロイのスクリプトを自前で実装した理由と実測値は、[docs/delivery.md](docs/delivery.md) に書いている。

各文書の内容は次のとおりである。

| 文書 | 書いてあること |
|---|---|
| [docs/architecture.md](docs/architecture.md) | アプリとバックエンドのそれぞれで、既存の製品と自前の実装が受け持つ範囲。1 回の会話の流れ。決定事項とその理由。実機で最初に確認すること |
| [docs/roadmap.md](docs/roadmap.md) | 進め方の原則、フェーズの順序、進捗（進捗を書く表は、この文書の 1 つだけである） |
| [docs/delivery.md](docs/delivery.md) | アプリを TestFlight に、バックエンドを自宅のホストにデプロイする経路。シークレットの保管場所（1Password）。高速化の施策と実測値 |
| [docs/wake-word.md](docs/wake-word.md) | ウェイクワードのモードの動作、検出エンジンを選んだ理由、モデルの学習と測定 |
| [docs/backend.md](docs/backend.md) | バックエンド（api と relay）の実装、実測値、ローカルでの確認方法 |
| [docs/development.md](docs/development.md) | ローカルマシンでの手順（シークレットの取得方法、Unity でコンパイルだけを確認する方法、デプロイのトリガー） |

| ディレクトリ | 置いているもの |
|---|---|
| [app/](app/) | Unity 6000.3.30f1 のプロジェクト（Built-in RP、iOS のみ、iOS 26.0 以上）。シーンは、CI の Unity がビルドのたびに生成し、コミットしない |
| [backend/](backend/) | バックエンドの compose、api、relay、キャラクター定義 |
| [tools/outfit/](tools/outfit/) | VRM に服を足す変換用の Unity プロジェクト（Item 60）。素材はリポジトリの外の作業用ディレクトリにコピーして使う |
| [tools/modeling/](tools/modeling/) | 部屋の家具と小物を Blender で作る Python スクリプトと、Blender 公式の MCP サーバーを起動するスクリプト。出力は app/Assets/SrdCompanion/Room/Props/ に置く |
| [deploy/host/](deploy/host/) | 自宅のバックエンド用ホストを作成するスクリプトと、ホストの中で main に追従するスクリプト |
| [.github/](.github/) | デプロイのワークフローと、その処理を実装したスクリプト |
| [secrets.op.env](secrets.op.env) | シークレットの参照（1Password の op:// だけで、値は書かない） |

ライブラリは、パッケージマネージャー（UPM、pip など）でインストールする。[app/Assets/ChatdollKit/](app/Assets/ChatdollKit/) だけは例外で、ソースをコピーして置いている。uezo/ChatdollKit が unitypackage でしか提供されておらず、UPM でインストールできないためである（コピーした範囲と除外したものは VENDOR.md に記載している）。

## 仕様

### 音声・会話

音声には Aniwaffle の Nagi を使う。音声認識は iOS 端末上の SpeechAnalyzer で行い、確定した文だけをバックエンドへ送る。LLM には、サブスクリプション（OAuth トークン）の Claude を使う。AIAvatarKit からは、自前の中継サーバーを介して、OpenAI 互換 API として呼び出す。会話履歴はバックエンドが保持し、再接続しても引き継ぐ。

マイクは常に有効にしておく。利用者は、いつも聞き取るモード（既定）と、ウェイクワードを言ったら聞き取るモードを切り替えられる。ウェイクワードは、端末上の専用の検出エンジン（LiveKit WakeWord）で検出する（[docs/wake-word.md](docs/wake-word.md)）。利用者が話しかけると、返答の再生と生成を停止して割り込める。返答は文ごとに受信し、文ごとに音声を合成して順に再生するため、全文がそろう前に話し始める。利用者の発話と返答は、吹き出しに表示する。

### 表示

ELF-MN1 が接続されていれば ELF-MN1 に立体表示し、接続されていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現

VRM モデル（VRM 0.x）は利用者が用意し、リポジトリには含めない。VRM は、ビルド時に素材リポジトリからインポートする。2〜3 体を、ビルド時に切り替えられる。VRMA は使わない。

表情と身振りは、LLM が返答に付けるタグ（`[face:Joy]` など）で指定し、ボーンを直接は制御しない。ただし、Web で調べるときの身振り（research）は、LLM が前置きにタグを付けなかったときも、バックエンドが付ける。アバターごとに設定ファイルを用意し、そのモデルに固有の表情を使う。口の動きは、再生する音声に同期させる。待機中は、呼吸、まばたき、視線の動きを続ける。

### 開発・デプロイ

シークレットは 1Password に保管し、リポジトリには参照だけを書く。ネットワーク構成も、リポジトリには書かない。VRM、Sony 製の Unity プラグイン、試聴用の音声、VAD のモデル（silero-vad v6.2.1）、ウェイクワードのモデル、署名用の証明書は、非公開の素材リポジトリ（SrdCompanion-assets）に置き、ビルド時にだけインポートする。アプリは、main へのプッシュをきっかけに、TestFlight へデプロイされる（app/ か、ios-testflight が使うファイルを変更したプッシュだけ）。main にマージする前のブランチは、手動でワークフローをトリガーしてデプロイできる。バックエンドも、main へのプッシュをきっかけに、自宅のホストへデプロイされる（[docs/delivery.md](docs/delivery.md)）。MVP では、バックエンドを自宅の LAN 内からだけ利用する。利用者が自分のキーと VRM を用意すれば使える状態を目指す（ベストエフォート）。

## 開発方針

MVP は、互いに無関係なコアを同じ回に含めない単位で TestFlight にデプロイし、オーナーが実機で確認してから、次の機能を追加する。品質保証は自動化せず、単体テストも E2E テストも書かない。自動化するのはデプロイだけである。外観も実装も、既製品の採用を最優先する。既存のフレームワーク、ライブラリ、またはプラットフォームの提供元（Apple、Unity など）が用意している方法があれば、提供されているコンポーネントと既定の設定のまま使い、無いときに限り自前で実装する（ルールの全文は [AGENTS.md](AGENTS.md) にある）。
