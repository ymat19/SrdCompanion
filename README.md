# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。

## 仕様

2026-12-11 合意事項のみを記載する。実装詳細は含まない。

## 目的

Sony ELF-MN1（裸眼3Dディスプレイ）にVRMアバターのAIコンパニオンを表示し、音声で会話できるようにする。

## アーキテクチャ

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph home["自宅"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー"]:::existing
        APP["Unityアプリ（新規実装）<br/>iPad (A16) 上で動作<br/>VRM描画・音声再生・リップシンク<br/>状態→表情/モーション・マイク入力"]:::new
        RELAY["中継BE（新規実装）<br/>自宅LXC / Node.js<br/>Aniwaffle SDKで音声を受けて中継<br/>APIキー・制御権限を保持"]:::new
        ELF --- APP
        APP <-->|"WebSocket（LAN内）<br/>音声 / 状態"| RELAY
    end
    subgraph aw["Aniwaffle（既存サービス・日本リージョン）"]
        HARNESS["Agentハーネス<br/>キャラクター・長期記憶・状態遷移<br/>Web検索"]:::existing
        ASR["ASR（文字起こし含む）"]:::existing
        LLM["LLM（BYOK可）"]:::existing
        TTS["TTS: Waffle Flash"]:::existing
        LK["LiveKit<br/>Aniwaffleが音声配信に使う<br/>WebRTC基盤"]:::existing
        HARNESS --- ASR
        HARNESS --- LLM
        HARNESS --- TTS
        HARNESS --- LK
    end
    RELAY <-->|"WebRTC（音声）+ 制御API"| LK
    subgraph dev["開発・配布（既存サービス）"]
        GH["GitHub（public）"]:::existing
        CI["GitHub Actions"]:::existing
        TF["TestFlight"]:::existing
        GH --> CI
        CI -->|"アプリ配布"| TF
        CI -->|"コンテナイメージ"| RELAY
    end
    TF -.-> APP
```

青＝新規実装、灰＝既製品・既存サービス。新規実装はUnityアプリと中継BEの2つだけ。

## 意思決定

### 音声・会話
- 声はAniwaffle（Waffle Flash、日本リージョン）。
- AniwaffleのAgentハーネスごと使う（記憶・状態遷移・ツール込み）。TTS単体利用はしない。
- LLMは選択可能、BYOK可。ASRはAniwaffle側の提供を使う。
- パイプラインはASR→LLM→TTS。初音声まで1〜2秒程度を許容する。

### 接続方式
- AniwaffleにUnity用公式SDKはない。SDK再実装はしない。
- 自宅LXCの中継BEがLiveKit部屋に参加し、UnityとはWebSocketで音声・状態をやり取りする。
- 中継は自宅LXC（オンプレ）に置く。クラウド案（OCI無料枠、Fargate従量）は検討の上、認証と運用の面倒さから不採用。WAN通過はどちらでも1回で、クラウドが速い理由もない。

### ツール
- MVPは追加実装なしで進める。調べ物はAniwaffleのWeb検索を使う。
- リマインダーは一旦没。コーディングや任意コマンド実行はしない。

### アバター・表現
- モデルは購入済みのイメリス同梱VRMを使う。VRMはリポジトリに入れない。
- 表情・モーションの語彙（感情、身振り、強さ等のパラメータ）はこちらで定義し、speech_stateで発話と並行して受け取る。
- LLMは定義した語彙の組み合わせとタイミングをその場で決める。骨格の直接制御はしない。
- 待機動作（呼吸・瞬き・視線）はアルゴリズム生成。

### 開発・配布
- 開発は全部クラウドで完結させる。ローカルでのアセット管理はしない。
- リポジトリはpublic。privateだとActionsの無料枠がすぐ枯れるため。
- 秘密情報・自宅ネットワーク構成・VRMはリポジトリ外に置く。
- iPadアプリはTestFlightで自動更新。中継BEはコンテナイメージをLXCがpullして自動更新、失敗時は直前に戻す。
- なるべく汎用に作る（ベストエフォート）。他人がフォークし、自分のキーとVRMを用意すれば使える形を目指す。キャラクター定義はリポジトリに置き、ID・リージョン等は環境変数化、中継はDocker Composeで起動できる形にする。

## 残る制約（設計では消せない）
- Aniwaffleは招待制。
- iOS実機配布にはApple Developer登録が必要（登録済み、年額¥12,800）。
- ELF-MN1のホスト供給は最大15Wで、描画中はiPadの電池が減る。充電ハブ（Buffalo BSHM2U105C1P、購入済み）で補う想定。

## 未検証ゲート
1. ELF公式サンプルがA16 iPadで描画できるか
2. URP + UniVRM（イメリスVRMのバージョン含む）+ ELF Pluginの共存
3. Aniwaffleの実測遅延
4. LXCからLiveKitへのWebRTC/UDPが通るか
5. Buffaloハブ経由で映像と視線センサーが同時動作するか
