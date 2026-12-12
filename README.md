# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。Unityアプリは iOS で動かす。

## アーキテクチャ

会話の実装は2つのモードを持ち、制御バックエンドの設定で切り替える。Unityアプリはどちらのモードでも同じものを使う。

- **local（現在）**：iOS端末上の音声認識（SpeechAnalyzer）、OpenAI互換のLLM、AniwaffleのTTSで会話する。AniwaffleのAgentsが使えるようになるまでの構成。
- **agents（移行後）**：AniwaffleのAgentハーネスで会話する。Narya側でAgentsが有効になった後に移る。

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph local["ローカル"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー<br/>スピーカー・マイク"]:::existing
        APP["Unityアプリ（新規実装・iOS）<br/>VRM描画・リップシンク<br/>状態管理・Cue再生<br/>音声経路: local=端末上の音声認識と再生<br/>agents=LiveKit"]:::new
        BE["制御バックエンド（新規実装）<br/>Node.js / Docker<br/>セッション発行<br/>ConversationBackend（local / agents）<br/>APIキーを保持"]:::new
        GW["llm-gateway（新規実装・Docker）<br/>OpenAI互換API<br/>Hermes claude-subscription-directsdk で<br/>リクエストごとに claude -p を起動"]:::new
        ELF --- APP
        APP <-->|"WebSocket<br/>セッション情報 / Cue<br/>local: 認識テキスト / TTS音声"| BE
        BE --- GW
    end
    subgraph ext["外部サービス"]
        CLAUDE["Claude（Proプラン）"]:::existing
        TTS["Aniwaffle TTS: Waffle Flash"]:::existing
    end
    subgraph aw["Aniwaffle Agents（移行後）"]
        AGENT["Agent設定（新規定義）<br/>キャラクター・状態の語彙"]:::new
        HARNESS["Agentハーネス<br/>長期記憶・状態遷移・Web検索"]:::existing
        LK2["Aniwaffle の LiveKit"]:::existing
        AGENT --- HARNESS
        HARNESS --- LK2
    end
    GW --- CLAUDE
    BE --- TTS
    APP <-.->|"WebRTC（音声）agents"| LK2
    BE <-.->|"制御（データのみ）+ API"| LK2
```

青＝新規、灰＝既製品・既存サービス。実線が local、点線が agents の接続。新規に作るのはUnityアプリ、制御バックエンド、語彙とキャラクターの定義。

## 仕様

### 音声・会話
- 声はAniwaffle（Waffle Flash）。
- local：音声認識はiOS端末上の SpeechAnalyzer（SpeechTranscriber、`ja_JP`。SpeechTranscriber に対応しない端末では DictationTranscriber）で行い、確定したテキストを制御バックエンドに送る。制御バックエンドがLLMとTTSをつなぐ。LLMはOpenAI互換APIで接続先を選べる（既定は llm-gateway 経由で Claude Code を使う。llm-gateway は Hermes の claude-subscription-directsdk に準拠し、リクエストごとに `claude -p` を新しく起動する）。TTSはAniwaffleの `/v1/tts/stream` を使い、文ごとに読み上げを始める。
- agents：AniwaffleのAgentハーネスを使う（記憶・状態遷移・Web検索込み）。ASRもAniwaffle側の提供を使う。
- 長期記憶とWeb検索は agents でのみ使える。local では会話履歴だけを制御バックエンドが持ち、再接続時に引き継ぐ。agents へ移るときもその履歴を渡す。
- 入力は常時聞き取り。利用者が話しかけると発話に割り込める。
- 初音声まで1〜2秒程度を目標とする。
- リマインダー、コーディング、任意コマンド実行はしない。

### 接続方式
- Unityアプリの音声経路は差し替え口（`IVoiceTransport`）の裏に置き、制御バックエンドがセッション開始時に返す `transport` で選ぶ。
  - local：iOSネイティブプラグイン（Swift）が、マイク入力と TTS 音声の再生を同じ AVAudioEngine で受け持つ。認識済みテキストと発話の区切りを WebSocket で送り、TTS 音声を WebSocket で受け取る。
  - agents：Unityアプリが LiveKit Unity SDK で Aniwaffle の LiveKit に参加して音声を送受信する。音声は制御バックエンドを通らない。制御バックエンドは `@aniwaffle/server` の制御接続（データ専用）を受け持つ。AniwaffleにUnity用公式SDKはないため、クライアント側のやり取りはUnityで実装する。非公開の取り決めに依存するので、Aniwaffle SDKのバージョンは固定する。
- 会話の実装は制御バックエンド内の差し替え口（`ConversationBackend`）の裏に置き、環境変数 `CONVERSATION_BACKEND`（`local` / `aniwaffle-agents`）で選ぶ。
- UnityとバックエンドはWebSocketでつなぐ。流すのはセッション情報、表情・身振りの指示（Cue）、返答の開始・終了。local ではこれに認識済みテキストと TTS 音声が加わる。共通部分のメッセージの形はモードによらず同じ。
- ELF-MN1はスピーカーとマイクが同じ筐体にあり、エコーキャンセルなしではアバターが自分の声で割り込まれる。local では AVAudioEngine の voice processing を有効にし、TTS 音声を同じエンジンで鳴らす。agents では LiveKit の Unity Audio を使い、`AudioProcessingOptions` でエコーキャンセル（AEC3）をかける。Platform audio は iOS での既知の不具合（破棄で Unity の音が止まる、Unity 6 でバックグラウンド移行時に壊れる）があるため使わない。

### セッション
- Unityアプリの要求でバックエンドがセッションを開始し、音声用の接続情報だけをUnityに返す。APIキーと制御権限はバックエンドから出さない。
- アプリがバックグラウンドに移ったらセッションを終了する。無音では終了しない（常に聞き取る）。切れた接続はサーバーの WebSocket ping/pong で見つけて閉じる。
- 切断したら同じセッションは再利用せず、間隔を空けて新しいセッションを開始する。それまでの会話履歴を引き継ぐ。
- 長期記憶のため、利用者ごとに固定のUUID（`endUserId`）を使う。

### バックエンドの保護
- バックエンドとllm-gatewayはローカルネットワーク内に置き、公開エンドポイントを持たない。llm-gatewayはComposeの内部ネットワークだけに開く。
- APIキーを持ち、接続されると課金が発生するため、共有トークンによる認証を必須にする。

### アバター・表現
- アバターはイメリス（STUDIO JINGO、VN3 ライセンス、再配布不可）を前提に、そのモデル独自の表情・漫符・しっぽまで使う。他に 2〜3 体まではビルド時に切り替えられる作りにする（アバターごとの設定ファイル、[unity/README.md](unity/README.md)）。設定の無い意図は VRM 標準の表情で出す。
- VRM はビルド時に UniVRM のエディタ用インポーターで取り込み、アプリに普通のアセットとして入れる。実行時に VRM を読み込んだり取得したりしない。VRM はリポジトリに含めず、CI が非公開リポジトリから取る。
- 身振り用のアニメーション（VRM Animation、VRoid の VRMA_MotionPack）も同じくビルド時に UniVRM のインポーターで取り込む。バックエンドは素材を配信しない。
- 表情・身振りの語彙（感情、声の調子、音、身振り）はこちらで定義する。定義はリポジトリのファイルを正とする。感情・声の調子・音の名前はWaffleのタグ（`<happy>`、`<whispering>`、`[laughing]` 等）と揃える。
- 表情・身振りはどちらのモードでも Cue（発話開始からの相対時刻、種類、名前、長さ、強さ）としてUnityに届く。Unityは相手の音声が鳴り始めた時刻を起点に再生する。
  - local：LLMにWaffleタグを付けて話させる。タグは声の演技にも効く。バックエンドがタグの位置と発話時間の推定（TTSは再生位置を返さないため）から Cue を作る。身振りは文ごとの規則で選ぶ。
  - agents：`speech_state` で返答ごとに1件届く状態を Cue に変換する。状態にはタイミングを発話開始からの相対時刻として含める。語彙の定義をAniwaffleのAgent設定に反映して公開する。ツール定義は併用できない。現在の入力に対応しない古い `speech_state` は捨てる。
- LLMは定義した語彙の組み合わせとタイミングをその場で決める。骨格の直接制御はしない。
- 待機・聞き取り・思考・発話の状態はUnityアプリが持つ。
- 現在の返答に属さない Cue は捨てる。利用者が話し始めたら未再生の Cue を取り消す。
- 待機動作（呼吸・瞬き・視線）はアルゴリズム生成。
- ELF-MN1 がつながっていないときは、端末の画面に通常の描画でアバターを表示して使える。ELF-MN1 の接続と切断を検知して、立体表示と通常の描画を自動で切り替える。

### 開発・配布
- 秘密情報・ネットワーク構成・VRM・アニメーション・Sony製Unityプラグイン（`Assets/SRDisplayUnityPlugin`）はリポジトリ外に置く。プラグインは各自で導入する。
- キャラクター定義と語彙の定義はリポジトリに置き、ID・リージョン・`endUserId`・共有トークン・モード等は環境変数化する。バックエンドとllm-gatewayはDocker Composeで起動できる形にする。
- iOS の CI は、Unity の書き出し（Xcode プロジェクト）を入力のハッシュを鍵にして、age で暗号化した Actions キャッシュに置く。入力が前回と同じなら、Unity を起動せずに再利用する。鍵に入る入力は ios.yml の export-key ジョブに書いてある。ios.yml 自体は鍵に入らない。そのため、unity-builder に渡す内容（buildMethod や引数）や、書き出しの後処理の意味を ios.yml で変えるときは、同じ変更の中で `EXPORT_CACHE_VERSION` を上げる。上げないと、古い書き出しが使われ続ける。ビルド番号は書き出しには入れず、署名の直前に Info.plist に入れる。
- Unityの描画はURPを使う。iOSビルドでは外部アクセサリとのバックグラウンド通信（External accessory communication）を有効にし、マイク・音声認識・ローカルネットワークの利用目的を記載する。

## 制約
- Aniwaffleは招待制。agents モードはNaryaによるAgentsの有効化が必要。
- local モードは iOS 26 以上が必要。音声認識は `SpeechTranscriber.isAvailable` が false の端末では DictationTranscriber を使う。LLMには Claude Code の OAuth トークン（Proプラン）か、OpenAI互換APIのキーが必要。
- iOS実機配布にはApple Developer登録が必要。

## クレジット
- アバター（配布ビルド）「イメリス」 ©ジンゴ。アプリのクレジットにはビルドしたアバターの表記が出る。
- キャラクターアニメーション: ピクシブ株式会社 VRoidプロジェクト（VRMA_MotionPack）
- Final IK（RootMotion）、Anime Girl Idle Animations（Clean Curve Studio）は Unity Asset Store の素材。いずれもリポジトリには含めない。
