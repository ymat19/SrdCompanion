# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。アプリは iPhone / iPad で動かす。

## アーキテクチャ

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph local["ローカル"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー"]:::existing
        subgraph app["アプリ（iOS / Unity）"]
            CDK["ChatdollKit（既製品）<br/>会話の流れ・マイク・音声再生・吹き出し"]:::existing
            VRM["UniVRM / uLipSync（既製品）<br/>VRM描画・リップシンク"]:::existing
            SRD["Sony SRD プラグイン（既製品）"]:::existing
            GLUE["新規実装<br/>端末上の音声認識のつなぎ込み<br/>アバターごとの設定<br/>ELF-MN1 と端末画面の自動切り替え"]:::new
        end
        subgraph be["バックエンド（Docker Compose）"]
            AAK["AIAvatarKit（既製品）<br/>会話API・会話履歴・TTSの呼び出し"]:::existing
            GW["claude-code-openai-wrapper（既製品）<br/>OpenAI互換API"]:::existing
            CONF["新規実装<br/>キャラクター定義・設定"]:::new
        end
        ELF --- app
        app <-->|"HTTP<br/>会話 / 音声合成"| be
    end
    subgraph ext["外部サービス"]
        CLAUDE["Claude（Proプラン）"]:::existing
        TTS["Aniwaffle TTS"]:::existing
    end
    GW --- CLAUDE
    AAK --- TTS
```

青＝新規実装、灰＝既製品・既存サービス。既製品は改変せずに使い、新規実装はそのつなぎ込みと設定だけにする。

## 仕様

### 音声・会話
- 声は Aniwaffle（Nagi）。
- 音声認識は iOS 端末上（SpeechAnalyzer）で行う。
- LLM は Claude（MAX プラン）。バックエンドから OpenAI 互換 API 経由で使う。
- 会話履歴はバックエンドが持ち、再接続時に引き継ぐ。
- 入力は常時聞き取り。利用者が話しかけると発話に割り込める。
- 利用者の発話と返答は吹き出しに表示する。

### 表示
- ELF-MN1 がつながっていれば ELF-MN1 に立体表示する。つながっていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現
- VRMモデルは利用者が用意する。リポジトリには含めない。
- VRM はビルド時に取り込む。2〜3 体をビルド時に切り替えられる。
- アバターごとの設定を持ち、そのモデルが持つ独自の表情を使う。
- 表情・身振りは、LLM が返答に付けるタグで指定する。骨格の直接制御はしない。
- 口の動きは再生する音声に合わせる。
- 待機動作（呼吸・瞬き・視線）を行う。

### 開発・配布
- 秘密情報・ネットワーク構成・VRM・Sony製Unityプラグインはリポジトリ外に置く。秘密の名前と置き場所は git 管理外のローカル文書で管理する。
- キャラクター定義はリポジトリに置く。バックエンドは Docker Compose で起動できる形にする。
- アプリは TestFlight で配布する。
- 自分のキーとVRMを用意すれば使える形を目指す（ベストエフォート）。

