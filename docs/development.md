# 開発機での手順

開発機（NixOS）で使う手順をまとめる。配布の仕組みは [delivery.md](delivery.md)、バックエンドを手元で動かす手順は [backend.md](backend.md#手元で確かめる手順) にある。

## 道具

開発機で使う道具は、リポジトリ直下の [mise.toml](../mise.toml) に版を固定して書き、`mise exec -- <コマンド>` で使う。ホームやシステムには道具を入れない。初めては、リポジトリで `mise trust` と `mise install` を 1 回ずつ実行する。1Password の CLI（op）は CI と同じ 2.42.0、Sentry の CLI（sentry）は npm の sentry 4.8.0 で、node もそこに書いてある。Docker と Unity Hub は開発機の NixOS の設定で入っていて、mise には書かない。nixpkgs にあるものを一度だけ使うなら、その場の `nix shell` でよい。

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

ライセンスは手元の既存のもので通る。6000.7 では UniTask と UniGLTF のエディタ用コード（TreeView）が廃止扱いでエラーになるが、これは版の差で、CI の 6000.3.30f1 では出ない。それ以外の `error CS` がなく、Library/ScriptAssemblies に Assembly-CSharp.dll と Assembly-CSharp-Editor.dll ができていれば、型名や参照の誤りはない。iOS に限る `#if UNITY_IOS` の中（Xcode の後処理）は、手元に iOS モジュールがないので CI でしか確かめられない。版が違うので、コピーの ProjectSettings の差分は repo に戻さない。

## アプリを配る

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` で起動し、`gh run view <run の番号> -R ymat19/SrdCompanion` で進み具合を見る。何が起きるかは [delivery.md](delivery.md#アプリが-testflight-に届くまで) にある。CI の 3 つのジョブは、同じ時刻に起動したほかの配布と順に並ぶので、確かめる必要があるときだけ回す。
