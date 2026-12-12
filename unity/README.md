# Unity アプリ（iOS）

URP、UniVRM（VRM 1.0、v0.131.5）、Sony Spatial Reality Display プラグイン 3.0.0、Swift の音声プラグイン（SpeechAnalyzer）。Unity 6000.7.0f1。

- Sony プラグインは再配布できないのでリポジトリに入れない。CI が非公開リポジトリから `ci/import_unitypackage.py` で `Assets/SRDisplayUnityPlugin` に展開する（Samples は除く）。
- プロジェクト設定、URP アセット、シーン（`Assets/Scenes/Main.unity`）は `Assets/Editor/BuildIOS.cs` が作る。Bundle ID は `com.ymat19.srdcompanion`、iOS 26 以上。
- 接続先（バックエンドの URL の候補と共有トークン）は CI がビルドに入れる（`Resources/SrdcDefaults.json`、リポジトリには入れない）。利用者は何も設定しない。
- 画面の表示は UI Toolkit（`Assets/Scripts/UI/CompanionHud.cs`、見た目は `Assets/UI` の UXML・USS・テーマ。Panel Settings アセットとシーンの `UIDocument` は `BuildIOS` が作る）。キャラを全面に出し、上に会話の状態、下に字幕だけを出す。操作するものはクレジットの ⓘ だけ。日本語フォントは BIZ UDPGothic（SIL OFL 1.1、`Assets/UI/BIZUDPGothic-OFL.txt`）。
- ビルドと配布は `.github/workflows/ios.yml`。Linux で game-ci/unity-builder が Xcode プロジェクトを書き出してアイコン（`ci/ios/`）を差し込み、macOS は fastlane match の配布用証明書とプロファイルで手動署名して、`xcodebuild -exportArchive`（destination=upload）で TestFlight に上げる。main への push のときだけ上げる。
- 検証は e2e ジョブ: 同じプロジェクトから別ジョブ（`unity-sim`、`BuildIOS.BuildSimulator`。e2e 用のフックはスクリプト定義 `SRDC_E2E` のこのビルドだけ）で書き出したシミュレータ版を、macOS の iOS シミュレータで起動する。マイクと音声認識の許可を AppleSimulatorUtils で与え、本物のバックエンド（上流の LLM と TTS だけ `ci/e2e/fake-upstreams.mjs`）と会話させる。シミュレータに声は入れられないので、話しかける言葉だけ文字で送る。アバターが画面に描かれ、返事の音声が届いて鳴り、口が動き、音声経路のエラー・サーバーの error・切断が1件も無いことを確かめる（`ci/e2e/`）。TestFlight への配信は e2e を待たない。main で e2e が落ちたら Issue を開く。取り下げるかどうかは失敗の中身を見て判断し、自動では取り下げない。
- ELF-MN1 がつながっていなければ端末の画面に普通のカメラで描き、つなぐと自動で立体表示に切り替わる（外すと画面表示に戻る）。Sony プラグインの設定は「ELF-MN1 がなくても終了しない」にしてある。
- 音声と接続は `Assets/Voice`（asmdef `SrdCompanion.Voice`）。`VoiceSession` がバックエンドとの WebSocket、Swift プラグイン（`Assets/Plugins/iOS/SrdcVoice.swift`: SpeechAnalyzer で認識、voice processing 付きの AVAudioEngine で TTS を再生）を受け持つ。アバター側は `VoiceSession` のイベント（`Ready`、`StateChanged`、`ReplyStarted`、`CuesReceived`、`SpeechStarted`、`SpeechEnded`、`AudioReceived`、`ReplyEnded`、`Transcript`）と `LipSyncLevel` を読む。Cue の `atMs` は `SpeechStarted` からの相対時刻。利用者が話し始めると再生中の返答を止め、その返答の残りの音声と Cue は捨てる。
- アバターはイメリス（配布ビルド）を前提に、そのモデル独自の表現を使う。2〜3 体をビルド時に切り替えられる: アバターごとに `Avatars/<id>/profile.json` を置き、CI（`.github/workflows/ios.yml` の `AVATAR`、Actions variables で差し替え、既定 `imeris`）がその `vrm`（非公開の素材リポジトリ内のパス）を `Assets/Avatar/avatar.vrm` に、profile を `Assets/Avatar/avatar.json` に置く（VRM はリポジトリに入れない）。
- `BuildIOS` が VRM を UniVRM のエディタ用インポーター（URP、VRM 0.x は 1.0 へ移行）で取り込み、profile を入れた Prefab Variant（`Assets/Avatar/avatar.prefab`）を作って、シーンの `CompanionApp.avatarPrefab` に設定する。元の VRM には手を加えない。アプリは起動時にそれを置くだけで、実行時に VRM を読み込まない。`CompanionApp.AvatarLoaded` で置いたことを知らせる。
- profile（形は `Assets/Editor/AvatarProfile.cs`。読み込みは Newtonsoft.Json で、知らない項目、VRM に無い名前、語彙（`agent/vocabulary.yaml`、CI が `Assets/Avatar/vocabulary.json` にする）に無い意図やしっぽの名前はビルドを止める）:
  - `removeObjects`、`removeSpringBoneJointPrefixes`: 外す部品と揺れもの。`staticShapes`: 見た目の固定値。`credit`: クレジット（空なら VRM のメタから）。
  - `expressions`: モデルのブレンドシェイプから作る表情。取り込んだ VRM10Object の複製に VRM 1.0 の表情として足す（name が `surprised` などの標準名なら差し替え、それ以外はカスタム表情）。まばたき・口・視線の override も VRM の仕組みどおり。
  - `intents`: 意図（`emotion.<名前>`、`sound.<名前>`、`gesture.<名前>`、`state.thinking` などの状態、待機が `dozeAfterSeconds` 続いたときの `state.dozing`）→ 顔（`face`）、話していない間の口（`silentMouth`）、漫符など別の層（`effect`、`effectSeconds`）。Variant の `AvatarStyle` になり、`AvatarExpression` が読む。対応が無い意図は Cue の `expression`（VRM 標準の表情、`agent/vocabulary.yaml` の `vrm`）で出す。
  - `tail`: しっぽの根元のボーンと、状態・感情・音ごとの振り方。Variant の `TailMotion`（`Assets/Scripts/Motion`）が手続きで振る（しっぽの揺れものは外しておく）。
  - `outfits`、`defaultOutfit`: 着替えられる服（何着でも）。VRM 本体の服も1着として書く。衣装は `package`（非公開の素材リポジトリの unitypackage、CI が展開）の `model`（FBX）を、アバターと同名のボーンに付け替えて着せ（アバターに無い骨は親の同名ボーンの下へ移し、バインドポーズを作り直す）、マテリアルは `materialLike` のメッシュの MToon10 を複製してテクスチャだけ差し替える（`textureMaxSize`、iOS は ASTC 6x6）。`hide` はその服で消すメッシュ、`shapes` は体のブレンドシェイプ、`springs` は衣装の骨に足す揺れもの。すべての服が同じ Variant に入り、`AvatarOutfit` が実行時に切り替えて、選んだ服を端末に保存する。着られる服は hello でバックエンドに送り、会話（Cue の `outfit`）で着替える。
- イメリス（`Avatars/imeris/profile.json`）: 角と羽を外し、目・眉・頬・涙・汗・漫符のブレンドシェイプで感情・音・考え中・うたた寝を出し、hello / bye でウインク、cheer で目の星。しっぽは感情で振り方を変える。VRM に無かった `surprised` を足す。服はいつもの服（ナース風）とフレンチメイド（`outfits/IMERIS_maid.unitypackage`）。口パクは VRM 標準の aa〜oh。
- 前後の位置: Sony プラグインの空間クリッピングは表示空間の前の面で切るので、手や頭がそこを越えると断面だけが見える。`CompanionApp.PlaceAvatar` は Humanoid のボーンの長さ（肩の位置＋上腕＋前腕＋手）から腕をいっぱいに前へ伸ばしたときの距離を出し、それだけ前の面から下げて置く（背中と髪は奥の面を越えない）。奥行きが足りなければ表示空間を拡大する。視線の IK は首と背骨を回すだけで体を前に出さない。保険として `FrontPlaneGuard`（実行順 10500）が毎フレーム頭と両手の指先を測り、前の面を越えたらその分だけ root を奥へずらす（越えたときだけ `[front-guard]` のログを出す）。`.vrma` の身振りの腰の位置は、最初のフレームからの変化分だけを重ねる（収録したリグの絶対位置を入れると体ごとずれる）。
- 背景の部屋: パステルの縦縞の壁紙の床と壁に、椅子が1脚だけ。`BuildIOS.EnsureRoom` がビルド時に `Assets/Room/Generated/room.prefab`（gitignore 済み）を作り、シーンの `CompanionApp.roomPrefab` に設定する。起動時に `RoomLayout` が Sony のシーン設計ガイドどおり、床を表示空間の底、奥の壁を奥、左右の壁を側面にそろえる。アバターは立ったまま、実寸（m）の椅子を右に並べる。体の幅は Humanoid の両上腕の間から出すので、VRM によらない。床と壁は URP の Unlit（光の向きで奥の壁が暗くならないように、面ごとの色で奥行きを出す）。椅子は Kenney Furniture Kit の `chairModernCushion.glb`（CC0。入手元と sha256 は `Assets/Room/chairModernCushion-LICENSE.txt`）で、UniGLTF で取り込み、色だけパステルに差し替える。
- `CueScheduler` が Cue を声の開始に合わせて `CueStarted` で発火する。`emotion` と `sound` は `AvatarExpression` が VRM の表情（Cue の `expression`）を出し入れし、まばたきも付ける。`gesture` と `tone` は身振り側が購読する（Cue の `clip`・`pose`）。
- 口パクは `LipSync`。口の開きは `LipSyncLevel`（実際に鳴らしている音の音量）、口の形（あいうえお）は TTS の PCM から第1・第2フォルマントを推定して決める（`VowelAnalyzer`）。推定は Unity の外で確かめられる: `dotnet run --project unity/Tests/VowelAnalyzerTests`。

## 体の動き（`Assets/Scripts/Motion`、asmdef `SrdCompanion.Motion`）
- `MotionDirector` がアイドル・身振り・視線をまとめる。`MotionCueBridge`（`Assets/Scripts`、起動時に `CompanionApp` へ自動で付く）がアバターの配置、会話の状態、`CueScheduler` の gesture / tone / emotion をつなぎ、クレジットを表示する。表情と口は扱わない。体は VRM の取り込みで付く Humanoid の `Animator` を Playables で動かし、`.vrma` の身振りは `HumanPoseHandler` で Humanoid のポーズ（筋肉の値）として重ねる。視線 IK はそのあと実ボーンに掛ける（実行順 10000、`Vrm10Instance` の 11000 より前）。`Vrm10Runtime.VrmAnimation` は使わない。
- アイドル: Anime Girl Idle Animations（Humanoid）を Playables で再生。状態（待機・聞き取り・思考・発話）、声の調子（tone の pose）、感情で切り替える。頭だけの層でうなずき・首かしげ。
- 身振り: `.vrma`（VRoid の VRMA_MotionPack）は CI が `Assets/Motions` に置き、UniVRM の .vrma インポーターでビルド時に取り込む。`MotionAssetsBuildStep` が `MotionLibrary.gestures` に登録し、再生時はフェードで重ねる。Cue の `clip` が無い身振りは頭だけのクリップ、それも無ければ手続き的な動き。
- 視線: 目は VRM の LookAt、首と背骨は Final IK の `IKSolverLookAt`。相手は ELF-MN1 では Sony プラグインの `WatcherCamera`（顔の位置）、画面表示ではカメラ。ときどき目をそらし、考えるときは斜め上を見る。
- Final IK と Anime Girl Idle Animations は再配布できないので、CI が `ci/import-motion-assets.sh` で非公開リポジトリから展開する。Final IK があればビルド前処理が `SRDC_FINALIK` を定義して `Assets/MotionFinalIK` が有効になり、Idle の FBX から `Resources/SrdcMotionLibrary` を作る。どちらも無ければ簡易の視線と手続き的な動きで動く。

