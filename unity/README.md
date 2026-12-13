# Unity アプリ（iOS）

**ChatdollKit v0.8.16**（uezo/ChatdollKit、Apache-2.0）を土台にした会話アプリ。URP、UniVRM（VRM 1.0、v0.131.5）、uLipSync（MIT、upm@3.1.5）、UniTask、Sony Spatial Reality Display プラグイン 3.0.0、Swift の文字起こしプラグイン（SpeechAnalyzer）。Unity 6000.7.0f1。

- ChatdollKit は UPM パッケージが無いので `Assets/ChatdollKit` に手を加えずに置いている（範囲と更新手順は `Assets/ChatdollKit/VENDOR.md`）。
- Sony プラグインは再配布できないのでリポジトリに入れない。CI が非公開リポジトリから `ci/import_unitypackage.py` で `Assets/SRDisplayUnityPlugin` に展開する（Samples は除く）。
- プロジェクト設定、URP アセット、シーン（`Assets/Scenes/Main.unity`）は `Assets/Editor/BuildIOS.cs` が作る。Bundle ID は `com.ymat19.srdcompanion`、iOS 26 以上。
- 接続先（バックエンドの URL の候補と共有トークン）は CI がビルドに入れる（`Resources/SrdcDefaults.json`、リポジトリには入れない）。利用者は何も設定しない。

## 会話（ChatdollKit）
ChatdollKit の配布 prefab `Assets/ChatdollKit/Prefabs/AIAvatar.prefab`（README の手順でシーンに置くもの）をシーンに置き、うちが替える部品だけを差し替える（`BuildIOS.EnsureConversation`）。それ以外の部品と値は prefab のまま。外すのは表情・まばたき・口パクの汎用部品（下の「VRM 1.0 への対応」）と uGUI の吹き出し、足すのは VRM 1.0 の3部品、`AppleSpeechListener`、`CompanionAIAvatarKitService`、`CompanionSpeechSynthesizer`、`SwiftUIMessageWindow`。
- 会話の流れ: `AIAvatar` + `DialogProcessor` + `LLMContentProcessor`。LLM は `CompanionAIAvatarKitService`（`AIAvatarKitService` の派生。家のバックエンドの `/chat`）、声は `CompanionSpeechSynthesizer`（`AIAvatarKitSpeechSynthesizer` の派生。`/synthesize`）。どちらも Bearer でアプリ専用トークンを送る。返事は文ごとに合成して、できた文から鳴らす。
- system prompt はバックエンドが持つ。アプリは `SystemPromptParams` で `faces`（VRM 1.0 の表情名）、`animations`（登録した AGIA のアニメーション名）、`outfits`（`id: 名前`）を渡す。
- 返事の中のタグ: `[face:名前]` は `FaceController`、`[anim:名前]` は `ModelController`（ChatdollKit 標準）、`[outfit:id]` は `LLMServiceExtensions.HandleExtractedTags` で `AvatarOutfit` へ。Aniwaffle の音タグ（`[laughing]` など）は ChatdollKit の文の分解で消えないよう `{laughing}` に退避し、`SpeechSynthesizerBase.PreprocessText` で戻してから合成に送る。Aniwaffle の囲みタグ（`<whisper>…</whisper>` など）は、ChatdollKit が分けた声の単位（文、さらに `[face:]` などの位置）ごとに閉じて次で開き直す（`WaffleSpanTags`。Waffle は閉じていない囲みタグがあると要求ごと拒み、声が出ないため）。
- 会話の履歴: AIAvatarKit の `context_id` を時間で切らず（`contextTimeout` を最大に。バックエンドも `context_timeout=0`）、`PlayerPrefs` に保存して再起動後も続ける（`CompanionAIAvatarKitService` が virtual の `UpdateContext` / `ClearContext` で保存）。
- 返事を遮ったとき: 返事を出し終える前に会話が止まったら（次の発話、止める操作）、遮られた返事への発話と、読み上げ終えた文（`SpokenReply`。ChatdollKit が分けた文のうち、声をすべて再生し終えた文の元の文字列）をバックエンドの `/interrupted` に送る。バックエンドは AIAvatarKit の `InterruptionContext` で次の発話に「どこまで聞こえていたか」を添える。声を再生し終えたかは `SpeechController.AudioSource` の再生が止まったことで見る（声の後の間で遮られても、その文は聞こえている）。送るのは `DialogProcessor.OnStopAsync` の中で、`StartDialogAsync` はこれを待ってから次の `/chat` を送るので、知らせは次の発話より先に届く。応答は 3 秒まで待ち、失敗しても会話は続ける（`Debug.LogError`）。
- マイク: ChatdollKit の `MicrophoneManager` と `IOSMicrophoneProvider`（端末のエコー除去付き）。声の区切りは `SpeechListenerBase`。話している途中に話しかけると返事を止める（`WakeLength=1`、`MicrophoneMuteBy=None`）。
- 文字起こし: `AppleSpeechListener`（`SpeechListenerBase.ProcessTranscriptionAsync` を実装）が1発話を `Assets/Plugins/iOS/SrdcSpeech.swift`（Apple SpeechAnalyzer、端末内）で文字にする。
- 失敗したとき: ChatdollKit 標準の `ErrorFace` と `ErrorVoice`（アバター設定の `conversation.errorFace` / `errorLine`）を出す。一言は ChatdollKit が吹き出しにも出す。接続先は次の候補に切り替える。声の合成に失敗したとき（文字は出るが声が出ない）も、`CompanionSpeechSynthesizer`（`SpeechSynthesizerBase` の virtual な `DownloadAudioClipAsync` の差し込み口）が知らせ、つながらない表示と `ErrorFace` を出す（一言の声は合成できないので出さない）。聞き取れなかったとき（認識の失敗、許可が無い）は利用者の吹き出しに理由を出す。失敗は ChatdollKit が `Debug.LogError` に書き、Sentry Unity SDK が自宅の Bugsink に送る。
- 聞き取りの長さ: 待ち受け中も会話中も同じ値（アバター設定の `conversation.silenceSeconds` / `minRecordingSeconds` / `maxRecordingSeconds`）。上限を超えた発話は ChatdollKit が文字にせずに捨てる。
- 返事を待つ間: ChatdollKit 標準の ProcessingPresentation（`conversation.thinkingFace` / `thinkingAnimation`）。
- `CompanionConversation`（ChatdollKit のデモの Main にあたる）が接続先・トークン・タグの処理をまとめ、`CompanionApp` が置いたアバターを `ModelController.ActivateAvatar` で有効にする。

### VRM 1.0 への対応（ChatdollKit の差し込み口で足したもの）
ChatdollKit の部品のうち、表情・まばたき・口パクの3つだけを VRM 1.0 用に替えている（`Assets/Scripts/Chatdoll`。ChatdollKit の `IFaceExpressionProxy` / `IBlink` / `ILipSyncHelper` の実装）。理由:
- ChatdollKit のモデルを問わない部品（`VRCFaceExpressionProxy`、`Blink`、`uLipSyncHelper` と uLipSync の `uLipSyncBlendShape`）は、どれも1つの `SkinnedMeshRenderer` のブレンドシェイプに `SetBlendShapeWeight` で直接書く（`VRCFaceExpressionProxy.cs:105`、`Blink.cs:184`、`uLipSyncBlendShape.cs:174`）。VRM 1.0 では `Vrm10Instance` が毎フレーム `Vrm10Runtime.Process()` で表情を合成し、表情に結んだブレンドシェイプを書き込む（UniVRM v0.131.5 `Vrm10Instance.cs:215-219`、`MorphTargetBindingMerger.cs:99`）ので、直接書くと上書きし合う。アバター設定の組み合わせ表情（`include`）と override（まばたき・口・視線を止める）も、VRM 1.0 の Expression（`VRM10Expression.OverrideBlink` ほか）でしか効かない。
- VRM を 1.0 に移行せず ChatdollKit の VRM 拡張（`VRMBlendShapeProxy`、AIAvatarVRM）をそのまま使う道もあるが、VRM 0.x の `BlendShapeClip` には override が無く（UniVRM `BlendShapeClip.cs`）、着替え・揺れもの・表情の追加（`BuildIOS` と `AvatarOutfit`）も VRM 1.0 の API で書いているので、取らない。イメリスの元の VRM は 0.x（UniVRM 0.99 の書き出し）で、`BuildIOS` が取り込みで 1.0 に移行する。
- `Vrm10FaceExpressionProxy`（`IFaceExpressionProxy`）: 表情。口・まばたき・視線以外の VRM 1.0 の表情を名前で出せる。LLM に渡すのはアバター設定の `faces` だけ（空なら全部）。
- `Vrm10Blink`（`IBlink`）: まばたき。UniVRM 1.0 の本体には自動のまばたきが無い（ビューアのサンプルの `VRM10Blinker` は値を作るだけで表情に書かない）。
- `Vrm10uLipSyncHelper`（`ILipSyncHelper`）: uLipSync 公式の VRM 1.0 部品 `uLipSyncExpressionVRM`（`Assets/uLipSync.Samples.VRM`、uLipSync の VRM サンプルをそのまま置いたもの）をアバターに付け、母音（あいうえお）を VRM 1.0 の aa〜oh に対応させる。プロファイルは uLipSync 同梱の女性用。

## 体の動き
- `ModelController` が ChatdollKit の `AGIA.controller`（Anime Girl Idle Animations の 53 本、`AGIARegistry`）でアバターの Humanoid の Animator を動かす。53 本すべてを `[anim:名前]` で使える。待機は落ち着いた 4 本（`CompanionConversation.idleAnimations`）。
- Anime Girl Idle Animations は再配布できないので、CI が `ci/import-motion-assets.sh` で非公開リポジトリから展開する。`AGIA.controller` はクリップを GUID で指し、`ci/import_unitypackage.py` は GUID を保つ。
- 視線: 見る人（ELF-MN1 では Sony プラグインの `WatcherCamera`、画面表示ではカメラ）を、頭と体は Final IK の `LookAtIK`（背骨・胸・首・頭）、目は VRM 1.0 の LookAt で見る。見る先の切り替えと見始め・見終わりは Final IK の `LookAtController` でなめらかにする。`BuildIOS.AddGaze` がアバターに付け、どちらもアバターの子の `GazeTarget` を見る（`CompanionApp` が毎フレーム見る人の位置へ動かす）。UniVRM の `Vrm10Instance` は `DefaultExecutionOrder(11000)` で Final IK の後に動くので、目と揺れものは IK の後の姿勢で決まる。強さはアバター設定の `gaze`（`headWeight` / `bodyWeight` / `clampWeight` / `switchSeconds`）。Final IK は asmdef の無い `Assembly-CSharp-firstpass` に入るので、Final IK に触るのはビルド時の組み立て（エディタのコード）だけ。Final IK は再配布できないので、CI が `ci/import-motion-assets.sh` で非公開リポジトリから展開する。
  - 一部だけのもの: AGIA の重ねるアニメーション（`look_away`、`nodding_once` など）は、頭の向きを IK が上書きするので効きが弱まる。見る人が正面から大きく外れる（背後に回る）と `clampWeight` で止まり、振り向かない。実機（ELF-MN1）での見え方は e2e では確かめられない。
- しっぽ: VRM の揺れもの（SpringBone）で揺れる。

## 画面
- 画面の UI は iOS 標準の SwiftUI（`Assets/Plugins/iOS/SrdcUI.swift`）。Unity のビューの上に透明な UIHostingController を重ね、Unity は 3D だけを描く。`Assets/Scripts/UI/CompanionHud.cs` は会話の状態・吹き出しの中身・頭の位置・声の大きさを渡すだけ（吹き出しの中身は ChatdollKit の `MessageWindowBase` の実装 `SwiftUIMessageWindow` から受ける）。返事に失敗したら、ChatdollKit の `ErrorVoice`（アバター設定の `conversation.errorLine`）を吹き出しにも出す。Apple HIG と ChatGPT Voice / Gemini Live の作りに合わせ、操作は下中央のマイクボタン（タップで消音、声の大きさで光る）と右上の歯車（標準のシートで設定・状態・クレジット・バージョン）だけ。接続状態などの文字は画面に出さず、つながらないときは左上に警告アイコンだけを出す。イメリスの吹き出しは端末に描いているときは頭の横、ELF-MN1 に出しているときは中央の光（イメリスの声に合わせて脈打つ）の下。考え中は「…」の記号が動く。利用者の吹き出しは右下で、認識の途中は薄く、確定で濃く。吹き出しは設定で消せる。PR で Swift を変えると `.github/workflows/swift.yml` が macOS で型チェックする。
- ELF-MN1 がつながっていなければ端末の画面に普通のカメラで描き、つなぐと自動で立体表示に切り替わる（外すと画面表示に戻る）。Sony プラグインの設定は「ELF-MN1 がなくても終了しない」にしてある。

## アバター
- アバターはイメリス（配布ビルド）を前提に、そのモデル独自の表現を使う。2〜3 体をビルド時に切り替えられる: アバターごとに `Avatars/<id>/profile.json` を置き、CI（`.github/workflows/ios.yml` の `AVATAR`、Actions variables で差し替え、既定 `imeris`）がその `vrm`（非公開の素材リポジトリ内のパス）を `Assets/Avatar/avatar.vrm` に、profile を `Assets/Avatar/avatar.json` に置く（VRM はリポジトリに入れない）。
- `BuildIOS` が VRM を UniVRM のエディタ用インポーター（URP、VRM 0.x は 1.0 へ移行）で取り込み、profile を入れた Prefab Variant（`Assets/Avatar/avatar.prefab`）を作って、シーンの `CompanionApp.avatarPrefab` に設定する。元の VRM には手を加えない。アプリは起動時にそれを置くだけで、実行時に VRM を読み込まない。`CompanionApp.AvatarLoaded` で置いたことを知らせる。
- profile（形は `Assets/Editor/AvatarProfile.cs`。読み込みは Newtonsoft.Json で、知らない項目や VRM に無い名前はビルドを止める）:
  - `removeObjects`、`removeSpringBoneJointPrefixes`: 外す部品と揺れもの。`staticShapes`: 見た目の固定値。`credit`: クレジット（空なら VRM のメタから）。
  - `expressions`: モデルのブレンドシェイプから作る表情。取り込んだ VRM10Object の複製に VRM 1.0 の表情として足す（name が `surprised` などの標準名なら差し替え、それ以外はカスタム表情）。まばたき・口・視線の override も VRM の仕組みどおり。足した表情は ChatdollKit の `[face:名前]` でそのまま使える。
  - `include`（`expressions` の中）: ほかの表情の binds を足して、顔・口・漫符を束ねた組み合わせの表情を作る。
  - `faces`: LLM に `[face:名前]` で使わせる表情。
  - `conversation`: キャラクターごとの会話の設定（`errorLine`、`errorFace`、`thinkingFace`、`thinkingAnimation`、`idleAnimations`、`idleSeconds`、聞き取りの長さ）。
  - `gaze`: 視線の強さ（`headWeight`、`bodyWeight`、`clampWeight`、`switchSeconds`。省略で 0.6 / 0.2 / 0.5 / 0.3）。
  - `outfits`、`defaultOutfit`: 着替えられる服（何着でも）。VRM 本体の服も1着として書く。衣装は `package`（非公開の素材リポジトリの unitypackage、CI が展開）の `model`（配布元の Prefab。ブレンドシェイプの重みなど配布元の組み合わせ設定ごと使う）を、アバターと同名のボーンに付け替えて着せ（アバターに無い骨は親の同名ボーンの下へ移し、バインドポーズを作り直す）、マテリアルは `materialLike` のメッシュの MToon10 を複製してテクスチャだけ差し替える（`textureMaxSize`、iOS は ASTC 6x6）。`hide` はその服で消すメッシュ、`shapes` は体のブレンドシェイプ、`springs` は衣装の骨に足す揺れもの。すべての服が同じ Variant に入り、`AvatarOutfit` が実行時に切り替えて、選んだ服を端末に保存する。着られる服は ChatdollKit の `SystemPromptParams`（`outfits`）でバックエンドの system prompt に渡し、LLM の返事の `[outfit:id]` で着替える。
- イメリス（`Avatars/imeris/profile.json`）: 角と羽を外し、目・眉・頬・涙・汗・漫符のブレンドシェイプから表情を足す（`imeris_happy` など）。LLM には、顔・口・漫符を束ねた組み合わせ（`joy` = 顔＋笑った口＋音符、`think` = 困り眉＋？、`doze` = 閉じた目＋zzZ など16個）を渡す。VRM に無かった `surprised` を足す。服はいつもの服（ナース風）とフレンチメイド（`outfits/IMERIS_maid.unitypackage`）。VRM は体のブレンドシェイプ（Breast_big など）を焼き込んで書き出してあるので、メイド服は配布元の Prefab（breast_big 100 など）から着せ、配布元の手順どおりパンツを隠してストッキングの Garter_x を 100 にする。
- 前後の位置: Sony プラグインの空間クリッピングは表示空間の前の面で切るので、手や頭がそこを越えると断面だけが見える。`CompanionApp.PlaceAvatar` は Humanoid のボーンの長さ（肩の位置＋上腕＋前腕＋手）から腕をいっぱいに前へ伸ばしたときの距離を出し、それだけ前の面から下げて置く（背中と髪は奥の面を越えない）。奥行きが足りなければ表示空間を拡大する。
- 背景の部屋: パステルの縦縞の壁紙の床と壁に、椅子が1脚だけ。`BuildIOS.EnsureRoom` がビルド時に `Assets/Room/Generated/room.prefab`（gitignore 済み）を作り、シーンの `CompanionApp.roomPrefab` に設定する。起動時に `RoomLayout` が Sony のシーン設計ガイドどおり、床を表示空間の底、奥の壁を奥、左右の壁を側面にそろえる。実寸（m）の椅子を幅の中央、背もたれを奥の壁に付けて置き、アバターは椅子の横（体が入らなければ椅子の前）に立つ。座りのクリップを持っていないので、座らせるのは買ってから（別 PR）。床と壁は URP の Unlit（光の向きで奥の壁が暗くならないように、面ごとの色で奥行きを出す）。椅子は Kenney Furniture Kit の `chairModernCushion.glb`（CC0。入手元と sha256 は `Assets/Room/chairModernCushion-LICENSE.txt`）で、UniGLTF で取り込み、色だけパステルに差し替える。

## ビルドと検証
- ビルドと配布は `.github/workflows/ios.yml`。Linux で game-ci/unity-builder が Xcode プロジェクトを書き出してアイコン（`ci/ios/`）を差し込み、macOS は fastlane match の配布用証明書とプロファイルで手動署名して、`xcodebuild -exportArchive`（destination=upload）で TestFlight に上げる。main への push のときだけ上げる。
- e2e（`ci/e2e`）: シミュレータ版（`unity-sim`、`BuildIOS.BuildSimulator`）を macOS の iOS シミュレータで動かす。アプリは本物の会話バックエンド（`backend/`、AIAvatarKit。本番と同じ依存で起動）と話し、その上流（LLM の OpenAI 互換 API と Aniwaffle TTS）だけを WireMock（`ci/e2e/wiremock`）の偽物にする。操作と判定は XCUITest（`ci/e2e/ui-tests`、xcodegen で作る）。話しかける言葉は声で入れる。ランナーに仮想オーディオデバイス BlackHole 2ch を入れてホストの既定の入力にし、XCUITest の合図で `say` が日本語を流す。アプリは利用者と同じく、マイク → VAD → 端末内の音声認識 → /chat の経路で受ける（ただしマイクは Unity 標準のもの。下のとおり、実機のネイティブマイクはシミュレータ版に入らない）。確かめること: 起動する、声が文字になり利用者の吹き出しに出る、返事が吹き出しに出る（タグは出ない）、アプリとバックエンドの取り決め（/chat の SSE、/synthesize の WAV、アプリのトークン、system_prompt_params）が通る、バックエンドが LLM と TTS を呼ぶ、つながらない表示が出ない。**口の動きと声の聞こえ方、本物の Claude と Aniwaffle の応答は確かめられない**。シミュレータ版だけ、実機用だけのネイティブライブラリ（Sony プラグイン、ChatdollKit のマイク `libIOSNativeMicrophonePlugin.a`、どちらも arm64 の実機用）を外し、その関数を何もしない C 関数で埋める（Unity のプラグイン設定には実機とシミュレータを分ける項目が無く、IL2CPP は DllImport を直接リンクするため）。空の関数は配信する版には入らない。**実機のエコー除去つきネイティブマイク（`IOSMicrophoneProvider`）は e2e では確かめられない**。TestFlight への配信は e2e を待たない。main で e2e が落ちたら Issue を開く。取り下げるかどうかは失敗の中身を見て判断し、自動では取り下げない。
