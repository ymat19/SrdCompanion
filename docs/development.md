# ローカルマシンでの手順

ローカルマシン（NixOS）で行う作業の手順をまとめる。デプロイの構成は [delivery.md](delivery.md) に、バックエンドをローカルで動かす手順は [backend.md](backend.md#ローカルで確認する手順) に記載している。

## 道具

ローカルマシンで使うツールとランタイムは、リポジトリ直下の [mise.toml](../mise.toml) にバージョンを固定して定義し、`mise exec -- <コマンド>` で実行する。ホームディレクトリやシステムには、ツールをインストールしない。初回は、チェックアウトごと（ワークツリーごと）に `mise trust` を 1 回実行する。ツールは、使うものだけを `mise install <ツール>` でインストールする（op は `mise install aqua:1password/cli`、sentry は `mise install node npm:sentry`）。引数なしの `mise install` は、mise.toml に定義したツールをすべてインストールするので、使わない。mise.toml の [settings] で exec_auto_install を無効にしているため、`mise exec` は未インストールのツールを自動でインストールせず、エラーで停止する。ruby を定義している目的は 2 つだけである。CI の ruby/setup-ruby にバージョンを読ませることと、fastlane の Gemfile.lock を再生成することである。ローカルでは、再生成するときにだけインストールする。ローカルマシンの mise は、ランタイムをソースからビルドする設定になっている。ただし、ローカルマシンには nix-ld があるので、mise.toml の [settings] で、node、python、ruby にはビルド済みのバイナリを使う設定にしている。`mise exec -- sh -c '...'` の中では、ローカルマシンに元からある uv、node、gh が先に見つかり、バージョンが食い違う。そのため、コマンドは `mise exec --` の直後に 1 つずつ指定して実行する。

mise で管理していないのは、Docker、git、Unity Hub と Unity エディタである。いずれも、ローカルマシンの NixOS の設定でインストールしている。Docker はデーモンを動かすため、システムの設定でしかインストールできない。Unity エディタは、Unity Hub が FHS 環境の中で管理する。nixpkgs にしか無く、一度しか使わないツールは、その場で `nix shell` を使えばよい。

ツールのバージョンは、次の表のファイルで決めている。表に無い、インストール済みのもののバージョンには依存しない。

| 対象 | 決めている所 |
|---|---|
| ローカルマシンのツール（op、sentry、node、python、uv、ruby、gh、jq、yq、shellcheck、actionlint、age） | [mise.toml](../mise.toml) |
| Unity エディタ（CI の unityci/editor のイメージもこれに従う） | [app/ProjectSettings/ProjectVersion.txt](../app/ProjectSettings/ProjectVersion.txt) |
| Unity のパッケージ（UniVRM、uLipSync など。git から取得するものはタグで指定する） | [app/Packages/manifest.json](../app/Packages/manifest.json) |
| バックエンドの Python パッケージ | [backend/requirements.txt](../backend/requirements.txt) |
| バックエンドのイメージの Python | [backend/Dockerfile](../backend/Dockerfile) |
| CI の fastlane | [Gemfile.lock](../Gemfile.lock)（`mise install ruby` のあと `mise exec -- bundle lock` で生成する） |
| CI の pyjwt と urllib3 | [.github/scripts/ios/asc-requirements.txt](../.github/scripts/ios/asc-requirements.txt) |
| CI でビルドする webrtc-audio-processing（AEC3） | [.github/scripts/ios/webrtc-apm.env](../.github/scripts/ios/webrtc-apm.env)（タグとコミットのハッシュ。ソースはリポジトリにコピーしない） |
| CI で取得する LiveKit WakeWord と、ONNX Runtime の Objective-C のバインディング | [.github/scripts/ios/wake-word.env](../.github/scripts/ios/wake-word.env)（タグとコミットのハッシュ。ソースはリポジトリにコピーしない） |
| CI のランナー、Xcode、Action、ccache | ワークフローと .github/scripts/ios/（一覧は [delivery.md](delivery.md#ci-のバージョンの固定)） |

## シークレットを読む

シークレットは、1Password の保管庫 SrdCompanion から op inject で取得する。[secrets.op.env](../secrets.op.env) に書かれた参照のうち、必要な名前だけを 1 回の実行でまとめて取得する。1Password のサービスアカウントには、アカウント全体で 1 日 1,000 回という読み書きの上限があり、op を 1 回実行するたびに数えられる。そのため、名前ごとに分けて取得しない。取得した値は、メモリ上の /run/user に置き、使い終えたら削除する。置き場所は、同じマシンで並行して動くワーカーごとに分ける（/run/user/<uid>/srdc-<ワーカーの名前>。共用の場所を 1 つにすると、あるワーカーが削除したときに、別のワーカーのシークレットも消える）。サービスアカウントのトークンは `~/.config/op/srdcompanion-service-account-token`（権限 600）にある。このファイルから環境変数に読み込んで渡し、コマンドの引数には書かない。

```sh
r=/run/user/$(id -u)/srdc-<ワーカーの名前>; install -d -m 700 $r; umask 077
grep -E '^(ANIWAFFLE_API_KEY|APP_TOKEN)=' secrets.op.env \
  | OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) \
    mise exec -- op inject > $r/secrets.env
# 使い終わったら
rm -r $r
```

`grep` に指定する名前は、そのとき必要なものに変える。取得したファイルは `NAME=値` の形式である。docker compose には、env_file の format: raw で渡す（値に含まれる `$` や引用符を解釈させないため。バックエンドの compose.yaml がこの指定になっている）。残りの回数は `mise exec -- op service-account ratelimit` で確認できる（この確認は、回数に数えられない）。

取得した値には、複数行にまたがるものがある（App Store Connect の API キー、SSH 鍵、Unity の .ulf など）。取得した出力を cut、grep、head、cat、sed などに通すと、2 行目以降がそのまま画面に表示される。どの名前を取得したかは、参照だけが書かれた secrets.op.env の左辺で確認する。取得した出力には、表示を伴うコマンドを使わない。値を確認したいときは、変数に格納したうえで、長さ・行数・ハッシュだけを見る。先頭や末尾の数文字も表示しない。

## Sentry を読む

アプリとバックエンドのログとエラーは、Sentry の組織 tmp-on に集約している。プロジェクトは、アプリが srdcompanion-app、バックエンドが srdcompanion-backend である。認証情報はローカルマシンの `~/.config/sentry/cli.db` にあり、再ログインせずに参照できる。

```sh
mise exec -- sentry issue list tmp-on/srdcompanion-app                  # エラーの一覧（SHORT ID が出る）
mise exec -- sentry issue view tmp-on/SRDCOMPANION-APP-1                # 1 件の詳細と最新のイベント
mise exec -- sentry log list tmp-on/srdcompanion-backend --limit 50     # ログ。-q 'severity:error' で絞る。log tail で流し続ける
```

### 実機で動いたかを読む

マイク、音声認識、声の出力、立体表示などは、実機でしか動作が分からない。アプリは、それぞれが動いた事実を、`[Health]` で始まる行でログに出す。次のコマンドは、ELF-MN1 をつなぐ iPad での結果、TestFlight で使えるビルドに含まれる変更のうち実機で動いたことを確認できていないもの、失敗したデプロイを表示する。期限切れにしたビルドは、使えるビルドに含めない。期限切れかどうかは、App Store Connect から 15 分ごとに読む（キーは 1Password から取得する）。Sentry の検索の結果が欠けているときと、App Store Connect を 1 時間読めないときは、集計せずに失敗する。

```sh
mise exec -- python -I .github/scripts/ios/device-health.py report
```

`--backend` にバックエンドの URL を付けると、このマシンからバックエンドに接続できるかも確認する。付けないと、バックエンドの障害は、オーナーが話して返答が出なかったあとにしか分からない。URL は、リポジトリに書かない（README の「開発・デプロイ」）。

オーナーに更新を依頼する前と、実機でしか動作が分からない変更を重ねる前に実行する。結果は、開発する側が原因を調べるために使い、オーナーへの返答には付けない。次のように扱う。

| 表示 | 意味 | 扱い |
|---|---|---|
| 動いていない | 最後の結果が、動いていないことを示す。アプリを開き直しても、動くまで消えない | 原因を調べる。表示された変更が原因なら、先に main から戻し、修正は戻したあとに行う |
| 新しい方式が動かず、前の方式で動いている | マイクが、RemoteIO ではなく AVAudioEngine で動いた | 同じ |
| 最後に開いたときは、マイクに音が入っていることを確認する前に閉じた | 前に動いた結果があっても、最後に開いたときのマイクの動作は分からない | マイクを未確認として扱う |
| 声が ELF-MN1 から出ていない | ELF-MN1 につないでいるのに、音声の経路が 1 分以上、iPad のスピーカーなどに変わっている。マイクが動いていて、会話できることもある | 声の経路を変えた処理を調べる |
| その前に n 回、動いていない | 同じビルドで、動いたときと動かなかったときがある | 直ったとみなさない |
| バックエンドに接続できない | このマシンからバックエンドに接続できない。アプリも返答を受け取れない。このマシンで名前が引けないだけなら表示しない。ネットワークが数十秒だけ切れることもあるので、もう一度実行して確認する | アプリの変更を戻さない。バックエンドのホスト、コンテナ、ネットワークを調べる |
| バックエンドに接続はできるが、返答を出せない | ホストには接続できるが、中のコンテナが止まっているか、設定が足りない | アプリの変更を戻さない。表示された理由に当たるコンテナを、ホストで調べる |
| バックエンドの起動時の確認が失敗した | バックエンドを起動したときの、Claude、Aniwaffle、Sentry の確認が失敗した。結果は、起動し直すまで変わらない。いま返答が動くかは分からない | 返答の結果と、バックエンドのログで判断する |
| 結果がまだ無い、未確認の変更 | 実機で使われていないか、使われたあとに変更した | 動いたとみなさず、直ったと書かない。オーナーには、更新してほしいときだけ、依頼として 1 回書く |
| 動いたと確認できない | スピーカーの音では、ELF-MN1 のマイクに、返答の声が十分な音量で届かなかった。音量が小さいときや、周囲がうるさいときにも出る。発話の受け渡しと発話の検出では、物音や長い発話を誤って数えた可能性がある（結果に文字数が出ない、古いビルドだけ） | 動いたとも、動いていないともみなさない |
| 内蔵マイク、ELF-MN1 以外の機器 | iPad で、ELF-MN1 のマイクを使わなかったときの結果。ELF-MN1 の結果とは別に集計する | 動いていなければ、原因を調べる |
| 信号の無い変更 | アプリの変更のうち、どの信号でも動作が分からないもの（家具、UI など） | 画面や動きを見て確認する |
| そのあとの n 回のデプロイは、失敗、取り消し、待ちか実行中 | 最後に成功したデプロイのあとの変更は、TestFlight に無い。待っているだけのときは、90 分たつと表示する | ios-testflight の run を調べる。直るまで、その変更をオーナーに案内しない |
| n は、期限切れにしたか処理中なので、TestFlight で使えない | デプロイは成功したが、オーナーは更新できない。そのビルドで加わった変更も使えない | その変更をオーナーに案内しない |
| 最後に開いてから、DeviceHealth の行が無い、途切れている。前面にいたまま、行が無い | アプリが固まったか、終了したか、iPad の電源かネットワークが切れたか、ログが送信されていない。同じビルドが前に動いていても表示する | 変更を戻さない。次の起動でも無ければ、ログの送信を調べる |

実機の機能を使うファイルを追加するときは、動いていることを示す信号を device-health.py に書く。書かないと、ブランチの device-health と、main の ios-testflight が失敗し、アップロードされない。CI が確認するのは書いてあることだけなので、信号が適切かはレビューで確認する。

### ELF-MN1 の接続の失敗を読む

SRD プラグイン v3.0.0.11040 の iOS 用ネイティブ（libsmall_srd_runtime.a）では、SrdXrInit が 6 と 8 を次の条件で返す。この条件は、逆アセンブルして読んだもので、Sony の文書には無い。プラグインのバージョンが変わったら、条件を読み直す。

| 値 | ネイティブの判定条件 |
|---|---|
| 6 | `[UIScreen screens].count < 2` |
| 8 | `[UIScreen screens][1].nativeBounds` が 1920x1080 でも 3840x2160 でもなく、かつ g_active_display_mode が空 |

SrdDisplaySwitch は、「[SRD] 接続の失敗の詳細」の行に、SrdScreenLog.mm が返す次の値を出力する。「[SRD] 接続した」の行にも、同じ UIScreen の値を出力する。

| 項目 | 内容 |
|---|---|
| この起動の接続 | この起動で OnSRDManagerReadyEvent を受けた回数。g_active_display_mode が空かは、アプリから読めないので、この回数で代える |
| UIScreen: count | 値を読んだ時点の `[UIScreen screens].count` |
| UIScreen の [ ] | 各 UIScreen の `nativeBounds`（`番号: 幅x高さ`）と、`current`（`currentMode.size`）、`preferred`（`preferredMode.size`）、`available`（`availableModes` の各 size。同じ size は 1 つにまとめる） |
| 試行中の通知 | 試行の開始（SrdScreen_BeginAttempt）から値を読むまでに受けた UIScreenDidConnectNotification、UIScreenDidDisconnectNotification、UIScreenModeDidChangeNotification と、試行の開始からのミリ秒 |

Sentry で「[SRD] 接続の失敗の詳細」を検索する。ビルド 392 と同じ経路（開始から約 130 ms で「Unknown error has occurred.」、知らされたエラーなし）の行について、上から順に当てはめる。

| # | ログの値 | 結論 |
|---|---|---|
| 1 | 試行中の通知が 1 件以上ある | 確定できない。SrdXrInit が読んだ時点の値が、出力した値と違う可能性がある。通知の時刻を、「Unknown error has occurred.」の時刻と比べる |
| 2 | UIScreen の count が 2 未満 | 6 |
| 3 | この起動の接続が 0 回で、画面 1 の nativeBounds が 1920x1080 でも 3840x2160 でもない | 8 |
| 4 | この起動の接続が 1 回以上で、画面 1 の nativeBounds が 1920x1080 でも 3840x2160 でもない | 確定できない。g_active_display_mode が空かを、アプリから読めないため |
| 5 | 1〜4 のどれにも当たらない | 6 でも 8 でもない。2、5、platform_SrdXrInit の失敗を、逆アセンブルで読み直す |

3 に当たり、`available` に 1920x1080 があって `current` がそれ以外なら、接続の前に `UIScreen.currentMode` を 1920x1080 のモードにすれば 8 を避けられる可能性がある（推測）。`available` に 1920x1080 が無ければ、リトライでは直らない。

ビルド 591（3 回）と 797（6 回）の失敗は、`available` が 1280x800 までの 6 つだけだった。成功した 64 回は、どれも 3840x2160 を含む 17 のモードを返している。原因は分かっていない。SrdDisplaySwitch は、この失敗のたびに、つながるまでに最大 6 回、画面のモードを別のものに替えて戻し（「モードを選び直す」の行）、4 回続いたらケーブルの挿し直しを知らせる。挿し直すと、画面の増減の知らせから自動でつなぐ。モードの選び直しで直るかは、実機で確認していない。「モードを選び直す」の行のあとに、「機器の台数: 0」を挟まずに「[SRD] 接続した」があれば、効いた可能性がある。そのときは、「低い解像度から直ってつながった」の行の「Unity の描画」が UIScreen の値と同じかを確かめる。違えば、Unity が古い解像度で描いている。

失敗のあと、SrdDisplaySwitch は ConnectAsync を最大 6 回呼び直す。この処理（4c689bb）を含む最初のビルドは、main 500ce52 のビルド 445 である。リトライの行は、次のとおり読む。

「ログの行」の欄は、ビルド 446 より後のビルドが出力する文字列である。ビルド 445 と 446 は、この欄の「リトライ」を、「再」と「試行」をつないだ 3 文字の語で出力する。Sentry で、ビルド 445 と 446 の行もあわせて検索するときは、「ビルド 445 以降の行を検索する文字列」の欄の文字列で検索する。この欄の文字列は、「リトライ」を含まないので、どちらの文字列にも一致する。

| ログの行 | ビルド 445 以降の行を検索する文字列 | 意味 |
|---|---|---|
| LogWarning「ELF-MN1 の画面が見えているのに、つなげなかった。n 秒後にリトライ k/6」 | 「つなげなかった。」 | 失敗した。n 秒後に k 回目のリトライをする |
| 「接続を始める（リトライ k/6（前の失敗から n 秒）…）」 | 「（前の失敗から」 | k 回目のリトライを始めた |
| 「接続を始める（リトライ k/6 …）」のあとの「[SRD] 接続した」 | 「（前の失敗から」のあとの「[SRD] 接続した」 | k 回目のリトライでつながった。失敗の原因は時間で消えた。失敗の行と「接続した」の行の UIScreen の値を比べると、何が変わったかが分かる |
| LogError「リトライ 6 回でも、つなげなかった」 | 「回でも、つなげなかった」 | 最初の失敗から約 63 秒、原因が消えなかった。オーナーが起動し直すか、ELF-MN1 を挿し直すまで、つながらない |
| LogError「ELF-MN1 の画面が見えているのに、つなげなかった」（「リトライ」が付かない） | 「見えているのに、つなげなかった（」 | リトライの対象にならなかった失敗。試行の間にプラグインが ERROR_DEVICE_NOT_FOUND 以外のエラーを知らせた（「この試行の間に知らされたエラー」が「なし」と ERROR_DEVICE_NOT_FOUND 以外）か、失敗の直後に台数が 0 か画面が 2 未満だった。ERROR_DEVICE_NOT_FOUND の失敗は、LogWarning「接続の途中で ELF-MN1 の画面が消えたので、つなげなかった」になる |

プラグインがエラーを知らせた失敗は、リトライしない。ERROR_DEVICE_NOT_FOUND は、画面が戻れば onDisplaysUpdated で試すためである。ERROR_NOT_ALLOW_USB_CONNECTION を知らせる経路は、SRD プラグイン v3.0.0.11040 の iOS では次の 2 つある。

| 経路 | 条件 | 失敗までの時間 |
|---|---|---|
| SRDMobileWindowController.SelectSRDisplay | SelectDevice は成功したが、5 秒待っても機器の状態が DEVICE_READY にならない | 約 5 秒 |
| SRDSession.CreateSession（SRDManagerBase.Init から SRDSessionHandler.AllocateSession を経て呼ばれる） | CreateSessionWithSelectedDevice が SUCCESS と ERROR_SESSION_CREATED 以外を返す。続けて、Init が「Failed to allocate session」を出す | 待ちは無い |

知らせは同じ値なので、アプリは経路を区別できない。Sony のモバイルのサンプル（AppController.cs）も、経路を区別せずに利用者の許可が要る失敗（"USB permission denied"）として扱っている。そのため、どちらの経路もリトライしない。1 つ目の経路は、1 回ごとにマネージャーを 5 秒有効にする（端末の画面に SRD のカメラが描く）。ログでは、「接続の失敗の詳細」の「ConnectAsync に n 秒」と、「Failed to allocate session」の有無で、2 つを見分ける。

1 の結論は、次の前提（仮説）に依る。UIKit は、`[UIScreen screens]` と `nativeBounds` の変更を、メインスレッドで通知と同じ順序で反映する。iOS の Unity では、C# の TryConnect、プラグインの SelectDevice、UIScreen の通知は、すべてメインスレッドで動く。この前提は、Apple の文書では確認していない。

#### 機種の情報を読めなかったプロセス（Item 68）

SRD プラグイン v3.0.0.11040 の `SRDSession.LoadDeviceModel` は、`SRDCorePlugin.GetDeviceInfo` が失敗すると、結果コードを出さずに `Failed to load device model.` だけを LogError に出す。この失敗のあと、同じプロセスでは、リトライしても、ケーブルを抜き差ししても、立体表示に戻らない。理由は次のとおりである（プラグインのソースで確認した）。

| ステップ | コード | 動作 |
|---|---|---|
| 1 | `SRDMobileRuntimeAdapter.CreateSessionWithSelectedDevice` | static の `_activeSectionId` が -1 でなければ、`SrdXrOpen` を呼ばずに同じ ID を返す |
| 2 | `SRDSession.CreateSession` → `FindSession` | static の `_srdSessions` から、既存の SRDSession（`_deviceModel` が Unknown）を返す |
| 3 | `SRDSession.WaitForRunningState` | `IsRunning()` が true のままなので、`LoadDeviceModel` を呼び直さない |
| 4 | `SRDManagerBase.StartConnection` | `GetCompatibleDevices().Contains(Unknown)` が false なので、毎回失敗する |
| 5 | `SRDMobileRuntimeAdapter.DestroySession` | `_activeSectionId` を -1 に戻す唯一の処理。公開の API からは `SRDManagerBase.Disconnect` だけが呼ぶが、Disconnect は `IsConnectionActive` が false なら何もしない |

そのため、SrdDisplaySwitch は、この文字列を検出したら、そのプロセスでは接続しない。検出の行と、そのあとの行は次のとおりである。

| ログの行 | 意味 |
|---|---|
| LogError「[SRD] ELF-MN1 の機種の情報を読めなかった。このプロセスでは接続しない（アプリの開きなおしが必要）」 | 検出した。この試行の「[SRD] 接続の失敗の詳細」の行は、続けて出る |
| 「[CompanionScreen] ELF-MN1 に接続できないことを、UIAlertController で知らせた」 | 利用者に、アプリの開きなおしを知らせた |
| 「[SRD] ELF-MN1 の機種の情報を読めなかったプロセスなので、接続しない（きっかけ）」 | 検出のあとに、画面の増減、機器の台数の知らせ、前面に戻ったことで試行しようとした |
| 「[SRD] ネイティブのログ: 時刻 sender 本文」 | 試行の開始から検出までに、このプロセスの統合ログに出たエントリー（下の条件で絞ったもの）。libsmall_srd_runtime.a の NSLog（`SendCommandAndWait `、`Timeout waiting for data` など）を、ここで読む |
| 「[SRD] ネイティブのログの転記: 読んだ n 件、転記 k 件、subsystem あり a 件、Unity の行 b 件（範囲）、読み出しに t ms」 | 転記の件数。k が 0 で b が 1 以上なら、NSLog のエントリーの `formatString` も `%{public}@` で、下の条件 2 で除外された可能性がある |
| 「[SRD] ネイティブのログを読めなかった（…）」 | `OSLogStore` を開けなかったか、エントリーを列挙できなかった。NSError を付ける |

SrdNativeLog.mm は、次の 2 つを両方満たすエントリーだけを転記する。会話の本文と認識した文を Sentry に送らないためである（[delivery.md](delivery.md#ログ収集) の「送信しないもの」）。

| # | 条件 | 除外するもの |
|---|---|---|
| 1 | `subsystem` が空 | SrdSpeech.swift の os.Logger（`com.ymat19.srdcompanion`。認識した文を含む）と、subsystem を付けて出す Apple のフレームワークのログ |
| 2 | `formatString` が `%{public}@` ではない | Unity の Debug.Log の行。Unity 6000.3.30f1 の Trampoline（UnityAppController.mm の `LogToNSLogHandler`）は、デバッガが接続されていないとき、すべての Debug.Log を `os_log_with_type(OS_LOG_DEFAULT, OS_LOG_TYPE_DEFAULT, "%{public}@", …)` で出す。ChatdollKit の返答の文と context_id を含みうるうえに、接頭辞を付けると SentryFilter の StartsWith に一致しなくなる |

次の 2 つは、バージョンを上げたら読み直す。SRD プラグインを上げたら、`SRDSession.LoadDeviceModel` の文字列を読み直す。変わると検出できず、リトライに戻る。Unity を上げたら、Trampoline の `LogToNSLogHandler` の書式を読み直す。変わると、条件 2 が Unity の行を除外できなくなる。

### ミュートの原因を読む

App UI 2.3.3 の Pressable は、次の 2 つの経路でだけ clicked を呼ぶ（Runtime/UI/Manipulators/Pressable.cs の OnPointerUp と OnKeyUp）。1 つ目は、ボタンが捕捉したポインターの PointerUp が、ボタンの中で起きたときである。2 つ目は、ボタンにフォーカスがある状態で、Return、KeypadEnter、Space の KeyUp が届いたときである。KeyUp の経路は、先に KeyDown があったかを見ない。

CompanionScreen は、ミュートのボタンで起きた入力のイベントを、「[CompanionScreen] ミュートのボタンの」で始まる行に出力する（Item 58）。

| 行 | 出力する値 |
|---|---|
| clicked | clicked を呼んだイベントのクラス（PointerUpEvent か KeyUpEvent）、変更後のミュート、ELF-MN1 の接続、下の Pointer か Key の値、下の共通の値 |
| PointerDown、PointerUp、PointerCancel | pointerId、pointerType、position、localPosition、clickCount、pressure、radius、前回の PointerDown からの経過、下の共通の値 |
| KeyDown、KeyUp | Return、KeypadEnter、Space（App UI の KeyCodeExtensions.IsSubmitType）のときだけ、keyCode と modifiers。ほかのキーは「submit 以外のキー」とだけ出し、keyCode も character も出さない（ボタンにフォーカスが残っている間に外部のキーボードで打ったキーが Sentry に送られるため） |
| FocusIn、FocusOut | 前回の PointerDown からの経過（この起動で無ければ「この起動で PointerDown なし」） |
| 共通の値 | Input.touchCount と各 touch（fingerId、phase、画面の座標、Panel の座標、radius、type、tapCount）、Screen の大きさ、ボタンの worldBound、Display.displays の active、realtimeSinceStartup |

Input.touches の position は、画面のピクセルで、原点が左下である。PointerEvent の position は、Panel の座標で、原点が左上である。touch の「Panel」の値は、y を Screen.height から引いてから RuntimePanelUtils.ScreenToPanel で換算した値である。PointerEvent の position と比べるときは、この値を使う。

| ログ | 判断 |
|---|---|
| PointerDown と、クラスが PointerUpEvent の clicked がある。position が touch の Panel の座標と一致する | タッチによる操作。利用者のタップか、意図しない接触（ELF-MN1 のケーブルを挿すときの指や手のひら）か、iOS が送った実体の無いタッチである。下の 2 行で推定する |
| 上のうち、Input.touchCount が 2 以上か、radius が大きいか、PointerDown から PointerUp までが短い | 意図しない接触の可能性が高い（推定） |
| 上のうち、PointerDown から PointerUp までが 50〜500 ms で、touch が 1 つ | 利用者のタップの可能性が高い（推定） |
| PointerUp の position が touch の Panel の座標と一致しない。または、PointerDown と PointerUp の間で Screen の大きさが変わった | 座標の換算のずれ（画面の Activate の間） |
| PointerDown と PointerUp の間で、ボタンの worldBound が変わった（Screen の大きさは変わらない） | レイアウトの変化（ELF-MN1 の接続で OnDisplayConnectionChanged がレイアウトを切り替えたときや、アプリの起動直後）。PointerUp の position が、移動したあとのボタンの中にあれば、clicked になる |
| クラスが KeyUpEvent の clicked | 機器が送ったキー（Return、KeypadEnter、Space のどれかを keyCode で出す） |
| PointerDown の時点で Input.touchCount が 0 で、pointerType が mouse | タッチ以外のポインターの機器による入力 |

推定の行の値（50〜500 ms、「radius が大きい」「短い」）は、出典の無い仮説である。実機のログで、利用者が意図して押したときの値を集めてから決める。iOS が送った実体の無いタッチは、Input.touches に入ると考えられる。UI Toolkit は Input の touch から PointerEvent を作るためである（Unity 6000.3.30f1 の UIElementsModule.dll にある DefaultEventSystem の ProcessTouchEvents、GetTouch の名前から推定した。逆コンパイルはしていない）。そのため、このログでは、実体の無いタッチを、利用者のタップと意図しない接触から区別できない。

## Unity で確認する

エディタのログ（-logFile の出力）には、ログインしたメールアドレス、アクセストークンの先頭、シリアル、マシンの ID が出力される。そのため、読むときは必ず `grep -av -iE 'logged in|token|serial|password|licens|machine|@' <ログ> | grep -aE '<見たい語>'` の形式で、認証に関わる行を除外してから読む。これ以外の方法（cat、tail、less、認証の行を除外しない grep）では読まない。

C# を変更したら、CI を実行する前に、ローカルマシンの Unity 6000.3.30f1（プロジェクトと同じバージョン）で確認する。確認には app/ のコピーを使う。ローカルで確認できるのは、次の 4 つである。1 つ目はコンパイル。2 つ目はエディタスクリプト（ProjectConfig、SentryConfig、AnimatorBuilder、SceneBuilder）。3 つ目は iOS 向け Xcode プロジェクトのエクスポート（`#if UNITY_IOS` 内のコンパイルと、SRD プラグインのビルド処理を含む）。4 つ目はエディタの再生モードでの動作（アバターが立つこと、POST /chat から音声の再生を経て音声認識に戻ること）。Swift プラグインのコンパイルと、実機での動作（音声認識、ELF-MN1 への表示）は、CI での Xcode のビルドと TestFlight でしか確認できない。

ローカルでの確認では、音を出さない（オーナーが同じマシンで作業しているため）。再生モードに入る前に、確認用のスクリプトで `EditorUtility.audioMasterMute = true` と `AudioListener.volume = 0` を設定する。実行中は、`pactl list sink-inputs` に Unity のストリームが現れないことを確認する。

6000.3.30f1 と iOS Build Support は、Unity Hub のコマンドラインでインストール済みである。インストール先は ~/Unity/Hub/Editor/6000.3.30f1 で、サイズは 9.6GB である。削除するときは、このディレクトリを削除する。

```sh
unityhub -- --headless install --version 6000.3.30f1 --changeset 2fdaaa454674 --module ios
```

NixOS でエディタを直接実行すると、ライセンスクライアントが libicu を見つけられずに異常終了する。そのため、Unity Hub の FHS 環境の中で実行する。ライセンスには、ローカルにある既存のものを使える。素材（VRM、待機アニメーション、SRD プラグインの tarball）は、CI と同じ assets.sh を使い、作業用のコピーにだけコピーする。SRD プラグインは app/Packages/manifest.json の file: 指定で参照している。そのため、素材をコピーする前の作業用コピーでは、パッケージを解決できない。

```sh
fhs=$(sed -n 's/.*"\(\/nix\/store\/[^"]*unityhub-fhs-env\)".*/\1/p' "$(readlink -f "$(command -v unityhub)")")
unity=~/Unity/Hub/Editor/6000.3.30f1/Editor/Unity
rsync -a --exclude Library --exclude fastlane app/ <作業用>/app/
mkdir -p <作業用>/fetch/.github/scripts <作業用>/fetch/tmp
cp -r .github/scripts/ios <作業用>/fetch/.github/scripts/ && ln -s <作業用>/app <作業用>/fetch/app
(cd <作業用>/fetch && RUNNER_TEMP=$PWD/tmp ASSETS_REPO=https://github.com/ymat19/SrdCompanion-assets.git \
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=credential.helper GIT_CONFIG_VALUE_0='!gh auth git-credential' \
  bash .github/scripts/ios/assets.sh fetch IMERIS)
```

コンパイルだけを確認するときは、次のようにエディタを開いて閉じる。ログに `error CS` が 0 件なら、コンパイルは成功している。

```sh
nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit -buildTarget iOS \
  -projectPath <作業用>/app -logFile <作業用>/compile.log
```

iOS のエクスポートでは、CI の export ジョブと同じ BuildIOS.Build を実行する。DSN には名前解決できないダミーの値を、バックエンドの URL とトークンにもダミーの値を設定し、どこにも通信しないようにする。Library が無い状態から約 3 分で、<作業用>/xcode に Xcode プロジェクトが生成される。エクスポートの間は、/home の空き容量が約 3GB 減る。

```sh
BUILD_NUMBER=0 AVATAR_NAME=IMERIS BUNDLE_ID=com.ymat19.srdcompanion TEAM_ID=GQS8X89U4M \
  XCODE_PROJECT_DIR=<作業用>/xcode SENTRY_DSN_APP=https://public@sentry.invalid/1 \
  BACKEND_URL=http://127.0.0.1:8000 APP_TOKEN=dummy \
  nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit -buildTarget iOS \
  -projectPath <作業用>/app -logFile <作業用>/ios.log -executeMethod SrdCompanion.Editor.BuildIOS.Build
```

ローカルでの確認では、Unity に音を出させない（オーナーが同じマシンで作業しているため）。一時的なランタイムスクリプトで、再生モードに入った時点で `AudioListener.volume = 0` を設定する（AudioSource の再生と uLipSync は、音量が 0 でも動作する）。

動作は、エディタの再生モードで確認する。SRD プラグインは、エクスポートの対象を Windows 64 ビット、Android、iOS に限定しており（それ以外は BuildFailedException で停止する）、Linux の実行ファイルはエクスポートできない。一時的なエディタスクリプトをコピーの中に置き（リポジトリには置かない）、SceneBuilder でシーンを生成して開き、`EditorApplication.EnterPlaymode()` で再生モードに入る。会話を確認する場合は、[backend.md](backend.md#ローカルで確認する手順) の手順でローカルにバックエンドを起動し、シーンに設定するバックエンドの URL を http://127.0.0.1:8000 にする。再生モードでは、一時的なコンポーネントが次の処理を行う。まず、Swift が送るものと同じ turn のイベントを SpeechAnalyzerListener に追加する。次に、ReadPixels で画面のスクリーンショットを取得する。最後に、`EditorApplication.Exit(0)` でエディタを終了する。エディタは、Xvfb 上で描画を有効にして実行する（-batchmode を付けない）。Unity Hub の FHS 環境には libXi が無いので、nixpkgs の libXi を LD_LIBRARY_PATH に追加する（`^out` で本体の出力だけを取得する）。

```sh
xi=$(nix build --no-link --print-out-paths 'nixpkgs#xorg.libXi^out')
nix shell nixpkgs#xvfb-run -c xvfb-run -a -s "-screen 0 1280x1600x24" "$fhs" sh -c \
  "export LD_LIBRARY_PATH=$xi/lib:\$LD_LIBRARY_PATH; $unity -projectPath <作業用>/app -logFile <作業用>/editor.log -executeMethod <一時的なクラス>.<メソッド>"
```

ローカルでの確認では、音を出さない（オーナーが同じマシンで作業しているため）。エディタの実行時は、上の `sh -c` の中に `export PULSE_SERVER=unix:/nonexistent` も追加し、オーディオの出力先を存在しないパスに向ける（システムのオーディオ設定は変更しない）。実行中は、`pactl list sink-inputs` に Unity のストリームが無いことを確認する。

エディタは、起動直後（ライセンス確認の直後）に、エディタ自身の「Licensing async」スレッドが SIGSEGV で異常終了することがある（2026-12-14 に 4 回発生した。coredumpctl のスタックでは、いずれも UnityEditorCoreStats::OnLicenseUpdated から呼ばれた ILicensing::GetLicenseKind が、null を参照している）。このとき、-logFile のログはライセンスの節で終わっている。実行し直すと成功する。後で原因を調査できるよう、-logFile は実行ごとに時刻付きの別名にして上書きを避け、異常終了したときは `coredumpctl info` のスタックも保存する。

エディタを Linux で再生モードにすると、SRD プラグインの「Fall back to 'iOS' ?」のダイアログが出て、エディタが止まる。起動の直後と、アセンブリの再読み込みのあとに出るので、そのたびに、xdotool で「No」を押す（Xvfb の 1600×1200 では (568, 101)）。

エディタの再生モードには、実機と異なる点が 3 つある。1 つ目は、アバターの VRM の読み込みに約 50 秒かかることである。アバターが表示されるのを待ってから確認する。2 つ目は、SRD プラグインのエディタ用ウィンドウの処理が、Linux のエディタでは NullReferenceException になることである。このとき SRD プラグインのマネージャーが自身を停止しないため、SRD のプレハブのカメラがゲームビューに描画する。その結果、取得したスクリーンショットは、端末の画面と一致しない。3 つ目は、画面に表示されるエラーの行に、エディタの検索インデックス（QuickSearch）の ArgumentOutOfRangeException が出ることがある点である。これはアプリとは関係がない。

作業用のコピーとエクスポートの出力はサイズが大きい（Library と Xcode プロジェクトで約 3GB）ので、確認が終わったら削除する。ローカルで実行したエディタは、ホームディレクトリの ~/.config/unity3d/ymat19（プロジェクトの companyName と同じ名前）に、プロジェクトごとの設定と、Sentry に送れなかったログの保存先を作成する。これも削除する。バージョンが異なるエディタで開いた場合と同様に、作業用コピーの ProjectSettings に生じた差分は、リポジトリに反映しない。

### 日課を縮めて確認する

会話の無い間の過ごし方（AvatarRoutine。Item 74、Item 82）は、ふだんのアクティビティが 2.5〜120 分、ポモドーロが 25 分の集中と 5 分の休憩なので、そのままでは再生モードで確認できない。確認用の一時的なエディタスクリプトで、SceneBuilder.Build のあと、シーンを保存する前に、`SrdCompanion.Editor.RoutineCheck.Shorten(<秒>)`（ふだんのアクティビティの長さを、どれもこの秒にする）と `RoutineCheck.ShortenPomodoro(<秒>)`（ポモドーロの 1 分をこの秒で数える。1 なら、集中 25 秒、休憩 5 秒、長い休憩 20 秒）を呼ぶ。アプリに設定の項目は足さない。会話の無い間を待たずに AIAvatar を Sleep のモードにするには、一時的なコンポーネントが、リフレクションで AIAvatar の modeTimer を 0 に近い値にする。再生モードの PlayerPrefs には、前の実行の位置が残るので、確認の初めに PlayerPrefs.DeleteKey で消す（キーは AvatarRoutine.cs の定数）。ポモドーロは、一時的なコンポーネントが `AvatarRoutine.TogglePomodoro` を呼んで始め、終える（メニューの項目と同じ）。

服のギミック（OutfitGimmicks。Item 81）の肩紐は、服を着てから 15〜20 分後にずれる。確認用の一時的なエディタスクリプトで、SceneBuilder.Build のあとに `SrdCompanion.Editor.RoutineCheck.ShortenGimmicks(<倍率>)` を呼び、その時間に倍率をかける（0.02 なら 18〜24 秒）。ニーハイのずれは、日課の sleep が Outro に入ったときに起きる。どちらも、利用者が話し始めたとき（AIAvatar の Mode が Sleep を出るか、Conversation に入る）に戻る。ブレンドシェイプの重みは、SkinnedMeshRenderer.GetBlendShapeWeight で読める。

服のスイッチ（OutfitToggles。Item 81）は、服装の設定の画面（Tray）の Toggle で切り替える。確認用の一時的なコンポーネントが、`CompanionScreen` の `OpenOutfits` をリフレクションで呼んで Tray を開き、画面の Toggle の value を変えて、ブレンドシェイプの重みとメッシュの表示（SkinnedMeshRenderer.GetBlendShapeWeight、Renderer.enabled）を読む。画面のスクリーンショットは、`ScreenCapture.CaptureScreenshotAsTexture` で撮る（Xvfb は 1280×1600 にすると縦長になる）。状態の変化は、ログの `[OutfitToggles]` に出る。

自発的な発話（ProactiveSpeech。Item 79）は、既定では 120〜240 秒の無音で話し、600〜1200 秒話しかけないと短い間隔の発話が止まり、60〜120 分ごとに長い間隔の発話をして、22:00〜8:00 は長い間隔の発話をしない。確認用の一時的なエディタスクリプトで、SceneBuilder.Build のあとに `SrdCompanion.Editor.RoutineCheck.ShortenProactive(<interval の秒>, <sleepAfter の秒>, <長い間隔の秒>)` を呼び、縮める（最小値と最大値を同じ秒にし、話さない時間帯を無効にする）。話さない時間帯は、SerializedObject で quietStartHour と quietEndHour を現在の時刻をはさむ値にして確認できる。人の検出は、一時的なコンポーネントが、リフレクションで SRDManagerBase の `_isConnectionActive` を true にして接続したことにし、`OnFaceTrackStateEvent.Invoke(true)` を毎フレーム呼んで顔の追跡を模擬して確認できる。利用者の発話は、一時的なコンポーネントが、リフレクションで SpeechAnalyzerListener の静的フィールド `events` に、`kind = "partial"`、`text` が空でない SrdSpeechEvent を追加して作る。バックエンドは、relay の代わりに OpenAI 互換のスタブを置き、Aniwaffle の URL をスタブに向けたコピーの server.py で起動する。

## 服装の変換

アプリの「服装」のメニュー（Item 60）は、素材リポジトリの vrm/IMERIS_outfits.vrm を使う。この VRM は、vrm/IMERIS.vrm に、outfits/IMERIS_maid.unitypackage のメイド服と、outfits/relax_RoomWear_IMERIS.unitypackage のルームウェア（Item 81）を着せた VRM 0.x で、3 着（ホワイトコスチューム、メイド服、ルームウェア）を含む。ルームウェアは、グレー、ホワイト、ブラックの 3 色を、メッシュごとに複製して含める。tools/outfit の変換用の Unity プロジェクトで作る。vrm/IMERIS.vrm を差し替えたら、この手順で変換し直し、vrm/IMERIS_outfits.vrm と vrm/IMERIS_outfits.source を置き直す。

| ステップ | 実行するもの | 処理 |
|---|---|---|
| 1 | tools/outfit/setup.sh | 作業用ディレクトリに変換用プロジェクトをコピーし、VRM と FBX を Assets/Local にコピーする。Modular Avatar と NDMF を、vrc-get で vpm-manifest.json のバージョンにインストールする |
| 2 | Unity の -importPackage | メイド服、relax_RoomWear_Material.unitypackage、relax_RoomWear_IMERIS.unitypackage の順にインポートする（プレハブがマテリアルを参照するので、マテリアルを先にする）。-importPackage は 1 回の実行に 1 つしか効かないので、3 回に分ける |
| 3 | OutfitConvert.Prepare | UniVRM で VRM のプレハブを作り、メイド服とルームウェアのプレハブを子に置き、それぞれに Modular Avatar の Setup Outfit をかけたシーンを保存する |
| 4 | OutfitConvert.OpenLilToonInspector と xdotool | Xvfb の中で開いた Unity Editor で、lilToon の「MToon(VRM)に変換」と、保存先のダイアログの「保存」を押す。メイド服、gray、white、black、_glass の 5 つのマテリアルを、`-outfitMaterial <マテリアルのパス>` で 1 つずつ変換する |
| 5 | OutfitConvert.Build | ルームウェアから VRChat 用の物（肩紐とニーハイの掴む点、Constraint、スマートフォン、AudioSource、Modular Avatar のメニューとアニメーター）を消し、服のスイッチ（Item 81）が使う物（Group の下の PantsL01〜06、PantsR01〜06。ほかの掴む点も残るが、アプリは使わない）と、短パンおろし用のインスタンス（Pants_IMERIS。PantsDown_* と pants_down に名前を替え、非表示を解く）を残し、gray のメッシュを white と black のマテリアルで複製し、マテリアルを MToon に置き換え（lilToon の変換が持ち越せないマットキャップのマスクがある物は、マットキャップを外す）、リボンに VRMSpringBone を付け（腰から垂れる帯の Maidribbon_B2 だけ、m_gravityPower を 1.0 にする。メイド服のプレハブの PhysBone は重力 0 で、寝ている間に帯が突き出たため。Item 75 の e2685 でオーナーが了承した）、ルームウェアの揺れもの 3 個（bone_ribbon1、cardigan_root1、necklace1）にも VRMSpringBone を既定値で付け、NDMF の Manual bake のあと、UniVRM で VRM 0.x にエクスポートする。エクスポートでは、メイド服のプレハブが設定したブレンドシェイプの重み（M_main の breast_big 100 など）のまま、メッシュを固定する。ルームウェアの肩紐（innna_.himo_L）とニーハイ（socks_.zurashi）のブレンドシェイプは、アプリが動かすので、固定せず残る |

変換した MToon の見た目は、lilToon の元のマテリアルと、同じシーン、同じライト（シーンの既定の Directional Light）で描いて比べる。変換用のプロジェクトで、アバターのプレハブとルームウェアのプレハブを置き、lilToon の gray.mat と、変換した gray_mtoon.mat を、Camera.Render で描いて、画像の差（平均二乗誤差）と白（250 以上）の割合を出す。ルームウェアでは、リム（縁の光）が白飛びの原因だったので、IMERIS.json の materials の adjustRim、rimColorScale、rimFresnelPower で、リムの強さとべき乗を調整している（強さ 0.5、べき乗 9。誤差は 4.505 から 2.387、白の割合は 2.30% から 1.83%。lilToon は 1.79%）。影の色（ShadeColor）も、MToon が環境光を足して上限に張り付くので、adjustShade と shadeColorScale で倍率をかけている（gray と white は 0.5、black は 0.6）。掃引は、環境光が入る再生モードで行い、変換用のプロジェクトに置いた一時的な MonoBehaviour が、同じシーンの lilToon の絵との誤差を、倍率ごとに出す（Unity の非同期のシェーダーのコンパイルの間は、絵がシアンになるので、ShaderUtil.allowAsyncCompilation を false にする）。

素材は、リポジトリの外の作業用ディレクトリにコピーする。vrm/IMERIS.vrm、outfits/IMERIS_maid.unitypackage、outfits/relax_RoomWear_Material.unitypackage、outfits/relax_RoomWear_IMERIS.unitypackage は素材リポジトリから取得し、IMERIS.fbx は購入した IMERIS_ver1.05.zip から取り出す。Unity の実行は、すべて Xvfb の中で行う（バッチモードでも、Unity Editor の GTK が X のディスプレイを開く。DISPLAY が無いと「Error opening default X display」で終了する）。オーナーのデスクトップ（Wayland）に Unity Editor のウィンドウを開かないよう、WAYLAND_DISPLAY を外す。$fhs と $xi は「Unity で確認する」と同じである。

```sh
bash tools/outfit/setup.sh <作業用>/proj <IMERIS.vrm> <IMERIS.fbx>
nix shell nixpkgs#xorg.xorgserver nixpkgs#xdotool nixpkgs#imagemagick -c Xvfb :99 -screen 0 1600x1200x24 -nolisten tcp &
run() {
  env -u WAYLAND_DISPLAY DISPLAY=:99 PULSE_SERVER=unix:/nonexistent nice -n 19 taskset -c 0-3 \
    systemd-run --user --scope -q -p MemoryMax=8G -p MemorySwapMax=0 "$fhs" sh -c \
    "export LD_LIBRARY_PATH=$xi/lib:\$LD_LIBRARY_PATH; exec ~/Unity/Hub/Editor/6000.3.30f1/Editor/Unity -projectPath <作業用>/proj $*"
}
run -batchmode -quit -importPackage <IMERIS_maid.unitypackage> -logFile <作業用>/import.log
run -batchmode -executeMethod SrdCompanion.OutfitTools.OutfitConvert.Prepare -logFile <作業用>/prepare.log
run -executeMethod SrdCompanion.OutfitTools.OutfitConvert.OpenLilToonInspector -logFile <作業用>/liltoon.log
```

ステップ 4 では、OpenLilToonInspector が lilToon のマテリアルの Inspector だけを、1600×1200 のウィンドウに描く。マテリアルごとに実行し直す（直前の Unity Editor が終了してから実行する。プロジェクトのロックが残っていると、すぐ終了する）。_glass だけは、テクスチャが無いので、「メインカラーをベイクしますか?」の確認（「はい」を押す）と、ベイクしたテクスチャの保存先のダイアログ（「保存」を押す）が、続けて出る。ログに「[Outfit] lilToon の Inspector を描いた」が出たら、次の順に操作する。座標は、2026-12-17 に lilToon 2.4.1 で読んだ値である。lilToon のバージョンが変わったら、スクリーンショットで読み直す。

| 順 | 操作 | コマンド |
|---|---|---|
| 1 | Xvfb にはウィンドウマネージャーが無く、全部のウィンドウが (0,0) に重なる。「Outfit lilToon」以外のウィンドウを、画面の外に移動する | `DISPLAY=:99 xdotool search --onlyvisible --name .` で列挙し、`DISPLAY=:99 xdotool windowmove <id> 2000 2000` |
| 2 | スクリーンショットで、ボタンの位置を読む。Unity Editor のフォントに日本語が無いので、日本語は □ で表示される。ボタンは、英字の「MToon(VRM)」と、「lilToonLite」「MToon(VRM)」「lilToonMulti」の順で見分ける | `DISPLAY=:99 import -window root <作業用>/shot.png` |
| 3 | 「最適化」の折りたたみを開く | `DISPLAY=:99 xdotool mousemove 30 991 click 1` |
| 4 | 「MToon(VRM)に変換」を押す | `DISPLAY=:99 xdotool mousemove 800 968 click 1` |
| 5 | GTK のダイアログ「Save Material」で、lilToon の既定値（Assets/IMERIS_maid/Materials_lilToon/Imeris_maid_mtoon）のまま「保存」を押す | `DISPLAY=:99 xdotool mousemove 1527 1177 click 1` |

保存すると、LilToonInspectorWindow が、テクスチャが入ったことを確認してから AssetDatabase.SaveAssets を呼び、Unity Editor を終了する。lilToon の CreateMToonMaterial は、AssetDatabase.CreateAsset のあとでテクスチャを設定するので、それより先に Unity Editor を終了すると、ディスクの .mat が既定値のままになる。ログの「[Outfit] MToon のマテリアルを保存した」の行で、_MainTex が IMERIS_maid であることを確認する。

```sh
run -batchmode -executeMethod SrdCompanion.OutfitTools.OutfitConvert.Build -outfitOutput <作業用>/out/IMERIS_outfits.vrm -logFile <作業用>/build.log
```

ログの「[Outfit] VRM 0.x をエクスポートした」の行に、SkinnedMeshRenderer が 44 個（M_ で始まるメイド服の 7 個と、ルームウェアの 9 個の 3 色分を含む）出る。出力した VRM を素材リポジトリの vrm/IMERIS_outfits.vrm に置く。変換に使った vrm/IMERIS.vrm は LFS のポインタで、その oid の行（`oid sha256:…`）を vrm/IMERIS_outfits.source にコピーする。assets.sh は、2 つの oid が違うと、ビルドのログに警告を出す。メイド服のノード名を変えたら、app/Assets/SrdCompanion/Avatars/IMERIS.json の outfits も変える。終わったら、Xvfb を終了し、作業用ディレクトリを削除する。

## 全体レビューの観点

全体レビューは、実装に関わっていない者が、コードと文書を読むだけで行う。コードを変更しながらのレビューはしない。

観点は 4 つある。1 つ目は、ゼロから設計した場合の構成と現状を比較し、「このままでよい」「部分的に修正する」「リライトする」のいずれかを判断することである。2 つ目は、継ぎ足しによる不自然な箇所が無いかを確認することである（使われていない入力、重複した実装、経緯でしか説明できない構造）。3 つ目は、自作したものが無いかを確認することである。既存のフレームワーク、ライブラリ、またはプラットフォームの提供元（Apple、Unity など）が用意している方法で実現できるものを、自前の外観や実装で作っていないかを探す。見つけた場合は、置き換え先となる既存のものを、提供元のドキュメントで確認して挙げる（ルールは [AGENTS.md](../AGENTS.md) にある）。4 つ目は、画面と外観を実在の製品の画面と並べ、製品としてリリースできる品質かを確認することである。レイアウトが既存の画面を採用したものか（リファレンスを示せるか）も確認する。

## アプリをデプロイする

main にプッシュした変更は、ios-testflight が自動で実行され、TestFlight にデプロイされる（対象のファイルは [delivery.md](delivery.md#全体) に記載している）。main にマージする前のブランチをデプロイするときは、`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` でトリガーする。どちらの場合も、`gh run view <run の番号> -R ymat19/SrdCompanion` で進行状況を確認する。処理の流れは [delivery.md](delivery.md#アプリが-testflight-にデプロイされるまで) に記載している。同じブランチのデプロイは、CI で順番に実行される。別のブランチのデプロイとは、並行して実行される。どちらの場合も、TestFlight のビルドが増え、内部テスターに通知が送られる。そのため、ブランチのデプロイは、確認が必要なときにだけ実行する。
