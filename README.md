# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。

## アーキテクチャ

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph local["ローカル"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー"]:::existing
        APP["Unityアプリ（新規実装）<br/>VRM描画・音声再生・リップシンク<br/>状態→表情/モーション・マイク入力"]:::new
        RELAY["中継サーバー（新規実装）<br/>Node.js / Docker<br/>Aniwaffle SDKで音声を受けて中継<br/>APIキー・制御権限を保持"]:::new
        ELF --- APP
        APP <-->|"WebSocket<br/>音声 / 状態"| RELAY
    end
    subgraph aw["Aniwaffle（既存サービス）"]
        HARNESS["Agentハーネス<br/>キャラクター・長期記憶・状態遷移<br/>Web検索"]:::existing
        ASR["ASR"]:::existing
        LLM["LLM（BYOK可）"]:::existing
        TTS["TTS: Waffle Flash"]:::existing
        LK["LiveKit<br/>Aniwaffleが音声配信に使う<br/>WebRTC基盤"]:::existing
        HARNESS --- ASR
        HARNESS --- LLM
        HARNESS --- TTS
        HARNESS --- LK
    end
    RELAY <-->|"WebRTC（音声）+ 制御API"| LK
```

青＝新規実装、灰＝既製品・既存サービス。新規実装はUnityアプリと中継サーバーの2つだけ。

## 仕様

### 音声・会話
- 声はAniwaffle（Waffle Flash）。
- AniwaffleのAgentハーネスを使う（記憶・状態遷移・Web検索込み）。
- LLMは選択可能、BYOK可。ASRはAniwaffle側の提供を使う。

### 接続方式
- AniwaffleにUnity用公式SDKはないため、公式のヘッドレスクライアント／application sessionを中継サーバーで受け、UnityとはWebSocketで音声・状態をやり取りする。
- 中継サーバーはローカルネットワーク内に置く想定。公開エンドポイントを持たないため、認証の仕組みは持たない。

### アバター・表現
- VRMモデルは利用者が用意する。リポジトリには含めない。
- 表情・モーションの語彙（感情、身振り、強さ等のパラメータ）はこちらで定義し、speech_stateで発話と並行して受け取る。
- LLMは定義した語彙の組み合わせとタイミングをその場で決める。骨格の直接制御はしない。
- 待機動作（呼吸・瞬き・視線）はアルゴリズム生成。

### 開発・配布
- 秘密情報・ネットワーク構成・VRMはリポジトリ外に置く。
- キャラクター定義はリポジトリに置き、ID・リージョン等は環境変数化する。中継サーバーはDocker Composeで起動できる形にする。
- 自分のキーとVRMを用意すれば使える形を目指す（ベストエフォート）。

## 制約
- Aniwaffleは招待制。
- iOS実機配布にはApple Developer登録が必要。
