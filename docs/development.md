# ローカルマシンでの手順

ローカルマシン（NixOS）で使う手順をまとめる。デプロイの仕組みは [delivery.md](delivery.md)、バックエンドをローカルで動かす手順は [backend.md](backend.md#ローカルで確認する手順) にある。

## 道具

ローカルマシンで使う道具とランタイムは、リポジトリ直下の [mise.toml](../mise.toml) に版を固定して書き、`mise exec -- <コマンド>` で使う。ホームやシステムには道具をインストールしない。初めては、そのチェックアウト（ワークツリーごと）で `mise trust` を 1 回実行し、道具は使うものだけを `mise install <道具>` でインストールする（op は `mise install aqua:1password/cli`、sentry は `mise install node npm:sentry`）。引数なしの `mise install` は mise.toml の道具をすべてインストールするので使わない。mise.toml の [settings] で exec_auto_install を切ってあり、`mise exec` は入っていない道具を勝手にインストールせず、エラーで止まる。ruby は、CI の ruby/setup-ruby に版を読ませるためと、fastlane の Gemfile.lock を再生成するためだけに書いてあり、ローカルでは再生成するときにしかインストールしない。ローカルマシンの mise はソースから組む設定になっているが、ローカルマシンには nix-ld があるので、mise.toml の [settings] で node、python、ruby をデプロイ済みのバイナリにしている。`mise exec -- sh -c '...'` の中では、ローカルマシンに元からある uv、node、gh が先に見つかって版がずれるので、コマンドは `mise exec --` に直接続けて 1 つずつ呼ぶ。

mise に寄せていないのは、Docker、git、Unity Hub とエディタで、どれもローカルマシンの NixOS の設定で入っている。Docker はデーモンを動かすのでシステムの設定でしかインストールできず、Unity のエディタは Unity Hub が FHS 環境の中で管理する。nixpkgs にしかなく、一度だけ使うものは、その場の `nix shell` でよい。

道具の版は、次の所で決めている。ここ以外に入っている物の版には頼らない。

| 何の版か | 決めている所 |
|---|---|
| ローカルマシンの道具（op、sentry、node、python、uv、ruby、gh、jq、yq、shellcheck、actionlint、age） | [mise.toml](../mise.toml) |
| Unity エディタ（CI の unityci/editor のイメージもこれに従う） | [app/ProjectSettings/ProjectVersion.txt](../app/ProjectSettings/ProjectVersion.txt) |
| Unity のパッケージ（UniVRM、uLipSync など。git のものはタグで指す） | [app/Packages/manifest.json](../app/Packages/manifest.json) |
| バックエンドの Python パッケージ | [backend/requirements.txt](../backend/requirements.txt) |
| バックエンドのイメージの Python | [backend/Dockerfile](../backend/Dockerfile) |
| CI の fastlane | [Gemfile.lock](../Gemfile.lock)（`mise install ruby` のあと `mise exec -- bundle lock` で作る） |
| CI の pyjwt と urllib3 | [.github/scripts/ios/asc-requirements.txt](../.github/scripts/ios/asc-requirements.txt) |
| CI のランナー、Xcode、Action、ccache | workflow と .github/scripts/ios/（一覧は [delivery.md](delivery.md#ci-の版の固定)） |

## シークレットを読む

シークレットは 1Password の保管庫 SrdCompanion から、[secrets.op.env](../secrets.op.env) にある参照のうち要る名前だけを、op inject で一度に読む。1Password のサービスアカウントには、アカウント全体で 1 日 1,000 回の読み書きの上限があり、op を実行するたびに数えられるので、名前ごとに読まず、1 回の実行でまとめて読む。読んだ値はメモリ上の /run/user に置き、使い終わったら消す。置き場所は、同じマシンで並行して動くワーカーごとに分ける（/run/user/<uid>/srdc-<ワーカーの名前>。共用の 1 つの場所にすると、片方が消したときに、もう片方のシークレットも消える）。サービスアカウントのトークンは `~/.config/op/srdcompanion-service-account-token`（権限 600）にあり、ファイルから環境変数に読んで渡す。コマンドの引数には書かない。

```sh
r=/run/user/$(id -u)/srdc-<ワーカーの名前>; install -d -m 700 $r; umask 077
grep -E '^(ANIWAFFLE_API_KEY|APP_TOKEN)=' secrets.op.env \
  | OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) \
    mise exec -- op inject > $r/secrets.env
# 使い終わったら
rm -r $r
```

`grep` の名前を、そのとき要るものに変える。読んだファイルは `NAME=値` の形で、docker compose には env_file の format: raw で渡す（値の中の `$` や引用符を解釈させない。バックエンドの compose.yaml がこの形）。残りの回数は `mise exec -- op service-account ratelimit` で見える（この確認は数に入らない）。

読んだ値には、App Store Connect の API キーや SSH 鍵、Unity の .ulf のように複数行にまたがるものがあり、読んだ出力を cut、grep、head、cat、sed などに通すと 2 行目以降がそのまま画面に出る。どの名前を読んだかは、参照だけが書かれた secrets.op.env の左辺で確認し、読んだ出力には表示を伴うコマンドをかけない。値について確認したいときは、変数に格納してからの長さ・行数・ハッシュだけを見て、先頭や末尾の数文字も出さない。

## Sentry を読む

アプリとバックエンドのログとエラーは Sentry の組織 tmp-on に集まる。プロジェクトはアプリが srdcompanion-app、バックエンドが srdcompanion-backend である。認証はローカルマシンの `~/.config/sentry/cli.db` にあり、ログインし直さずに読める。

```sh
mise exec -- sentry issue list tmp-on/srdcompanion-app                  # エラーの一覧（SHORT ID が出る）
mise exec -- sentry issue view tmp-on/SRDCOMPANION-APP-1                # 1 件の中身と最新のイベント
mise exec -- sentry log list tmp-on/srdcompanion-backend --limit 50     # ログ。-q 'severity:error' で絞る。log tail で流し続ける
```

## Unity で確認する

エディタのログ（-logFile の出力）には、ログインしたメールアドレス、アクセストークンの先頭、シリアル、マシンの ID が出るので、読むときは必ず `grep -av -iE 'logged in|token|serial|password|licens|machine|@' <ログ> | grep -aE '<見たい語>'` の形で、認証に関わる行を落としてから読む。この形以外（cat、tail、less、認証の行を落とさない grep）で読まない。

C# を変えたら、CI を実行する前に、ローカルマシンの Unity 6000.3.30f1（プロジェクトと同じ版）で、app/ のコピーを使って確認する。ローカルで確認できるのは、コンパイル、エディタのスクリプト（ProjectConfig、SentryConfig、AnimatorBuilder、SceneBuilder）、iOS の Xcode プロジェクトのエクスポート（`#if UNITY_IOS` の中のコンパイルと、SRD プラグインのビルドの処理を含む）、エディタの再生モードでの動き（アバターが立つ、POST /chat から声の再生と聞き取りへの戻り）である。Swift のプラグインのコンパイルと、実機での動き（音声認識、ELF-MN1 への表示）は、CI の Xcode のビルドと TestFlight でしか確認できない。

ローカルの確認では音を出さない（オーナーが同じマシンで作業している）。再生モードに入る前に、確認用のスクリプトで `EditorUtility.audioMasterMute = true` と `AudioListener.volume = 0` にし、実行中に `pactl list sink-inputs` に Unity のストリームが出ないことを確認する。

6000.3.30f1 と iOS Build Support は、Unity Hub のコマンドラインでインストールしてある。入った場所は ~/Unity/Hub/Editor/6000.3.30f1 で、大きさは 9.6GB。消すときは、このディレクトリを消す。

```sh
unityhub -- --headless install --version 6000.3.30f1 --changeset 2fdaaa454674 --module ios
```

エディタを直に実行すると、NixOS ではライセンスのクライアントが libicu を見つけられずに落ちる。そのため、Unity Hub の FHS 環境の中で動かす。ライセンスはローカルの既存のもので通る。素材（VRM、待機アニメ、SRD プラグインの tarball）は、CI と同じ assets.sh で、作業用のコピーにだけ写す。SRD プラグインは app/Packages/manifest.json の file: で読むので、写す前のコピーはパッケージを解決できない。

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

コンパイルだけを確認するときは、次のように開いて閉じる。ログの `error CS` が 0 件なら通っている。

```sh
nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit -buildTarget iOS \
  -projectPath <作業用>/app -logFile <作業用>/compile.log
```

iOS のエクスポートは、CI の export ジョブと同じ BuildIOS.Build を走らせる。DSN には名前が解決されない仮の値を、バックエンドの URL とトークンにも仮の値を設定して、どこにも送らないようにする。Library のない状態から 3 分ほどで、<作業用>/xcode に Xcode プロジェクトができる。エクスポートの間は、/home の空きが 3GB ほど減る。

```sh
BUILD_NUMBER=0 AVATAR_NAME=IMERIS BUNDLE_ID=com.ymat19.srdcompanion TEAM_ID=GQS8X89U4M \
  XCODE_PROJECT_DIR=<作業用>/xcode SENTRY_DSN_APP=https://public@sentry.invalid/1 \
  BACKEND_URL=http://127.0.0.1:8000 APP_TOKEN=dummy \
  nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit -buildTarget iOS \
  -projectPath <作業用>/app -logFile <作業用>/ios.log -executeMethod SrdCompanion.Editor.BuildIOS.Build
```

ローカルの確認では、Unity に音を出させない（オーナーが同じマシンで作業している）。使い捨てのランタイムのスクリプトで、再生に入ったら `AudioListener.volume = 0` にする（AudioSource の再生と uLipSync は、音量 0 でも動く）。

動きは、エディタの再生モードで確認する。SRD プラグインはエクスポートの対象を Windows 64 ビット、Android、iOS に限っていて（それ以外は BuildFailedException で止める）、Linux の実行ファイルはエクスポートできない。使い捨てのエディタのスクリプトをコピーの中に置き（repo には置かない）、SceneBuilder でシーンを組んで開き、`EditorApplication.EnterPlaymode()` で再生に入る。会話を確認するなら、[backend.md](backend.md#ローカルで確認する手順) の手順でローカルのバックエンドを立て、シーンのバックエンドの URL を http://127.0.0.1:8000 にする。再生の中の使い捨てのコンポーネントが、Swift が送るのと同じ turn の出来事を SpeechAnalyzerListener に積み、画面を ReadPixels で撮って、最後に `EditorApplication.Exit(0)` でエディタを閉じる。エディタは Xvfb の上で描画ありで実行する（-batchmode を付けない）。Unity Hub の FHS 環境には libXi がないので、nixpkgs のものを LD_LIBRARY_PATH で見せる（`^out` で本体だけを取る）。

```sh
xi=$(nix build --no-link --print-out-paths 'nixpkgs#xorg.libXi^out')
nix shell nixpkgs#xvfb-run -c xvfb-run -a -s "-screen 0 1280x1600x24" "$fhs" sh -c \
  "export LD_LIBRARY_PATH=$xi/lib:\$LD_LIBRARY_PATH; $unity -projectPath <作業用>/app -logFile <作業用>/editor.log -executeMethod <使い捨てのクラス>.<メソッド>"
```

ローカルの確認では音を出さない（オーナーが同じマシンで作業している）。エディタは、上の `sh -c` の中で `export PULSE_SERVER=unix:/nonexistent` も付けて、オーディオの出力先を存在しない所に向けて実行する（システムのオーディオの設定は変えない）。実行中に `pactl list sink-inputs` に Unity のストリームが無いことを確認する。

エディタは、起動の直後（ライセンスの確認の直後）に、エディタ自身の「Licensing async」のスレッドが SIGSEGV で落ちることがある（2026-12-14 に 4 回。coredumpctl のスタックは、どれも ILicensing::GetLicenseKind が UnityEditorCoreStats::OnLicenseUpdated から呼ばれて null を参照している）。-logFile のログはライセンスの節で終わる。実行し直すと通る。原因を後で見られるよう、-logFile は実行ごとに時刻つきの別名にして上書きせず、止まったら `coredumpctl info` のスタックも残す。

エディタの再生モードでは、次の 3 つが実機と違う。アバターの VRM の読み込みに 50 秒ほどかかるので、アバターが現れるのを待ってから確認する。SRD プラグインのエディタ用の窓の処理が Linux のエディタで NullReferenceException になり、マネージャーが自分を止めないので、SRD のプレハブのカメラがゲームの画面に描き、撮った画面は端末の画面と同じにならない。画面のエラーの行に、エディタの検索の索引（QuickSearch）の ArgumentOutOfRangeException が出ることがあるが、アプリとは関係がない。

作業用のコピーとエクスポートしたものは大きい（Library と Xcode プロジェクトで 3GB ほど）ので、確認し終えたら消す。ローカルで動かしたエディタは、ホームの ~/.config/unity3d/ymat19（プロジェクトの companyName の名前）に、プロジェクトごとの設定と Sentry の送れなかったログの置き場を作るので、これも消す。版が違うエディタで開いたときと同じく、コピーの ProjectSettings の差分は repo に戻さない。

## 全体レビューの観点

全体レビューは、実装していない者が、コードと文書を読むだけで行う。コードを変更しながら見ない。

観点は 4 つある。1 つ目は、ゼロから設計した場合の姿と今とを比べ、そのままで良い・部分的に直す・リライトする、のどれかを判定すること。2 つ目は、継ぎ足しによる不自然（使われない入力、二重の仕組み、経緯でしか説明できない形）がないかを見ること。3 つ目は、自作がないかを見ること。既製のフレームワーク・ライブラリ・公式の手段で済むものを、自前の見た目や仕組みで作っていないかを探し、見つけたら、置き換える既製のものを、公式の文書で確認して挙げる（決まりは [AGENTS.md](../AGENTS.md)）。4 つ目は、画面と見た目を、実在の製品の画面と並べて、製品として出せる品質かを見ること。レイアウトが既製の画面を採ったものか（リファレンスを言えるか）も見る。

## アプリをデプロイする

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` でトリガーし、`gh run view <run の番号> -R ymat19/SrdCompanion` で進み具合を見る。何が起きるかは [delivery.md](delivery.md#アプリが-testflight-にデプロイされるまで) にある。CI の 同じブランチのデプロイは順に並び、別のブランチのデプロイとは並行して走る。どちらでも TestFlight にビルドが増え、内部テスターに通知が行くので、確認する必要があるときだけ実行する。
