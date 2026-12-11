# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。Unityアプリは iOS で動かす。

## アーキテクチャ

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph local["ローカル"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー<br/>スピーカー・マイク"]:::existing
        APP["Unityアプリ（新規実装・iOS）<br/>VRM描画・リップシンク<br/>状態→表情/モーション<br/>LiveKitに参加して音声を送受信"]:::new
        BE["制御バックエンド（新規実装）<br/>Node.js / Docker<br/>セッション発行・制御・speech_state転送<br/>VRM配信<br/>APIキー・制御権限を保持"]:::new
        ELF --- APP
        APP <-->|"WebSocket<br/>セッション情報 / 状態"| BE
    end
    subgraph aw["Aniwaffle（既存サービス）"]
        AGENT["Agent設定（新規定義）<br/>キャラクター・状態の語彙"]:::new
        HARNESS["Agentハーネス<br/>長期記憶・状態遷移<br/>Web検索"]:::existing
        ASR["ASR"]:::existing
        LLM["LLM（BYOK可）"]:::existing
        TTS["TTS: Waffle Flash"]:::existing
        LK["LiveKit<br/>Aniwaffleが音声配信に使う<br/>WebRTC基盤"]:::existing
        AGENT --- HARNESS
        HARNESS --- ASR
        HARNESS --- LLM
        HARNESS --- TTS
        HARNESS --- LK
    end
    APP <-->|"WebRTC（音声）"| LK
    BE <-->|"制御（データのみ）+ API"| LK
```

青＝新規、灰＝既製品・既存サービス。新規に作るのはUnityアプリ、制御バックエンド、Agent設定の3つ。

## 仕様

### 音声・会話
- 声はAniwaffle（Waffle Flash）。
- AniwaffleのAgentハーネスを使う（記憶・状態遷移・Web検索込み）。
- LLMは選択可能、BYOK可。ASRはAniwaffle側の提供を使う。
- 入力は常時聞き取り（`automatic`）。利用者が話しかけると発話に割り込める。
- 初音声まで1〜2秒程度を目標とする。
- リマインダー、コーディング、任意コマンド実行はしない。

### 接続方式
- Aniwaffleのapplication sessionを使う。音声と制御は別の接続に分かれる。
  - 音声：UnityアプリがLiveKit Unity SDKで直接LiveKitに参加する。音声は制御バックエンドを通らない。
  - 制御：制御バックエンドが `@aniwaffle/server` で受け持つ。この接続はデータ専用で、音声は流れない。
- UnityとバックエンドはWebSocketでつなぐ。流すのはセッション情報と状態だけ。
- AniwaffleにUnity用公式SDKはないため、クライアント側のやり取りはUnityで実装する。非公開の取り決めに依存するので、Aniwaffle SDKのバージョンは固定する。
- 音声の入出力はLiveKitのPlatform audio（エコーキャンセル付き）を使う。ELF-MN1はスピーカーとマイクが同じ筐体にあり、エコーキャンセルなしではアバターが自分の声で割り込まれる。

### セッション
- Unityアプリの要求でバックエンドがセッションを開始し、音声用の接続情報だけをUnityに返す。APIキーと制御権限はバックエンドから出さない。
- アプリがバックグラウンドに移るか、無音が続いたらセッションを終了する。
- 切断したら同じセッションは再利用せず、間隔を空けて新しいセッションを開始する。それまでの会話履歴を引き継ぐ。
- 長期記憶のため、利用者ごとに固定のUUID（`endUserId`）を使う。

### バックエンドの保護
- バックエンドはローカルネットワーク内に置き、公開エンドポイントを持たない。
- APIキーを持ち、接続されると課金が発生するため、共有トークンによる認証を必須にする。

### アバター・表現
- VRMモデルは利用者が用意する。リポジトリには含めない。
- VRMはバックエンドが配信し、Unityアプリが起動時に読み込む。モデルごとにアプリをビルドし直さない。
- 表情・モーションの語彙（感情、身振り、強さ等のパラメータ）はこちらで定義する。定義はリポジトリのファイルを正とし、AniwaffleのAgent設定に反映して公開する。
- LLMは定義した語彙の組み合わせとタイミングをその場で決める。骨格の直接制御はしない。
- 状態は `speech_state` で返答ごとに1件届く。ツール定義は併用できない。
- `speech_state` は音声の再生位置と同期しない。タイミングは発話開始からの相対時刻として状態に含め、Unityが発話開始を起点に再生する。
- 待機・聞き取り・思考・発話の状態はUnityアプリが持つ。バックエンドは状態を持たず転送だけを行う。
- 現在の入力に対応しない古い `speech_state` は捨てる。
- 待機動作（呼吸・瞬き・視線）はアルゴリズム生成。

### 開発・配布
- 秘密情報・ネットワーク構成・VRM・Sony製Unityプラグイン（`Assets/SRDisplayUnityPlugin`）はリポジトリ外に置く。プラグインは各自で導入する。
- キャラクター定義と語彙の定義はリポジトリに置き、ID・リージョン・`endUserId`・共有トークン等は環境変数化する。バックエンドはDocker Composeで起動できる形にする。
- Unityの描画はURPを使う。iOSビルドでは外部アクセサリとのバックグラウンド通信（External accessory communication）を有効にする。
- 自分のキーとVRMを用意すれば使える形を目指す（ベストエフォート）。

## 制約
- Aniwaffleは招待制。
- iOS実機配布にはApple Developer登録が必要。
