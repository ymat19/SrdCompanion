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
grep -E '^(ANIWAFFLE_API_KEY|APP_TOKEN)=' secrets.op.env \
  | OP_SERVICE_ACCOUNT_TOKEN=$(cat ~/.config/op/srdcompanion-service-account-token) \
    mise exec -- op inject > $r/secrets.env
# 使い終わったら
rm -r $r
```

`grep` の名前を、そのとき要るものに変える。残りの回数は `mise exec -- op service-account ratelimit` で見える（この確認は数に入らない）。

読んだ値には、App Store Connect の API キーや SSH 鍵、Unity の .ulf のように複数行にまたがるものがあり、読んだ出力を cut、grep、head、cat、sed などに通すと 2 行目以降がそのまま画面に出る。どの名前を読んだかは、参照だけが書かれた secrets.op.env の左辺で確かめ、読んだ出力には表示を伴うコマンドをかけない。値について確かめたいときは、変数に入れてからの長さ・行数・ハッシュだけを見て、先頭や末尾の数文字も出さない。

## Sentry を読む

アプリとバックエンドのログとエラーは Sentry の組織 tmp-on に集まる。プロジェクトはアプリが srdcompanion-app、バックエンドが srdcompanion-backend である。認証は開発機の `~/.config/sentry/cli.db` にあり、ログインし直さずに読める。

```sh
mise exec -- sentry issue list tmp-on/srdcompanion-app                  # エラーの一覧（SHORT ID が出る）
mise exec -- sentry issue view tmp-on/SRDCOMPANION-APP-1                # 1 件の中身と最新のイベント
mise exec -- sentry log list tmp-on/srdcompanion-backend --limit 50     # ログ。-q 'severity:error' で絞る。log tail で流し続ける
```

## Unity でコンパイルだけを確かめる

C# を変えたら、CI を回す前に開発機の Unity 6000.7.0f1 で app/ のコピーを開き、コンパイルだけを確かめる。シーンは CI の Unity がビルドのたびに組み立てる（app/Assets/SrdCompanion/Editor/SceneBuilder.cs）ので、手元では開かない。エディタを直に起動すると、NixOS ではライセンスのクライアントが libicu を見つけられずに落ちるので、Unity Hub の FHS 環境の中で動かす。

```sh
rsync -a --exclude Library --exclude fastlane app/ <作業用>/app/
nice -n 19 taskset -c 0-3 \
  "$(sed -n 's/.*"\(\/nix\/store\/[^"]*unityhub-fhs-env\)".*/\1/p' "$(readlink -f "$(command -v unityhub)")")" \
  ~/Unity/Hub/Editor/6000.7.0f1/Editor/Unity -batchmode -nographics -quit \
  -projectPath <作業用>/app -logFile <作業用>/compile.log
grep 'error CS' <作業用>/compile.log
```

ライセンスは手元の既存のもので通る。手元の 6000.7.0f1 はプロジェクトの 6000.3.30f1 と違うが、そろえるにはエディタと iOS モジュール（約 10GB）か、CI と同じ Docker イメージ（5.6GB）が要り、開発機のディスクに空きがないので、そろえていない。このため手元で確かめられるのは、自前の C# がコンパイルを通るかまでである。パッケージ側の 51 件のエラー（版の差による廃止扱いなど）でエディタのスクリプトの実行までは進めず、iOS に限る `#if UNITY_IOS` の中と Swift のプラグインは、CI の書き出しと Xcode のビルドでしか確かめられない。版が違うので、コピーの ProjectSettings の差分は repo に戻さない。

## アプリを配る

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` で起動し、`gh run view <run の番号> -R ymat19/SrdCompanion` で進み具合を見る。何が起きるかは [delivery.md](delivery.md#アプリが-testflight-に届くまで) にある。CI の 同じブランチの配布は順に並び、別のブランチの配布とは並行して走る。どちらでも TestFlight にビルドが増え、内部テスターに通知が行くので、確かめる必要があるときだけ回す。
