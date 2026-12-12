# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けAIコンパニオン。VRMアバターを表示し、音声で会話できる。Unityアプリは iOS で動かす。

## アーキテクチャ

会話の実装は2つのモードを持つ。いまは local だけを実装していて、agents は Aniwaffle の Agents が使えるようになってから移る。

- **local（現在）**：iOS端末上の音声認識（SpeechAnalyzer）、OpenAI互換のLLM、AniwaffleのTTSで会話する。AniwaffleのAgentsが使えるようになるまでの構成。
- **agents（移行後）**：AniwaffleのAgentハーネスで会話する。Narya側でAgentsが有効になった後に移る。

```mermaid
flowchart TB
    classDef existing fill:#e8e8e8,stroke:#888,color:#333
    classDef new fill:#cfe8ff,stroke:#2277cc,color:#123
    subgraph local["ローカル"]
        ELF["ELF-MN1（既製品）<br/>裸眼3D表示・視線センサー<br/>スピーカー・マイク"]:::existing
        APP["Unityアプリ（新規実装・iOS）<br/>ChatdollKit が土台<br/>VRM描画・リップシンク（uLipSync）<br/>表情・身振りのタグの再生<br/>音声経路: local=端末上の音声認識と再生<br/>agents=LiveKit"]:::new
        BE["会話バックエンド（AIAvatarKit・Docker）<br/>会話履歴・人格<br/>APIキーを保持"]:::new
        GW["llm-gateway（claude-code-openai-wrapper・Docker）<br/>OpenAI互換API<br/>Claude Agent SDK"]:::new
        ELF --- APP
        APP <-->|"HTTP<br/>/chat: 認識テキスト → 返答（SSE）<br/>/synthesize: 1文 → 音声（WAV）"| BE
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

青＝新規、灰＝既製品・既存サービス。実線が local、点線が agents の接続。新規に作るのはUnityアプリ、会話バックエンド、語彙とキャラクターの定義。

## 仕様

### 音声・会話
- 声はAniwaffle（Waffle Flash）。
- local：音声認識はiOS端末上の SpeechAnalyzer（SpeechTranscriber、`ja_JP`。SpeechTranscriber に対応しない端末では DictationTranscriber）で行い、確定したテキストを会話バックエンド（[AIAvatarKit](https://github.com/uezo/aiavatarkit)）の `/chat` に送り、返答を文ごとに受け取る。アプリは文ごとに `/synthesize` を呼び、バックエンドが Aniwaffle の `POST /v1/tts` で合成した音声を再生する。LLMは OpenAI 互換APIで、既定は llm-gateway（[claude-code-openai-wrapper](https://github.com/RichardAtCT/claude-code-openai-wrapper)）経由の Claude（Pro プラン）。人格は `backend/system_prompt.md`。
- agents：AniwaffleのAgentハーネスを使う（記憶・状態遷移・Web検索込み）。ASRもAniwaffle側の提供を使う。
- 長期記憶とWeb検索は agents でのみ使える。local では会話履歴だけを会話バックエンド（AIAvatarKit）が持ち、アプリを再起動しても引き継ぐ。agents へ移るときもその履歴を渡す。
- 入力は常時聞き取り。利用者が話しかけると発話に割り込める。
- 初音声まで1〜2秒程度を目標とする。
- リマインダー、コーディング、任意コマンド実行はしない。

### 接続方式
- Unityアプリは ChatdollKit の会話の流れをそのまま使い、差し込み口（LLM サービス、音声合成、音声認識）だけを家のバックエンドとApple の音声認識に向ける（[unity/README.md](unity/README.md)）。
  - local：マイクは ChatdollKit の `IOSMicrophoneProvider`（端末のエコー除去付き）、文字起こしは Swift のプラグイン（SpeechAnalyzer）。返事は ChatdollKit が文ごとに音声にして鳴らす。
  - agents：Unityアプリが LiveKit Unity SDK で Aniwaffle の LiveKit に参加して音声を送受信する。音声はバックエンドを通らない。バックエンドは `@aniwaffle/server` の制御接続（データ専用）を受け持つ。AniwaffleにUnity用公式SDKはないため、クライアント側のやり取りはUnityで実装する。非公開の取り決めに依存するので、Aniwaffle SDKのバージョンは固定する。
- いまの会話バックエンド（AIAvatarKit）は local だけを実装している。agents の接続は移行するときに足す。
- アプリは ChatdollKit の会話の流れ（`AIAvatar`、`DialogProcessor`、`LLMContentProcessor`）で返事を文ごとに受け取って鳴らす。表情・身振りは別のメッセージではなく、返事の文の中のタグ（`[face:名前]`、`[anim:名前]`、`[outfit:id]`）で届き、ChatdollKit がその文の声と一緒に出す。
- ELF-MN1はスピーカーとマイクが同じ筐体にあり、エコーキャンセルなしではアバターが自分の声で割り込まれる。local では ChatdollKit の `IOSMicrophoneProvider` の端末のエコー除去（voice processing）を使う。agents では LiveKit の Unity Audio を使い、`AudioProcessingOptions` でエコーキャンセル（AEC3）をかける。Platform audio は iOS での既知の不具合（破棄で Unity の音が止まる、Unity 6 でバックグラウンド移行時に壊れる）があるため使わない。

### 会話の続き
- local：アプリは発話ごとにバックエンドへ HTTP で要求する（`/chat`、`/synthesize`、返事を遮ったときの `/interrupted`）。張り続ける接続やセッションの発行は無い。APIキーはバックエンドだけが持ち、アプリはアプリ専用トークンを Bearer で送る。
- 会話の続きは AIAvatarKit の `context_id` で決まる。アプリは返事で受け取った `context_id` を端末に保存し（`CompanionAIAvatarKitService`）、時間で切らず、アプリを再起動しても使い続ける。バックエンドも履歴を時間で切らない（SQLite、直近 100 件）。
- 利用者ごとに固定のUUID（`endUserId`。初回に作って端末に保存）を `user_id` として送る。
- agents（移行後）：Unityアプリの要求でバックエンドがセッションを開始し、音声用の接続情報だけをUnityに返す。APIキーと制御権限はバックエンドから出さない。

### バックエンドの保護
- バックエンドとllm-gatewayはローカルネットワーク内に置き、公開エンドポイントを持たない。llm-gatewayはComposeの内部ネットワークだけに開く。
- APIキーを持ち、接続されると課金が発生するため、共有トークンによる認証を必須にする。

### アバター・表現
- アバターはイメリス（STUDIO JINGO、VN3 ライセンス、再配布不可）を前提に、そのモデル独自の表情・漫符・しっぽまで使う。他に 2〜3 体まではビルド時に切り替えられる作りにする（アバターごとの設定ファイル、[unity/README.md](unity/README.md)）。設定の無い意図は VRM 標準の表情で出す。
- VRM はビルド時に UniVRM のエディタ用インポーターで取り込み、アプリに普通のアセットとして入れる。実行時に VRM を読み込んだり取得したりしない。VRM はリポジトリに含めず、CI が非公開リポジトリから取る。
- 身振り用のアニメーション（Anime Girl Idle Animations、Unity Asset Store の unitypackage）も、CI がビルド時に非公開リポジトリから展開する（`ci/import-motion-assets.sh`）。バックエンドは素材を配信しない。
- 表情は VRM 1.0 の表情（アバター設定で足したイメリスの表情を含む）、身振りは Anime Girl Idle Animations の 53 本。使える名前はアプリが `system_prompt_params`（`faces`、`animations`、`outfits`）でバックエンドに渡す。
- 表情・身振りは返事の中のタグで届く。
  - local：LLM に `[face:名前]` `[anim:名前]` を付けて話させる。ChatdollKit が返事を文に分け、タグの位置で表情と身振りを切り替え、その文の声と一緒に出す（発話時間の推定はしない）。声の演技には Waffle のタグ（`<whispering>`、`[laughing]` 等）をそのまま使う。
  - agents：`speech_state` で返答ごとに1件届く状態を、local と同じタグ（`[face:名前]`、`[anim:名前]`）に変換して ChatdollKit に渡す。語彙の定義をAniwaffleのAgent設定に反映して公開する。ツール定義は併用できない。現在の入力に対応しない古い `speech_state` は捨てる。
- LLMは定義した語彙の組み合わせとタイミングをその場で決める。骨格の直接制御はしない。
- 待機・聞き取り・思考・発話の状態は ChatdollKit（`AIAvatar`、`DialogProcessor`）が持つ。利用者が話し始めたら返事を止める。
- 待機動作: 体は Anime Girl Idle Animations の落ち着いた 4 本を ChatdollKit の `AGIA.controller` で流す。瞬きは ChatdollKit の差し込み口に足した `Vrm10Blink`、視線は頭と体を Final IK の `LookAtIK`、目を VRM 1.0 の LookAt で相手へ向ける。
- ELF-MN1 がつながっていないときは、端末の画面に通常の描画でアバターを表示して使える。ELF-MN1 の接続と切断を検知して、立体表示と通常の描画を自動で切り替える。

### 開発・配布
- 秘密情報・ネットワーク構成・VRM・アニメーション・Sony製Unityプラグイン（`Assets/SRDisplayUnityPlugin`）はリポジトリ外に置く。プラグインは各自で導入する。
- キャラクター定義（`backend/system_prompt.md`）はリポジトリに置き、ID・リージョン・`endUserId`・共有トークン・モード等は環境変数化する。バックエンドとllm-gatewayはDocker Composeで起動できる形にする。
- iOS の CI は、Unity の書き出し（Xcode プロジェクト）を、入力のハッシュを鍵にした Actions キャッシュに age で暗号化して置き、入力が同じなら Unity を起動せずに使い回す。鍵に入る入力は ios.yml の export-key ジョブに書いてある。書き出しの中身を決める手順は `.github/actions/unity-export` に置き、鍵に含める。ビルド番号は書き出しに入れず、署名の直前に Info.plist に入れる。
- Unityの描画はURPを使う。iOSビルドでは外部アクセサリとのバックグラウンド通信（External accessory communication）を有効にし、マイク・音声認識・ローカルネットワークの利用目的を記載する。

## 制約
- Aniwaffleは招待制。agents モードはNaryaによるAgentsの有効化が必要。
- local モードは iOS 26 以上が必要。音声認識は `SpeechTranscriber.isAvailable` が false の端末では DictationTranscriber を使う。LLMには Claude Code の OAuth トークン（Proプラン）か、OpenAI互換APIのキーが必要。
- iOS実機配布にはApple Developer登録が必要。

## クレジット
- アバター（配布ビルド）「イメリス」 ©ジンゴ。アプリのクレジットにはビルドしたアバターの表記が出る。
- Anime Girl Idle Animations（Clean Curve Studio）は Unity Asset Store の素材。リポジトリには含めない。
- 会話の土台: ChatdollKit（uezo、Apache-2.0）。口の動き: uLipSync（MIT）。
