# SrdCompanion

Spatial Reality Display（Sony ELF-MN1）向けの AI コンパニオンである。VRM アバターを表示し、音声で会話できる。アプリは iPhone と iPad で動作する。ELF-MN1 に接続する本番の端末は iPad で、iPhone はこれまでの動作確認に使っている。

## 構成

アプリは、ChatdollKit をベースにした Unity 製の iOS アプリである。バックエンドは、AIAvatarKit の HTTP サーバーと、自前で実装した Claude への中継サーバーで構成し、自宅の LAN 内で Docker Compose を使って動かす。

自前で実装する範囲は、次の表に限る。

| 自前で実装するもの | 内容 |
|---|---|
| Swift プラグイン | SpeechAnalyzer を ChatdollKit に接続する。返答の音声（ChatdollKit の AudioSource）が鳴っている間は、音声を SpeechAnalyzer に渡さない（AIAvatarKit の cancel_echo と同じ条件。Item 47）。割り込みは ChatdollKit の OnBargeIn を、ChatdollKit の既定の条件で呼ぶ。SpeechAnalyzer に渡している間は途中経過が 2 文字（AIAvatarKitStreamSpeechListener の BargeInMinTextLength）、返答の音声が鳴っている間は VAD の発話区間が 1.5 秒（SpeechListenerBase の BargeInMinDuration）である。ミュート中と試し聞き中は、どちらの条件でも呼ばない（Item 56）。区切りで SpeechAnalyzer の終了が 2.0 秒たっても戻らないか、終了の API が例外を投げたら、本文用で確定していない音声を新しい SpeechAnalyzer に渡し直して、音声認識を続ける。本文用の確定が増えないまま、これが同じ発話で続いたら、VAD、無音、最短の確認に通った場合に、受け取った確定を送る（Item 58）。SpeechAnalyzer の準備（startPipeline）か、破棄（cancelAndFinishNow）が 2.0 秒たっても戻らなければ、その処理を待ったまま、もう 1 つの SpeechAnalyzer の準備を始め、先に準備できたほうを使う（Item 58） |
| VAD による区切り（Item 47） | Swift プラグインが、変換後の音声を sherpa-onnx の SherpaOnnxVoiceActivityDetectorWrapper（モデルは silero-vad v6.2.1）に渡し、VAD が返した発話区間の終わりでも発話を区切る。確定した区間はログに出力する。sherpa-onnx は、XcodePostprocess が Swift Package として UnityFramework にリンクする |
| 音の判定のログ（Item 58） | Swift プラグイン（SrdSound.swift）が、聞き取り中の変換後の音声を AVAudioConverter で 16000Hz、1ch の standard format に変換し、SoundAnalysis の SNAudioStreamAnalyzer（SNClassifySoundRequest の組み込みの分類器 .version1、既定の設定）に、専用のシリアルな DispatchQueue で渡す。結果のうち speech の confidence だけをログに出力する。ミュート中と試し聞き中は渡さない。返答の再生中も渡し、その音声にかかる結果は「返答の再生と重なる」を付けてログに出力する（Item 36）。解析待ちの音声が windowDuration の既定値を超えたら、新しい音声を渡さずに破棄する。SoundAnalysis か形式の変換が失敗したら、そのアプリの実行の間は音の判定を止め、音声認識は続ける |
| 表示先の切り替え | ELF-MN1 と端末の画面とで、表示先を切り替える。ELF-MN1 の画面が見えていて、プラグインがエラーを知らせないまま接続に失敗したら、失敗から 1、2、4、8、16、32 秒後に、ConnectAsync を呼び直す（最大 6 回。待ちは Unity の `Awaitable.WaitForSecondsAsync`）。画面の増減か機器の台数の知らせがあると、回数を数え直す。ELF-MN1 と接続したときに、`PortraitSRDManager.SetScreenDisplayMode`（SRD プラグイン）で表示モードを Normal に戻す（Item 42。ビルド 459、460 が送った BlackScreen が残っている場合のため）。戻せなかったら、端末の画面に戻し、1、2、4、8、16、32 秒後につなぎ直す（最大 6 回。ELF-MN1 の電源を入れ直すと、回数を数え直す）。バックグラウンドに回ったときに接続していて、前面に戻ったときに Session が無ければ、つなぎ直す。前面に戻ったことは、SrdScreenDisplay.mm の willEnterForeground の通知で知る。バックグラウンドの間の ELF-MN1 は、iPhone が既定で行う表示になる。前面で接続している間に端末がロックされたら（`UIApplicationProtectedDataWillBecomeUnavailable`）、`SetScreenDisplayMode` で BlackScreen を送り、ELF-MN1 を黒一色にする（Item 42）。ロックが解除されたら（`UIApplicationProtectedDataDidBecomeAvailable`）か、ライフサイクルの通知（didEnterBackground、willEnterForeground、didBecomeActive）か `Application.quitting` が来たら、Normal を送る。どちらも、SrdScreenDisplay.mm が呼ぶコールバックで送る。このコールバックは、Unity のフレームが止まっていても実行される。Normal に戻せなかったら、ロックが解除されたあとの Update で、接続したときと同じ失敗の扱いをする。SRD プラグインが `Failed to load device model.` を LogError に出したら（`Application.logMessageReceived` で受ける。Item 68）、そのプロセスでは ConnectAsync を呼ばない。リトライ、画面の増減、機器の台数の知らせからの試行も行わない。同じプロセスでは、SRD プラグインが機種の情報を読み直さないためである。検出したときに 1 回だけ、`DeviceModelUnreadable` で CompanionScreen に知らせ、CompanionScreen が SrdAlert.mm を呼び、SrdAlert.mm が UIKit の `UIAlertController`（OK だけ）を `UnityGetGLViewController()`（Unity の Trampoline）から出して、アプリの開きなおしを知らせる |
| ネイティブのログの転記（SrdNativeLog.mm、Item 68） | 「表示先の切り替え」の行の検出のときに 1 回だけ、Apple の `OSLogStore`（スコープは `OSLogStoreCurrentProcessIdentifier`）で、失敗した試行の開始から検出までの、このプロセスの統合ログを読む。subsystem が空で、`formatString` が `%{public}@`（Unity の Trampoline の `LogToNSLogHandler` が Debug.Log を出す書式）ではない `OSLogEntryLog` だけを、「[SRD] ネイティブのログ:」の行で Debug.Log に転記する。読み出しはメインスレッドの外で行い、結果はメインキューから SrdDisplaySwitch のコールバックに渡す。読み方は [docs/development.md](docs/development.md#elf-mn1-の接続の失敗を読む) に書いている |
| ロックとライフサイクルの通知（SrdScreenDisplay.mm、Item 42） | Unity の Trampoline にある `UnityRegisterLifeCycleListener` で didEnterBackground、willEnterForeground、didBecomeActive を受け、`NSNotificationCenter` で UIKit の `UIApplicationProtectedDataWillBecomeUnavailable`、`UIApplicationProtectedDataDidBecomeAvailable`、`UIScreenDidConnectNotification`、`UIScreenDidDisconnectNotification` を受ける。通知の種類と、その時点の `UIApplication.isProtectedDataAvailable` と `UIApplication.applicationState` を引数に、SrdDisplaySwitch のコールバックをメインキューから呼ぶ（SrdSentryFlush.mm と同じ受け渡し）。SrdDisplaySwitch は、このコールバックで、ロックの間の BlackScreen と Normal を送る（「表示先の切り替え」の行）。通知ごとに「[SRD] アプリの通知」の行を出し、送った表示モードの結果と所要時間、バックグラウンドかロック中かを付ける。didEnterBackground のときは、接続していれば `PortraitSRDManager.GetScreenDisplayMode`（SRD プラグイン）で表示モードを読み、同じ行に付ける |
| バックグラウンドに回るときの Sentry の Flush（SrdSentryFlush.mm、SentryFlushOnBackground、Item 57） | Unity の Trampoline にある `UnityRegisterLifeCycleListener` で didEnterBackground を受け、UIKit の `beginBackgroundTaskWithName:expirationHandler:` でタスクを始める。C# のコールバックをメインキューから呼び、Sentry の Unity SDK の `SentrySdk.FlushAsync`（タイムアウト 2 秒）をスレッドプールで始める。メインスレッドでは完了を待たず、完了したらタスクを終える。バックグラウンドでフレームが回ったら、最初のフレームの LateUpdate でもう 1 回だけ Flush を始める（SrdSpeech.swift のログは Update で Debug.Log になるため）。Behavior in Background が Custom のため、Unity の `OnApplicationPause` は iOS では呼ばれない |
| ELF-MN1 の接続の失敗を見分けるログ（Item 40） | SrdScreenLog.mm が、UIKit の `[UIScreen screens]` の数、各画面の `nativeBounds` と、`currentMode`、`preferredMode`、`availableModes` の size、接続の試行中に受けた UIScreen の通知を、1 行の文字列で返す。SrdDisplaySwitch が、DllImport でこの文字列を読み、「[SRD] 接続の失敗の詳細」と「[SRD] 接続した」の行に付ける。読み方は [docs/development.md](docs/development.md#elf-mn1-の接続の失敗を読む) に書いている |
| ミュートのボタンの入力を見分けるログ（Item 58） | CompanionScreen が、ミュートのボタンに、App UI の Pressable の clickedWithEventInfo と、UI Toolkit の PointerDown、PointerUp、PointerCancel、KeyDown、KeyUp、FocusIn、FocusOut のコールバックを登録し、1 行ずつ Debug.Log に出す。clicked の行と Pointer の行には、Input.touches（RuntimePanelUtils.ScreenToPanel で Panel の座標に換算した値を含む）、Screen の大きさ、ボタンの worldBound、Display.displays の active を付ける。キーの行は、Return、KeypadEnter、Space のときだけ keyCode を出し、ほかのキーは keyCode も character も出さない。読み方は [docs/development.md](docs/development.md#ミュートの原因を読む) に書いている |
| View Space に収める計算 | アバター全体が ELF-MN1 の View Space に収まるように、大きさと位置を計算する。IMERIS.json で seated を書いた身振り（椅子に座る身振り）のクリップは、ビルド時のアバターの範囲に数えない。その身振りの間は、座ったアバターを収める倍率に、Cinemachine の CinemachineGroupFraming の Damping の既定値（2 秒）を smoothTime にした Mathf.SmoothDamp で変え、箱の中ほどを座ったアバターへ移す（Item 62）。机と椅子は範囲に数えず、箱に収まらなければ見切れる。倍率の行き先は、座ってタイピングしている Loop の間は Loop の姿勢だけを収める倍率（立っているときより寄りうる）、Intro と Outro の間は立ち上がる姿勢を含めて収める倍率（既定の倍率以上）にする（Item 64） |
| 部屋の壁と床 | View Space の箱の面に配置する。部屋の面、マテリアル、スポットライト、ライトの設定値は、Unity の Prefab（Room.prefab）で定義する。コードは、ELF-MN1 を接続するたびに面を箱に合わせる数十行と、倍率だけが変わるときに床の柄、壁紙の柄、スポットライトの届く距離を当て直す RoomFaces.Rescale だけを RoomFaces に書く。壁紙の柄は、立っている倍率で奥の壁に 7/6 枚並ぶ大きさを世界の m で固定し、倍率が変わると、各面の中ほどを基準に同じ比で縮める、広げる（Item 64。オーナーの「なんで壁紙は変化ないんだよ」）。家具は、SceneBuilder がシーンのルートの Furniture に置き、座る身振りの間だけ有効にする。VRSuya の家具（寝ている間の抱き枕 Sleeping と、調べ物の間の机、椅子、ノートパソコン Working）は、Furniture ではなくアバターのルートの子に置き、アバターの Animator の同期レイヤーで動かす（「VRSuya の動きの遷移」の行）。IMERIS.json に座る身振りがあれば、Furniture には、VRSuya の「VRChat AFK 3種セット」の、アバター別の配置のプレハブの根に当たる SeatPoint だけを置く。座っている間は、ParentConstraint がアバターのルートを SeatPoint に置くので、Working も SeatPoint に描かれる。マテリアルとクリップは購入したまま使う。プレハブは、シーンに置いたあとで、VRChat の SDK と Modular Avatar のコンポーネント（このプロジェクトに無い）を外し、SkinnedMeshRenderer の bounds をメッシュの bounds にし、椅子の座面に SpringBone の Collider を足す。座る身振りが無ければ、Item 62 のモック（Unity の Cube で作った机と椅子。寸法は IKEA の製品 TORALD と ADDE に合わせた）を置く。椅子と机は、見る人の側へ 45 度向ける（Item 64）。座っている間は、端末の画面にも、寝ている間（AvatarSleep）と同じ部屋（Room.prefab の 2 つ目のインスタンス）を、AvatarSleep.PlaceScreenRoom で、座る身振りの範囲が Sony の Portrait の既定の箱に収まる倍率で置く（Item 64）。家具には、RoomFaces.LightFurniture が床と同じ環境光を当てる |
| 実行時に VRM を読み込む処理 | UniVRM の VrmUtility で VRM を読み込み、ChatdollKit の ModelController に渡す数行 |
| UI（CompanionScreen） | Unity 公式の App UI のコンポーネントに、ChatdollKit と音声認識の状態を渡す。レイアウトは通話アプリ製品の画面を、色はパステル調のアバターアプリの画面を、それぞれリファレンスにする。ELF-MN1 を接続している間は、ChatGPT の音声会話画面（App Store の「Talk it out anytime」の、会話の一覧がある画面）の配置をリファレンスにし、App UI のダークのテーマで表示する。下の帯は表示しない。会話の一覧は、変わった行の吹き出しだけを書き換える |
| ビルド時の VRM のインポート | ビルド時に VRM をインポートする |
| AvatarGestures | 返答のタグ `[anim:名前]` で再生する身振りを、ChatdollKit の ModelController に登録する。あわせて、Final IK の LookAtIK のウェイトを制御する処理と、会話の終了時に待機アニメーションへ戻す処理を接続する。IMERIS.json で holdSec を書いた身振り（research）は、その秒数を長さとして登録し、その身振りを含む項目の StartIdlingOnEnd を false にする。次の身振りのタグ、会話の終了、停止のどれかで待機に戻る。LookAtIK のウェイトは、加算のレイヤーとベースのレイヤーのどちらでも、releaseLookAt の身振りの間 0 にする |
| AvatarSeat（Item 64） | IMERIS.json で seated を書いた身振りの間（Intro、Loop、Outro の 3 つの状態）だけ、Unity の ParentConstraint の weight を 1 にして、アバターを家具の SeatPoint に置く。座ってタイピングしている Loop の間だけ（Intro と Outro の無い身振りでは座っている間ずっと）、椅子の座面を UniVRM の VRMSpringBoneColliderGroup（SceneBuilder が、椅子のメッシュの座面の上面と厚みに合わせて球を並べる）にして、アバターの VRMSpringBone に足し、エプロンの帯やスカートが座面を突き抜けないようにする。それ以外は 0 にし、At Rest の値（立っている位置）に戻す。ELF-MN1 を接続していない間は、SeatPoint を立っている位置に重ねて家具を置き、座っている間だけ有効にする。SceneBuilder は、seated のクリップの Root Transform の設定（FBX は ModelImporter、.anim は AnimationClipSettings）を検査する。Bake Into Pose が 3 つともオンで、Position (Y) が Based Upon Original であることを求め、Position (XZ) の Based Upon は問わない |
| 端末の画面の座っている間のカメラ（Item 64） | 座っている間だけ、Cinemachine の CinemachineBrain と、CinemachineRotationComposer と CinemachineGroupFraming を付けた CinemachineCamera を有効にし、アバターの頭、両手、腰の骨を、斜め前の上から撮る（リファレンスは App Store の gogh の画面）。Cinemachine の設定は既定値のまま使い、カメラの初めの位置（立っている間のカメラの方位から、群の中ほどを 30 度見下ろす点）だけを AvatarSeat が置く。立っている間は CameraFraming の構図で、立ち上がったら読み込んだときの構図に戻す。字幕の帯の上端の線は、座っている間は座った姿勢の両手の中ほど（KeyboardPoint）の高さにする |
| AvatarSleep（Item 69） | ChatdollKit の AIAvatar が Sleep のモード（会話が終わって idleTimeout の 60 秒が経った状態）の間だけ、ModelController.ChangeIdlingModeAsync で待機のモードを "sleep" にし、IMERIS.json の sleepMixes のクリップ（ModelController.AddIdleAnimation の mode "sleep"）を使う。"sleep" の待機は、立っている待機（idle と idleMixes）と寝る動き（VRSuya の Sleeping の Intro、Loop、Outro）を、AddIdleAnimation の既定の重みで一緒に抽選する（Shimeji-ee が横になる動きを待機の抽選に混ぜるのと同じ扱い）。表情は変えない（Neutral のまま、まばたきを続ける）。視線は UniVRM の VRMLookAtHead が続け、LookAtIK は外す。Sleep のモードを出たら "normal" に戻す。Intro、Loop、Outro のどれかの状態にいる間（横になっている間）だけ、ELF-MN1 では、SrdViewSpaceFit が、ビルド時に数えた寝る範囲が箱に収まる倍率にし、床を、寝るクリップを通した足の最低点（足の骨に重みが最も大きい頂点の、最も低い高さ。SceneBuilder がビルドのときに SrdViewSpaceFit.MeasureSeated で数える）に合わせる。ルートの高さでは、靴の頂点の一部が床より下に入り、床の面と重なった。寝ている間は、VRSuya の Sleeping（抱き枕）をアバターのルートの直下に置き、VRSuya の家具のクリップ（Sleeping_*_Object）を、AnimatorBuilder の同期レイヤーで、寝る 3 状態と同じ時刻に再生する。AvatarBootstrap が、Animator にコントローラーを設定する前に Sleeping を置くので、Animator.Rebind は要らない。横になったフレームで、その時に使っている部屋の RoomFaces.LightFurniture を、抱き枕に当てる。ELF-MN1 を接続していない間は、同じ部屋（Room.prefab の 2 つ目のインスタンス）を同じ計算で置き、端末の画面のカメラを ELF-MN1 の見る人の既定の位置に置く。箱の寸法は Sony のプラグインの Portrait の既定の寸法（SRDSettings.SRDDeviceInfo.GetDefaultBodyBounds。internal なので SceneBuilder がビルドのときにリフレクションで読む）、見る人の位置は PortraitSRDisplayManager のプレハブの WatcherAnchor である。sleepMixes が無いビルドでは何もしない |
| ベースのレイヤーの遷移（AnimatorBuilder） | ChatdollKit の Setup Animator と違い、Any State の遷移を使わず、各状態から各行き先（BaseParam の値ごとの状態）へ直接移る。条件は BaseParam == 行き先の値、Interruption Source は Source（遷移の途中でも次の行き先へ移れる）。Any State の遷移は、いまいる状態の遷移より先に評価されるので、座る身振りの Outro を再生できない（Item 64）。Intro、Loop、Outro の組へは組の外からだけ移る。Default と、各状態の「BaseParam が自分の値でなければ Default へ」の遷移は残し、行き先の無い値のときだけ使う |
| 座る身振りの遷移（Item 64。AnimatorBuilder） | Intro と Outro の無い seated の身振りの状態への遷移は 0 秒にする。intro と outro を書いた seated の身振り（research）は、Intro、Loop、Outro の 3 つの状態にし、VRSuya が提供した Animator Controller（VRSuya_AFK_ActionLayer.controller、VRSuya_AFK_ActionLayer_IMERIS.controller）の作業のモード（TypeAFK 1）の値を使う。Intro へは 0.5 秒、Intro から Loop は Exit Time 0.87、Duration 0.1 秒。BaseParam が替わったら（VRSuya の AFK が切れたときに当たる）、Loop からは Duration 0.1 秒で、Intro からは Exit Time 0.87 で Outro へ移る。Outro は最後まで再生し（Exit Time 1.0）、0.5 秒で、そのときの BaseParam の状態へ直接移る。Intro と Loop には、ほかの行き先への遷移を置かない |
| 寝る動きの遷移（Item 69。AnimatorBuilder） | intro と outro を書いた sleepMixes は、Intro、Loop、Outro の 3 つの状態（サブステートマシン）にする。3 つの間の遷移は、VRSuya が提供した Animator Controller（VRSuya_AFK_ActionLayer.controller）の Sleeping の値（Intro から Loop は Exit Time 0.7、Duration 0.36 秒。Loop から Outro は Duration 0.36 秒。Outro から待機は Exit Time 0.94、Duration 0.56 秒）にし、Loop は 1 周で Outro へ移る。BaseParam が替わったら、3 つのどの状態からも、行き先へ 0.5 秒で移る。ModelController に登録する長さは、待機へ戻り終わるまでの秒数 |
| VRSuya の動きの遷移（Item 64、Item 69。AnimatorBuilder） | introObject、clipObject、outroObject を書いた sleepMixes と seated の身振りは、ベースのレイヤーと同期するレイヤー（AFK Object。Unity の AnimatorControllerLayer.syncedLayerIndex）を足し、3 つの状態のモーションを、VRSuya の家具のクリップ（Sleeping と Working の *_Object）に差し替える（AnimatorController.SetStateEffectiveMotion）。VRChat で VRSuya の FX レイヤーがアバターの Animator のレイヤーとして評価されるのと同じで、家具はアバターと同じ状態と時刻で動く。家具の木（Sleeping、Working）は、AvatarBootstrap がコントローラーを設定する前にアバターのルートの直下に置き、無効にしておく。同期レイヤーの AvatarMask は Sleeping と Working の下のパスだけを有効にし、Humanoid の部位を外す。モーションの無い状態の Write Defaults が、下のレイヤーの姿勢を既定の値に戻さないようにするため |
| AnimatorBuilder の検査（Item 64） | ビルド時に AnimatorBuilder.Load が、IMERIS.json に書いたクリップ（sleepMixes の intro と outro を含む）の `AnimationClip.isHumanMotion` を読み、Humanoid でないクリップ（Unity が書いた .meta が素材リポジトリからコピーされず、ModelImporter の既定の Generic で取り込まれたもの）があればビルドを止める |
| SentryFilter | Sentry の Unity SDK の SetBeforeSend を使い、「止める」による意図したキャンセルのエラーだけを Sentry に送らない。SetBeforeSendLog を使い、ChatdollKit が返答の文の一部を出す警告（`Deserialize error: `）を Sentry に送らない。ChatdollKit が context_id と session_id を含めて出すエラー（`Error in AIAvatarKit: `）は、SetBeforeSend でイベントのメッセージを固定の文字列に置き換え、SetBeforeSendLog で構造化ログを送らない |
| ReportingSpeechSynthesizer | ChatdollKit は、返答の [face:名前] から TTS の style を作る。この style を、AIAvatarKit の /synthesize の style_info として送る。選択した声の ID も、同じ style_info の voice に設定して送る（声の一覧は Voices.json に定義し、選択用の一覧と試聴は CompanionScreen に実装する）。ChatdollKit が警告に出すキャッシュのキーを、返答の文を含まない HMAC-SHA256 の値にする。Unity の Application.lowMemory を受けたら、会話をしていないときに、ChatdollKit が保持する返答の音声の AudioClip を Object.Destroy し、ClearCache を呼ぶ |
| 感情タグを付ける音声合成クラス | AIAvatarKit の style_mapper で選んだ Aniwaffle の感情タグで、合成する文を囲む。合成用の httpx のクライアントに、httpx の Event Hooks の例（raise_on_4xx_5xx）を登録し、Aniwaffle の 2xx 以外の応答を例外にする |
| 声を選ぶ処理 | AIAvatarKit の SpeechSynthesizerRouter に、要求の style_info にある声の ID から声を選ばせる数行（オーナーの求めの「声の選択」のために追加した） |
| AvatarProfile | アバターごとの設定（IMERIS.json）に書いた、モデルの作者による表情と、マテリアルの Render Mode を、読み込み時に UniVRM と MToon の関数で適用する（MToon を参照するため、Runtime を SrdCompanion.asmdef に含める） |
| 服装の切り替え（Item 60） | IMERIS.json の outfits に、服ごとのノード名とモーフを書く。AvatarProfile が、VRM にノードが全部ある服だけを選べる服にし、選んだ服のノードの Renderer だけを有効にして、モーフを SkinnedMeshRenderer.SetBlendShapeWeight で当てる。CompanionScreen が、右上の App UI の Menu に「服装」を追加し、声と同じ Tray に App UI の RadioGroup と Radio で服を並べる。選んだ服の id は PlayerPrefs（SrdCompanion.OutfitId）に保存する |
| 服を足した VRM の変換（tools/outfit、Item 60） | 変換用プロジェクト（OutfitConvert.cs）が、既製品を順に呼ぶ。Modular Avatar の Setup Outfit で結合し、lilToon で MToon に変換し、リボンに UniVRM の VRMSpringBone を付け、NDMF で bake し、UniVRM で VRM 0.x にエクスポートする。lilToon は Inspector のボタンでしか変換できないので、Xvfb で開いた Unity Editor で、ボタンを xdotool で押す。手順は [docs/development.md](docs/development.md#服装の変換) に書いている |
| ConversationContextStore | バックエンドが返す会話の context_id を Unity の PlayerPrefs に保存し、次回の起動後、最初の要求に、ChatdollKit の CustomParameters で付与する |
| Unity のイメージの取得元（Item 55） | CI の unity.sh pull-start が、unityci/editor を mirror.gcr.io、docker.io、クレデンシャルを付けない docker.io（Docker CLI の環境変数 DOCKER_CONFIG に空のディレクトリを渡す）の順に `docker pull` し、取得できたイメージに `docker tag` で unityci/editor の名前を付ける。取得の前に、ランナーの config.json のキー名だけをログに出力する |
| CI で Unity を動かす処理（unity.sh） | unityci/editor のコンテナの中で、Unity の有効化、Xcode プロジェクトへのエクスポート、ライセンスの返却を行う。Unity の出力に含まれるシリアル、アクセストークン、マシンとセッションの ID を伏せてからログに出力する |
| 1Password のシークレットを CI に渡す処理（op-load.py） | secrets.op.env の参照から、指定した名前のシークレットを 1Password CLI の `op inject` で読み、値を行ごとに add-mask してから GITHUB_ENV に書く。ios-testflight と backend-secrets が使う |
| App Store Connect API の処理（asc.py、asc.sh） | asc.py が、ビルド番号の決定（run の番号に RUN_NUMBER_OFFSET を足し、最新のビルド番号 + 1 を下限にする）、build uploads API による ipa のアップロード、内部テスターが利用できる状態（IN_BETA_TESTING）になったかの確認と、直近 1 日のアップロード数（アカウントのビルドの数と、このアプリで受け付けられなかった buildUploads の数）を confirm のサマリーに出す処理を行う。asc.sh は、asc-requirements.txt で固定した pyjwt を venv にインストールして asc.py を実行する |
| 素材リポジトリの取得（assets.sh） | 読み取り専用のデプロイ鍵（ASSETS_REPO_SSH_KEY）で素材リポジトリに ssh で接続し、assets.txt に書いたファイルだけを app/ にコピーする。写し元に「\|」で区切った候補があれば、素材リポジトリにある最初の候補をコピーする。服を足した VRM（vrm/{avatar}_outfits.vrm）をコピーするときは、vrm/{avatar}_outfits.source に書いた oid が vrm/{avatar}.vrm の LFS の oid と違えば、ビルドのログに警告を出す |
| 成果物とキャッシュの暗号化（crypt.sh） | ライセンス素材を含むディレクトリ（Library、Xcode プロジェクト、ccache のキャッシュ）を、CI_ARTIFACT_KEY の鍵で age により暗号化して、成果物とキャッシュに置く。使うときに復号する |
| 成果物を待ってダウンロードする処理（receive-artifact.sh） | ship が、同じ run の export がアップロードする成果物を、GitHub の API で待ってダウンロードし、ダウンロードしたら削除する。actions/download-artifact は、まだアップロードされていない成果物を待てないため |
| IL2CPP に ccache を挟む処理（ccache-toolchain.sh） | clang と clang++ だけを ccache に差し替えた Xcode のツールチェーンのコピーを作成し、IL2CPP_TOOLCHAIN_OVERRIDE と ccache の設定を GITHUB_ENV に書く。ios-testflight の ship は、ipa を作れたら、キャッシュを保存する前に、その ship で使わなかったエントリーを `ccache --evict-older-than` で消す（hendrikmuhs/ccache-action の evict-old-files: job と同じ処理） |
| ipa の作成（build-ipa.sh、signing-summary.py） | build-ipa.sh が、fastlane の gym を使わずに xcodebuild を直接呼び、署名した ipa を作る。signing-summary.py が、プロビジョニングプロファイルと証明書の有効期限を、ジョブのサマリに書く |
| シークレットをホストに渡す処理（backend-secrets.yml） | 1Password から読んだバックエンドのシークレットを、ホストの公開鍵（deploy/host/age-recipient.txt）だけを受け手にして age で暗号化し、GitHub のリリース backend-secrets のアセットに置く |
| バックエンドのホスト（deploy/host の create.sh、setup.sh、deploy.sh、systemd の timer） | create.sh が Proxmox に LXC を作成し、setup.sh が Docker の apt リポジトリ（download.docker.com）から、バージョンを固定して Docker をインストールする。deploy.sh は、timer から 2 分ごとに実行され、main の backend/ を取得する。同じハッシュの `tree-` のイメージがあるかを `docker buildx imagetools inspect` で GHCR に問い合わせ、あれば pull して、シークレットの暗号文を復号し、compose を切り替える。create.sh は最後に、Proxmox の vzdump でその LXC を毎日バックアップするジョブを登録する |
| 直前の要求を保持するクラス（Item 47） | AIAvatarKit の SQLiteSessionStateManager を継承し、update_previous_request だけを上書きする。後続の発話をまとめるときに読む直前の要求を、SQLite にコミットせず、SQLiteSessionStateManager.cache にだけ書く |
| api の server.py | バックエンドの api。前置きの無い調査では、web_research が、AIAvatarKit の Tool Call with Streaming Progress で、前置きの文「ちょっと調べてみるね。」を表情と身振りのタグを付けずに話す（Item 63） |
| relay | Claude への中継。Claude Code に、OpenCode の websearch と同じ Exa の MCP サーバー（https://mcp.exa.ai/mcp 。API キーなし）の web_search_exa と、Claude Code の WebFetch を渡す。Exa の接続を待たずに最初のターンを始め（CLAUDE_CODE_MCP_STARTUP_WAIT_MS=0）、接続できていなければ WARNING のログを出す。Claude Code が Web を調べ始めたら、OpenAI の function calling の tool_calls（web_research）で応答を終え、Claude Code の返答の generator を、AIAvatarKit が tool の結果を足して送る続きの要求まで保持する。tool_calls の前に、表情と身振りのタグを除いて 1 文字以上の文を流したかを、arguments の announced で api に知らせる（Item 63） |

CI とデプロイのスクリプトを自前で実装した理由と実測値は、[docs/delivery.md](docs/delivery.md) に書いている。

各文書の内容は次のとおりである。

| 文書 | 書いてあること |
|---|---|
| [docs/architecture.md](docs/architecture.md) | アプリとバックエンドのそれぞれで、既存の製品と自前の実装が受け持つ範囲。1 回の会話の流れ。決定事項とその理由。実機で最初に確認すること |
| [docs/roadmap.md](docs/roadmap.md) | 進め方の原則、フェーズの順序、進捗（進捗を書く表は、この文書の 1 つだけである） |
| [docs/delivery.md](docs/delivery.md) | アプリを TestFlight に、バックエンドを自宅のホストにデプロイする経路。シークレットの保管場所（1Password）。高速化の施策と実測値 |
| [docs/backend.md](docs/backend.md) | バックエンド（api と relay）の実装、実測値、ローカルでの確認方法 |
| [docs/development.md](docs/development.md) | ローカルマシンでの手順（シークレットの取得方法、Unity でコンパイルだけを確認する方法、デプロイのトリガー） |

| ディレクトリ | 置いているもの |
|---|---|
| [app/](app/) | Unity 6000.3.30f1 のプロジェクト（Built-in RP、iOS のみ、iOS 26.0 以上）。シーンは、CI の Unity がビルドのたびに生成し、コミットしない |
| [backend/](backend/) | バックエンドの compose、api、relay、キャラクター定義 |
| [tools/outfit/](tools/outfit/) | VRM に服を足す変換用の Unity プロジェクト（Item 60）。素材はリポジトリの外の作業用ディレクトリにコピーして使う |
| [deploy/host/](deploy/host/) | 自宅のバックエンド用ホストを作成するスクリプトと、ホストの中で main に追従するスクリプト |
| [.github/](.github/) | デプロイのワークフローと、その処理を実装したスクリプト |
| [secrets.op.env](secrets.op.env) | シークレットの参照（1Password の op:// だけで、値は書かない） |

ライブラリは、パッケージマネージャー（UPM、pip など）でインストールする。[app/Assets/ChatdollKit/](app/Assets/ChatdollKit/) だけは例外で、ソースをコピーして置いている。uezo/ChatdollKit が unitypackage でしか提供されておらず、UPM でインストールできないためである（コピーした範囲と除外したものは VENDOR.md に記載している）。

## 仕様

### 音声・会話

音声には Aniwaffle の Nagi を使う。音声認識は iOS 端末上の SpeechAnalyzer で行い、確定した文だけをバックエンドへ送る。LLM には、サブスクリプション（OAuth トークン）の Claude を使う。AIAvatarKit からは、自前の中継サーバーを介して、OpenAI 互換 API として呼び出す。会話履歴はバックエンドが保持し、再接続しても引き継ぐ。

マイクは常に有効にしておく。利用者が話しかけると、返答の再生と生成を停止して割り込める。返答は文ごとに受信し、文ごとに音声を合成して順に再生するため、全文がそろう前に話し始める。利用者の発話と返答は、吹き出しに表示する。

### 表示

ELF-MN1 が接続されていれば ELF-MN1 に立体表示し、接続されていなければ端末の画面に表示する。切り替えは自動で行う。

### アバター・表現

VRM モデル（VRM 0.x）は利用者が用意し、リポジトリには含めない。VRM は、ビルド時に素材リポジトリからインポートする。2〜3 体を、ビルド時に切り替えられる。VRMA は使わない。

表情と身振りは、LLM が返答に付けるタグ（`[face:Joy]` など）で指定し、ボーンを直接は制御しない。アバターごとに設定ファイルを用意し、そのモデルに固有の表情を使う。口の動きは、再生する音声に同期させる。待機中は、呼吸、まばたき、視線の動きを続ける。

### 開発・デプロイ

シークレットは 1Password に保管し、リポジトリには参照だけを書く。ネットワーク構成も、リポジトリには書かない。VRM、Sony 製の Unity プラグイン、試聴用の音声、VAD のモデル（silero-vad v6.2.1）、署名用の証明書は、非公開の素材リポジトリ（SrdCompanion-assets）に置き、ビルド時にだけインポートする。アプリは、main へのプッシュをきっかけに、TestFlight へデプロイされる（app/ か、ios-testflight が使うファイルを変更したプッシュだけ）。main にマージする前のブランチは、手動でワークフローをトリガーしてデプロイできる。バックエンドも、main へのプッシュをきっかけに、自宅のホストへデプロイされる（[docs/delivery.md](docs/delivery.md)）。MVP では、バックエンドを自宅の LAN 内からだけ利用する。利用者が自分のキーと VRM を用意すれば使える状態を目指す（ベストエフォート）。

## 開発方針

MVP は、互いに無関係なコアを同じ回に含めない単位で TestFlight にデプロイし、オーナーが実機で確認してから、次の機能を追加する。品質保証は自動化せず、単体テストも E2E テストも書かない。自動化するのはデプロイだけである。外観も実装も自作しない。既存のフレームワーク、ライブラリ、またはプラットフォームの提供元（Apple、Unity など）が用意している方法を、提供されているコンポーネントと既定の設定のまま使う（ルールの全文は [AGENTS.md](AGENTS.md) にある）。
