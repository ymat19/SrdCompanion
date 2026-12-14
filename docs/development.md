# 開発機での手順

開発機（NixOS）で使う手順をまとめる。配布の仕組みは [delivery.md](delivery.md)、バックエンドを手元で動かす手順は [backend.md](backend.md#手元で確かめる手順) にある。

## 道具

開発機で使う道具とランタイムは、リポジトリ直下の [mise.toml](../mise.toml) に版を固定して書き、`mise exec -- <コマンド>` で使う。ホームやシステムには道具を入れない。初めては、そのチェックアウト（ワークツリーごと）で `mise trust` を 1 回実行し、道具は使うものだけを `mise install <道具>` で入れる（op は `mise install aqua:1password/cli`、sentry は `mise install node npm:sentry`）。引数なしの `mise install` は mise.toml の道具をすべて入れるので使わない。mise.toml の [settings] で exec_auto_install を切ってあり、`mise exec` は入っていない道具を勝手に入れず、エラーで止まる。ruby は、CI の ruby/setup-ruby に版を読ませるためと、fastlane の Gemfile.lock を作り直すためだけに書いてあり、手元では作り直すときにしか入れない。開発機の mise はソースから組む設定になっているが、開発機には nix-ld があるので、mise.toml の [settings] で node、python、ruby を配布済みのバイナリにしている。`mise exec -- sh -c '...'` の中では、開発機に元からある uv、node、gh が先に見つかって版がずれるので、コマンドは `mise exec --` に直接続けて 1 つずつ呼ぶ。

mise に寄せていないのは、Docker、git、Unity Hub とエディタで、どれも開発機の NixOS の設定で入っている。Docker はデーモンを動かすのでシステムの設定でしか入れられず、Unity のエディタは Unity Hub が FHS 環境の中で管理する。nixpkgs にしかなく、一度だけ使うものは、その場の `nix shell` でよい。

道具の版は、次の所で決めている。ここ以外に入っている物の版には頼らない。

| 何の版か | 決めている所 |
|---|---|
| 開発機の道具（op、sentry、node、python、uv、ruby、gh、jq、yq、shellcheck、actionlint） | [mise.toml](../mise.toml) |
| Unity エディタ（CI の unityci/editor のイメージもこれに従う） | [app/ProjectSettings/ProjectVersion.txt](../app/ProjectSettings/ProjectVersion.txt) |
| Unity のパッケージ（UniVRM、uLipSync など。git のものはタグで指す） | [app/Packages/manifest.json](../app/Packages/manifest.json) |
| バックエンドの Python パッケージ | [backend/requirements.txt](../backend/requirements.txt) |
| バックエンドのイメージの Python | [backend/Dockerfile](../backend/Dockerfile) |
| CI の fastlane | [Gemfile.lock](../Gemfile.lock)（`mise install ruby` のあと `mise exec -- bundle lock` で作る） |
| CI の pyjwt | [.github/scripts/ios/asc-requirements.txt](../.github/scripts/ios/asc-requirements.txt) |
| CI のランナー、Xcode、Action、ccache | workflow と .github/scripts/ios/（一覧は [delivery.md](delivery.md#ci-の版の固定)） |

## 秘密を読む

秘密は 1Password の保管庫 SrdCompanion から、[secrets.op.env](../secrets.op.env) にある参照のうち要る名前だけを、op inject で一度に読む。1Password のサービスアカウントには、アカウント全体で 1 日 1,000 回の読み書きの上限があり、op を起動するたびに数えられるので、名前ごとに読まず、1 回の起動でまとめて読む。読んだ値はメモリ上の /run/user に置き、使い終わったら消す。サービスアカウントのトークンは `~/.config/op/srdcompanion-service-account-token`（権限 600）にあり、ファイルから環境変数に読んで渡す。コマンドの引数には書かない。

```sh
r=/run/user/$(id -u)/srdc; install -d -m 700 $r; umask 077
grep -E '^(ANIWAFFLE_API_KEY|APP_TOKEN)=' secrets.op.env | sed -E "s/=(.*)/='\\1'/" \
  | OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) \
    mise exec -- op inject > $r/secrets.env
# 使い終わったら
rm -r $r
```

`grep` の名前を、そのとき要るものに変える。`sed` で参照を単引用符で囲むので、読んだファイルは `NAME='値'` の形になり、docker compose の `--env-file` にそのまま渡せる（引用符がないと、compose は値の中の `$` を変数として展開して黙って壊す）。単引用符の中では `\` が直後の `'` を逃がすので、`'` か `\` を含む値はこの形では正しく渡らない。残りの回数は `mise exec -- op service-account ratelimit` で見える（この確認は数に入らない）。

読んだ値には、App Store Connect の API キーや SSH 鍵、Unity の .ulf のように複数行にまたがるものがあり、読んだ出力を cut、grep、head、cat、sed などに通すと 2 行目以降がそのまま画面に出る。どの名前を読んだかは、参照だけが書かれた secrets.op.env の左辺で確かめ、読んだ出力には表示を伴うコマンドをかけない。値について確かめたいときは、変数に入れてからの長さ・行数・ハッシュだけを見て、先頭や末尾の数文字も出さない。

## Sentry を読む

アプリとバックエンドのログとエラーは Sentry の組織 tmp-on に集まる。プロジェクトはアプリが srdcompanion-app、バックエンドが srdcompanion-backend である。認証は開発機の `~/.config/sentry/cli.db` にあり、ログインし直さずに読める。

```sh
mise exec -- sentry issue list tmp-on/srdcompanion-app                  # エラーの一覧（SHORT ID が出る）
mise exec -- sentry issue view tmp-on/SRDCOMPANION-APP-1                # 1 件の中身と最新のイベント
mise exec -- sentry log list tmp-on/srdcompanion-backend --limit 50     # ログ。-q 'severity:error' で絞る。log tail で流し続ける
```

## Unity で確かめる

C# を変えたら、CI を回す前に、開発機の Unity 6000.3.30f1（プロジェクトと同じ版）で、app/ のコピーを使って確かめる。手元で確かめられるのは、コンパイル、エディタのスクリプト（ProjectConfig、SentryConfig、AnimatorBuilder、SceneBuilder）、iOS の Xcode プロジェクトの書き出し（`#if UNITY_IOS` の中のコンパイルを含む）、描画なしの Linux の実行ファイルの起動である。Swift のプラグインのコンパイルと、実機での動きは、CI の Xcode のビルドと TestFlight でしか確かめられない。

6000.3.30f1 と iOS Build Support は、Unity Hub のコマンドラインで入れてある。入った場所は ~/Unity/Hub/Editor/6000.3.30f1 で、大きさは 9.6GB。消すときは、このディレクトリを消す。

```sh
unityhub -- --headless install --version 6000.3.30f1 --changeset 2fdaaa454674 --module ios
```

エディタを直に起動すると、NixOS ではライセンスのクライアントが libicu を見つけられずに落ちる。そのため、Unity Hub の FHS 環境の中で動かす。ライセンスは手元の既存のもので通る。

```sh
fhs=$(sed -n 's/.*"\(\/nix\/store\/[^"]*unityhub-fhs-env\)".*/\1/p' "$(readlink -f "$(command -v unityhub)")")
unity=~/Unity/Hub/Editor/6000.3.30f1/Editor/Unity
rsync -a --exclude Library --exclude fastlane app/ <作業用>/app/
```

コンパイルだけを確かめるときは、次のように開いて閉じる。ログの `error CS` が 0 件なら通っている。

```sh
nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit \
  -projectPath <作業用>/app -logFile <作業用>/compile.log
```

iOS の書き出しは、CI の export ジョブと同じ BuildIOS.Build を走らせる。素材（VRM と待機アニメ）は、CI と同じ assets.sh で、作業用のコピーにだけ写す。DSN には、名前が解決されない仮の値を入れて、どこにも送らないようにする。Library のない状態から 3 分ほどで、<作業用>/xcode に Xcode プロジェクトができる。

```sh
mkdir -p <作業用>/fetch/.github/scripts <作業用>/fetch/tmp
cp -r .github/scripts/ios <作業用>/fetch/.github/scripts/ && ln -s <作業用>/app <作業用>/fetch/app
(cd <作業用>/fetch && RUNNER_TEMP=$PWD/tmp ASSETS_REPO=https://github.com/ymat19/SrdCompanion-assets.git \
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=credential.helper GIT_CONFIG_VALUE_0='!gh auth git-credential' \
  bash .github/scripts/ios/assets.sh fetch IMERIS)
BUILD_NUMBER=0 AVATAR_NAME=IMERIS BUNDLE_ID=com.ymat19.srdcompanion TEAM_ID=GQS8X89U4M \
  XCODE_PROJECT_DIR=<作業用>/xcode SENTRY_DSN_APP=https://public@sentry.invalid/1 \
  nice -n 19 taskset -c 0-3 "$fhs" $unity -batchmode -nographics -quit -buildTarget iOS \
  -projectPath <作業用>/app -logFile <作業用>/ios.log -executeMethod SrdCompanion.Editor.BuildIOS.Build
```

Linux の実行ファイルは、SceneBuilder でシーンを組み、BuildPipeline.BuildPlayer で StandaloneLinux64 に書き出す、使い捨てのエディタのスクリプトをコピーの中に置いて作る（repo には置かない）。描画なしなら `-batchmode -nographics` で起動し、ログに起動時の [App] start の行と例外がないかを見る。画面を確かめるときは Xvfb の上で起動するが、Unity Hub の FHS 環境には libXi（X の入力の拡張）がなく、6000.3.30f1 の実行ファイルはそれを使って窓を作るので、そのままでは signal 11 で落ちる（gdb で見ると、UnityPlayer.so が番地 0 の関数を呼んでいる。6000.7.0f1 の実行ファイルは落ちなかった）。nixpkgs の libXi を、その場の LD_LIBRARY_PATH で見せて起動する。libXi は man と本体の 2 つを出力するので、`^out` で本体だけを取る（付けないとパスが 2 行になり、同じく signal 11 で落ちる）。また、Xvfb には窓の管理がなく窓に焦点が来ないので、Run In Background が無効のままだと、プレイヤーは最初のフレームの後で止まる。書き出すスクリプトで `PlayerSettings.runInBackground = true` にしておく。

```sh
xi=$(nix build --no-link --print-out-paths 'nixpkgs#xorg.libXi^out')
nix shell nixpkgs#xvfb-run -c xvfb-run -a -s "-screen 0 600x1300x24" "$fhs" sh -c \
  "export LD_LIBRARY_PATH=$xi/lib:\$LD_LIBRARY_PATH; ./<名前>.x86_64 -screen-fullscreen 0 -screen-width 590 -screen-height 1280 -logFile <作業用>/player.log"
```

作業用のコピーと書き出したものは大きい（Library と Xcode プロジェクトで 2GB ほど）ので、確かめ終えたら消す。手元で動かしたエディタと実行ファイルは、ホームの ~/.config/unity3d/ymat19（プロジェクトの companyName の名前）に、プロジェクトごとの設定と Sentry の送れなかったログの置き場を作るので、これも消す。版が違うエディタで開いたときと同じく、コピーの ProjectSettings の差分は repo に戻さない。

## 全体レビューの観点

全体レビューは、実装していない者が、コードと文書を読むだけで行う。手を入れながら見ない。

観点は 3 つある。1 つ目は、ゼロから設計した場合の姿と今とを比べ、そのままで良い・部分的に直す・作り直す、のどれかを判定すること。2 つ目は、継ぎ足しによる不自然（使われない入力、二重の仕組み、経緯でしか説明できない形）がないかを見ること。3 つ目は、自作がないかを見ること。既製のフレームワーク・ライブラリ・公式の手段で済むものを、自前の見た目や仕組みで作っていないかを探し、見つけたら、置き換える既製のものを、公式の文書で確かめて挙げる（決まりは [AGENTS.md](../AGENTS.md)）。

## アプリを配る

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` で起動し、`gh run view <run の番号> -R ymat19/SrdCompanion` で進み具合を見る。何が起きるかは [delivery.md](delivery.md#アプリが-testflight-に届くまで) にある。CI の 同じブランチの配布は順に並び、別のブランチの配布とは並行して走る。どちらでも TestFlight にビルドが増え、内部テスターに通知が行くので、確かめる必要があるときだけ回す。
