# デプロイ

アプリを TestFlight にデプロイする経路と、バックエンドを自宅のホストにデプロイする経路、その両方が使うシークレットの置き場所をまとめる。自動化するのはこのデプロイだけで、テストは挟まない。アプリとバックエンドの分担は [architecture.md](architecture.md)、ローカルマシンでの手順は [development.md](development.md) にある。

## 全体

アプリは、デプロイしたいときに workflow を手動でトリガーする。push のたびに TestFlight へビルドを積み上げないためである。バックエンドは main への push でイメージが作られ、自宅のホストが 2 分ごとに自分から取りに来る。自宅の LAN を外から開けず、公開リポジトリに自宅用のランナーも置かないためである。シークレットは 1Password が正で、どちらの道も 1Password から読む。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  RUN["手動でトリガー<br/>gh workflow run ios-testflight.yml"]:::stock
  PUSH["main に push<br/>（backend/ の変更）"]:::stock
  OP["1Password<br/>保管庫 SrdCompanion"]:::stock
  subgraph gha["GitHub Actions"]
    EXP["export（Linux）<br/>Unity で Xcode プロジェクトへエクスポートする"]:::custom
    SHIP["ship（macOS、並行）<br/>署名・ipa・API で直接アップロード"]:::custom
    CONF["confirm（Linux）<br/>内部テスターが使える状態になったかを見る"]:::custom
    IMG["backend-image<br/>イメージ → GHCR"]:::custom
    SEC["backend-secrets<br/>ホストの鍵あてに暗号化 → リリース"]:::custom
  end
  TF["TestFlight → iPhone"]:::stock
  HOST["自宅のバックエンド用ホスト<br/>2 分ごとに取りに来る"]:::custom
  RUN --> EXP --> SHIP --> TF
  EXP --> CONF
  SHIP -.-> CONF
  PUSH --> IMG -.-> HOST
  OP --> EXP
  OP --> SHIP
  OP --> SEC -.-> HOST
```

## アプリが TestFlight にデプロイされるまで

`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` でトリガーする。ブランチを選べるので、main にマージする前の物もデプロイできる。インポートする VRM は `-f avatar=<名前>` で選べる（既定は IMERIS。切り替えの本実装はロードマップの 6）。[ios-testflight.yml](../.github/workflows/ios-testflight.yml) は、いつ・どのランナーで・何をキャッシュするかだけを書き、処理の中身は [.github/scripts/ios/](../.github/scripts/ios/) のスクリプトに置いている。export と ship は同時に始まり、confirm は export が済んでから始まる（confirm は `needs: export` で、ビルド番号を export から受け取る）。

TestFlight に出るビルドは、必ずオーナーが確認中のアプリの変更をすべて含む。オーナーは番号の新しいビルドを最新としてインストールするので、中身の古いビルドが新しい番号で出ると、確認中の変更を古いコードで見ることになる（ビルド 328 で起きた。328 は期限切れにした）。このため、デプロイの仕組み（workflow、スクリプト、暗号化、アップロード）の検証では TestFlight にビルドを出さず、export だけ、またはアップロードの手前までを走らせて確認する。アップロードの手前までは、`-f no_upload=true` を付けてトリガーすると走る。ship の App Store Connect へのアップロードと、confirm のジョブを飛ばし、署名と IPA の作成、ccache のキャッシュの保存までは通す。run の名前は「ios-testflight（アップロードなし）」になる。ビルド番号の採番（asc.py の next-build-number）は App Store Connect のビルドの一覧を読むだけで何も作らず、アップロード（buildUploads を作る所）を飛ばすので、アップロードしない run は App Store Connect にビルドを作らない。署名の match は readonly で、git に置いた証明書とプロファイルを読むだけである。ただし run の番号は 1 つ進むので、次の本番のビルド番号は 1 つ飛ぶ（Apple の決まりは、前より大きいことだけ）。アップロードそのものを変えるときだけは、ビルドが出るのを避けられないので、アプリの次のデプロイのブランチにその変更をマージし、その 1 回のデプロイで確認する。

| ジョブ | ランナー | すること | 1Password から読むシークレット |
|---|---|---|---|
| export | Linux | 素材リポジトリから VRM と待機アニメを写し（写す物は assets.txt）、ビルド番号を run の番号から決め、Unity 入りのイメージ（unityci/editor、版は ProjectVersion.txt に従う）で有効化して iOS の Xcode プロジェクトへエクスポートし、ライセンスを返す。アプリに埋めるバックエンドの場所と Bearer、Sentry の DSN も Unity に渡す | ASC_*、ASSETS_REPO_SSH_KEY、CI_ARTIFACT_KEY、UNITY_*、BACKEND_URL、APP_TOKEN、SENTRY_DSN_APP |
| ship | macOS | export と並行して、fastlane match（readonly）で署名の素材をキーチェーンにインポートし、Xcode プロジェクトが上がりしだい Unity-iPhone にプロファイルを当てて ipa を作り、App Store Connect API の build uploads で直接アップロードする。Apple の処理は待たない。署名の有効期限をジョブのサマリに出す | ASC_*、ASSETS_REPO_SSH_KEY、MATCH_PASSWORD、CI_ARTIFACT_KEY |
| confirm | Linux | Apple の処理が済み、内部グループ「Internal」のテスターが使える状態になったことを確認し、サマリに出す。ship が失敗したらすぐ止まる | ASC_* |

内部グループ「Internal」はすべてのビルドを自動で受け取るので、処理が済んだ時点で iPhone の TestFlight からインストールできる。トリガーからインストールできるまでは 6〜7 分前後で、そのうち Apple の処理が 1 分 20 秒〜3 分ほどを占める。

```mermaid
sequenceDiagram
  autonumber
  participant G as 手動のトリガー
  participant L as export（Linux）
  participant M as ship（macOS）
  participant A as App Store Connect
  participant C as confirm（Linux）
  G->>L: トリガー
  G->>M: 同時にトリガー
  L->>A: 最新のビルド番号を聞き、run の番号 + 283 と比べて大きい方を採る
  L->>L: Unity のイメージを取得（裏で開始）、素材を写す
  M->>M: fastlane match（readonly）でキーチェーンを用意
  L->>L: 有効化 → iOS へエクスポート → 返却
  L->>M: Xcode プロジェクトを暗号化し、アーティファクトで渡す（受け取ったら消す）
  M->>M: プロファイルを当て、Xcode で ipa を作る
  M->>A: build uploads API で直接アップロード
  C->>A: 10 秒ごとに処理の状態を見る
  A-->>C: VALID・IN_BETA_TESTING
```

VRM とアセットストアの素材はライセンス上、公開リポジトリに置けない。export が素材リポジトリから写すだけにし、写した先は .gitignore で外す。公開リポジトリでは、Actions のアーティファクトはログインした誰でも落とせ、キャッシュはフォークからの PR でも読めるので、素材が入る Unity の Library と Xcode プロジェクト、IL2CPP が素材から作ったオブジェクトが入る ccache のキャッシュは、age（認証つきの暗号化で、書き換えられたものは復号で止まる）で CI_ARTIFACT_KEY の鍵あてに暗号化してから置き（ccache のキャッシュは、展開や暗号化に失敗しても ccache なしでビルドを続け、ship を失敗にしない）、受け渡しのアーティファクトは ship が受け取ったらすぐ消す。Unity は有効化のとき、最後のグループだけを伏せたシリアルをログに出す。シークレットそのものではないのでマスクでは隠れず、Unity の出力はすべてフィルタに通して伏せる。ライセンスのクライアントが出すアクセストークンの先頭と、マシンやセッションの ID も、同じフィルタで伏せる。

ブランチが違うデプロイは並行して走り、同じブランチを続けてトリガーしたときは、走っている方を止めずに後の 1 本を待たせる（concurrency の group がブランチごと。GitHub は待つ側を 1 本しか持たないので、3 本目をトリガーすると待っていた 2 本目は取り消される）。このため、ビルド番号は「App Store Connect の最新 + 1」にしない。同時に走る 2 本が同じ最新を読んで同じ番号になるからである。代わりに、run ごとに一意で増えていく run の番号に 283 を足す（切り替えたときの最新 317 が run 34 のもので、次の run 35 から 318 に続くように選んだ数）。workflow を再作成して run の番号が戻ったときに下がらないよう、最新 + 1 を下限にする。Apple の決まり（TN2420）では、同じ版の中で、新しくアップロードする番号は前にアップロードした番号より大きくなければならない。ほぼ同時にトリガーした 2 本で、後からトリガーした方が先に送り終えると、先の方は番号が小さいとして弾かれる。そのときは asc.py の upload が理由を添えて止まるので、再実行すれば新しい番号で通る。

### ビルドが PROCESSING のまま止まったとき

アップロードしたビルドが App Store Connect で PROCESSING のまま進まないことがある。2026-12-14 には、ビルド 329 がアップロードのあと 70 分以上 PROCESSING のままで、errors は空だった。中身を変えずに 337 として上げ直すと 5 分で通った。Apple の開発者フォーラムにも同じ症状の報告がある（[807622](https://developer.apple.com/forums/thread/807622)、[812681](https://developer.apple.com/forums/thread/812681)、[772880](https://developer.apple.com/forums/thread/772880)）。807622 では App Store Connect のエンジニアが Apple の側の問題として扱い、続く場合は Feedback Assistant に報告するよう案内しているが、原因は示されていない。ビルド番号だけを変えた上げ直しは、通った報告と通らなかった報告の両方がある。

この日は、1 回の停滞から設定（External Accessory のキー）が原因と推測して外したビルドをデプロイし、1 時間半を無駄にした。止まったときは、次の順に進める。

| 順 | すること | 理由 |
|---|---|---|
| 1 | buildUploads の state、errors、warnings を読む | errors があれば、それが原因である |
| 2 | errors が空で 15 分以上 PROCESSING なら、Apple の System Status と、開発者フォーラムの直近の報告を見る | Apple の側の停滞は、System Status が正常のままでも起きている（812681） |
| 3 | アプリの中身と設定を変えずに、ビルド番号だけを変えて上げ直す | 原因がこちらのビルドか Apple の側かを分けるため。設定を外したり、変える要素を増やしたりしない |
| 4 | 上げ直しも止まる、または繰り返すなら、Feedback Assistant に、ビルド番号とアップロードの時刻を添えて報告する | オーナーの名前で出すので、出す前にオーナーに聞く |

原因が確定するまで、報告にも docs にも「原因」と書かない。

### VALID のあと内部テスターに届かないとき

2026-12-15 のビルド 358 では、アップロード（03:59:09、日本時間）から VALID（04:14:46）まで約 15 分かかり（これまでのビルドは約 4 分）、VALID のあとも約 8 分半、内部テストの状態が READY_FOR_BETA_TESTING のままだった。IN_BETA_TESTING になったのは 04:23:19 で、アップロードから約 24 分だった。

この間に API で読んだ事実は次のとおり（読むだけで、書き込みはしていない）。

- 内部グループへの割り当ては、asc.py ではなく App Store Connect の自動の割り当てである。内部グループ Internal は、すべてのビルドを自動で受け取る設定（hasAccessToAllBuilds=True）になっている。
- 358 は、VALID になっても Internal に入っていなかった。IN_BETA_TESTING になったビルド 355 と比べて、違ったのはこの 1 点だけだった。usesNonExemptEncryption（False）、暗号化の申告、buildAudienceType は同じだった。
- buildUploads の state は PROCESSING のあと COMPLETE になり、errors は空だった。warnings は、2027 年 4 月から iOS 27 SDK が必須になるという予告（90725）だけだった。
- Apple の Developer System Status は、App Processing、App Upload、TestFlight のどれにも事象が無かった。開発者フォーラムにも、同じ症状の直近の報告は無かった。

こちらの設定やコードは変えずに待ち、自動の割り当ては遅れて起きた。原因は分かっていない。VALID から 20 分たっても内部グループに入らないときは、App Store Connect API の POST /v1/betaGroups/{id}/relationships/builds（本文は data の要素に type=builds と id、成功は 204）で、そのビルドを Internal に足す。これは画面から手で足すのと同じ操作で、あとで外せる。この手は、358 ではまだ使っていない。confirm のジョブは 40 分で時間切れになって失敗の表示になりうるが、やり直さない。

### ship にランナーが付かないとき

ship（macos-26、arm64）に GitHub のランナーが付かず、queued のまま 15 分たつと、GitHub が ship を取り消す。2026-12-14 から 15 日にかけての 2 回のデプロイで、2 回とも最初の ship がこうなり、やり直すと数秒で付いた（時刻は日本時間）。

| ビルド | ship が queued になった時刻 | GitHub の取り消し | export の成功 | やり直し |
|---|---|---|---|---|
| 348（run 49288494973） | 12-14 21:40:58 | 21:55:59 | 21:46:11 | 21:57:07 に rerun、4 秒後に ship が開始 |
| 352（run 49342075061） | 12-15 02:00:22 | 02:15:24 | 02:04:46 | 02:15:48 に rerun、5 秒後に ship が開始 |

取り消された ship には、注記「Due to capacity constraints, jobs targeting macOS arm64 runners may experience longer queue times.」と、失敗「The job was not acquired by Runner of type hosted even after multiple attempts」が付いた。GitHub の側の arm64 のランナーの割り当ての問題で、こちらからは直せない。

このため、15 分の取り消しを待たない。export が成功した時点で ship がまだ queued（ジョブの runner_name が空）なら、次の順に進める。最悪の待ちが、15 分から export の約 5 分に縮む。

1. export の conclusion が success であることを確認する。export の完了の前に cancel すると export も止まり、ビルド番号と成果物が残らない。
2. 取り消す直前に、その場で `gh run view <run> -R ymat19/SrdCompanion --json jobs` で ship の status を読み、queued でランナーが付いていないときだけ、`gh run cancel <run> -R ymat19/SrdCompanion` で run を取り消す。見張りの知らせは数十秒前の状態なので、それを根拠に取り消さない（2026-12-15 に、知らせのあとでランナーが付いて走り始めていた ship を取り消し、割り当て待ちに戻した）。confirm も一緒に止まる。
3. run が completed になったら、`gh run rerun <run> --failed -R ymat19/SrdCompanion` でやり直す。取り消された ship と confirm だけが走り直し、export の成果物（保持は 1 日）とビルド番号はそのまま使う。

別のラベルも試したが、採らない。2026-12-15 にブランチで ship を macos-26-intel（Intel、4 CPU。Xcode 26.6 がある無料のラベル）にした 1 回では、ランナーは 12 秒で付いたが、ship は 15 分 42 秒で、arm64 の 4 分 36 秒より 11 分遅かった。ipa の作成が 11 分 2 秒（arm64 は 1 分 58 秒）で、arm64 で保存した ccache のキャッシュが 509 件中 1 件も当たらなかった。arm64 が 15 分待たされる場合と同じくらい掛かり、キャッシュのキーもアーキテクチャで分ける必要がある。ccache（公式の macOS 版は x86_64 と arm64 のユニバーサルバイナリ）と署名は Intel でも動き、できた ipa は arm64 だった。Xcode 26.6 があるほかのラベル（-large、-xlarge）は GitHub の Team か Enterprise Cloud のプランが要り、macos-15 系のイメージには Xcode 26.6 が無い（[actions/runner-images](https://github.com/actions/runner-images)、[GitHub-hosted runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)）。

### 速くした手と、採らなかった手

2026-12-13 に、トリガーから TestFlight でインストールできるまでを縮めた。フェーズ 0 の空のアプリで 11 分 8 秒から 4 分 58 秒になり、フェーズ 1 で UniVRM と ChatdollKit が入って 10 分 25 秒に戻ったのを、6 分 15 秒〜6 分 58 秒にした。

| 手 | 前 | 後 | 理由と根拠 |
|---|---|---|---|
| Apple の処理を macOS で待たない | 処理待ち 2 分 35 秒が run に含まれる | 0 秒（confirm が並行で確認） | 内部グループが自動で受け取るので、待たなくても内部テスターが使える状態になる |
| Unity のエクスポートを Linux に移し、macOS と並行させる | Xcode 開始まで 4 分 30 秒 | 2 分 36 秒 | macOS に Unity をインストールすると 3 分 40 秒かかる。Linux ならエディタ入りのイメージを 1 分半ほどで取れる |
| Library をキャッシュする | エクスポート 1 分 0 秒 | 18 秒 | 鍵は Packages と ProjectSettings のハッシュ。中身が変わったときだけ保存し直す。キャッシュはブランチごとに分かれるので、別のブランチの初回は使えない |
| dSYM を作らない | 15 秒 | 0 秒 | MVP の間はクラッシュの記号化よりデプロイの速さを取る |
| IL2CPP のコード生成をサイズ優先に | C++ のビルド 1 分 44 秒 | 1 分 27 秒 | 生成する C++ が減る |
| IL2CPP の C++ を最適化なし（Debug 構成）でビルド | C++ のビルド 1 分 28 秒 | 28 秒 | 実行速度は落ちるが、MVP の間はデプロイの速さを取る |
| IL2CPP のコンパイラに ccache を挟む | フェーズ 1 の ipa 作成 3 分 58 秒（うち C++ 2 分 20 秒） | 51〜67 秒（416 件すべて命中） | 生成された C++ の中身のハッシュで再利用するので、エクスポートし直しで時刻が変わっても効く。C# を変えた run では、変わった部分（実測 18 件）だけが再ビルドになる。キャッシュ（ccache の数え方で 0.5GB、Actions のキャッシュで 478MB）は、素材から作ったオブジェクトが入るので暗号化して置く。暗号化に替えたあと、アップロードなしの実行（`-f no_upload=true`）で 2 回測った（2026-12-15、run 49411831624 と 49417003076）。1 回目はキャッシュが無く、ipa の作成 331 秒（509 件すべてミス）、pack 3 秒、save 4 秒、暗号化したキャッシュは 141.6MB（ccache の数え方で 0.1GB。平文のときは古い版のエントリが溜まって 0.5GB だった）。2 回目は restore 5 秒、unpack 1 秒、509 件すべて命中で ipa の作成 147 秒、pack 2 秒、save 4 秒、ship 249 秒（暗号化の前の 364・362・358 は 202・203・290 秒）。暗号化で増えた時間は、unpack と pack の合わせて 3 秒ほどだった |
| gym をやめ、xcodebuild を直接呼ぶ | 前処理 約 30 秒 | 0 秒 | gym は毎回 resolvePackageDependencies と showBuildSettings を走らせていた |
| アップロードを altool から build uploads API での直接アップロードに | 1 分 18 秒（ipa は 8.9MB） | 5 秒 | altool 自体の待ちが大半だった |
| 1Password から読む | ― | 約 2 秒増えた | 各ジョブで CLI の導入 0〜2 秒と読み込み 1〜2 秒。エクスポートを待つ間に重なる |

採らなかった手もある。macOS への Unity のインストール結果をキャッシュする手は、復元に 2 分 34 秒かかって速くならず、gtar が拡張属性を落としてライセンスのクライアントの署名検証も壊れた。DerivedData を残す手は、IL2CPP が毎回すべてをリビルドするので効かず、Xcode のコンパイルキャッシュも 10〜20 秒しか縮めなかった。エクスポートを待つ間に ibtool を空打ちしてローンチスクリーンの storyboard を速くする手は、65 秒と 66 秒で差がなかった。Managed Stripping Level を上げる手は、反射を使う UniVRM や ChatdollKit の動きを変えうるので導入していない。Apple の処理（ipa が 8.9MB でも 48MB でも同じくらいばらつく）と、Unity のイメージの取得（5.6GB の取得と展開。展開は既に並列）は、こちらからは縮められない。アセットストアの unitypackage を、Unity の公式の -importPackage で丸ごとインポートする手も、要る 2 つのファイルだけを写すいまの手より遅い。-importPackage は -executeMethod と同じ実行に並べるとエクスポートのほうが先に走るので、インポートだけのために Unity をもう 1 回実行する必要があり、2026-12-14 の計測でその実行に 94 秒かかった（Library のキャッシュが当たらない回。当たる回でも実行 1 回分は増える）。Unity の有効化・エクスポート・返却を、GameCI の game-ci/unity-builder（v6）に任せる手も採らない。GameCI の文書のとおり、workflow の環境変数は Unity に渡らず、-customParameters のコマンドラインで渡すことになるので、エクスポートに渡している APP_TOKEN などのシークレットがコマンドラインに載り、Assets/SrdCompanion/Editor/BuildIOS.cs の受け取り方も変わる。GameCI はイメージをそのステップの中で取るが、いまは unity.sh pull-start で先に取り始め、2026-12-14 のデプロイでは取得 74 秒のうち 36 秒がほかのステップと重なって隠れていたので、その 36 秒が export ジョブに乗る。Library のキャッシュは GameCI でも actions/cache を自分で足す作りで、ライセンス素材を含むので暗号化は残る。Unity の出力のシリアルやアクセストークンを伏せる処理を GameCI が持つかは、文書には書かれていない。

## バックエンドが自宅のホストにデプロイされるまで

backend/ を変えて main に push すると、[backend-image.yml](../.github/workflows/backend-image.yml) がイメージを作り、GHCR（公開）に `latest`、コミットの SHA、backend/ の中身から決まる `tree-<ハッシュ>` のタグで置く。イメージにシークレットは含めない。自宅のホストは 2 分ごとに main の backend/ だけを取り、同じハッシュの `tree-` のイメージを取れたときだけ、compose とイメージをいっしょに切り替える。compose にはそのタグを `BACKEND_TAG` で渡し、`latest` はホストでは使わない。イメージが出来る前に新しい compose を取得し、古いイメージで動いてしまうのを防ぐためである。push から新しい版が動き出すまでは約 2 分 15 秒（CI が約 40 秒、残りは timer の待ち）。動いている版は `/health` の `revision` で見分けられる。バックエンドの中身は [backend.md](backend.md) にある。

```mermaid
sequenceDiagram
  autonumber
  participant D as 開発者
  participant G as GitHub（main）
  participant A as GitHub Actions
  participant R as GHCR（公開）
  participant H as 自宅のバックエンド用ホスト
  D->>G: backend/ を変えて push
  G->>A: backend-image.yml をトリガー
  A->>R: イメージを push（latest、SHA、tree-<ハッシュ>）
  loop 2 分ごと（systemd timer）
    H->>G: main の backend/ を git fetch（認証なし）
    H->>R: 同じハッシュの tree- のイメージを pull（認証なし）
    alt まだ無い
      H->>H: いまのまま次の回を待つ
    else 取れた
      H->>G: リリースからシークレットの暗号文を取り、自分の鍵で /run に復号
      H->>H: compose を切り替え、tree- のタグとシークレットのファイルを渡して docker compose up -d
    end
  end
```

ホストは Proxmox 上の LXC（Debian 13、nesting 有効、2 コア、2GB）で、[deploy/host/create.sh](../deploy/host/create.sh) をローカルマシンから `create.sh <Proxmox の ssh 先> <VMID> <ホスト名>` と実行すると作れる。既にある VMID なら作成を飛ばし、スクリプトの配置と仕上げだけをやり直すので、deploy/host/ のスクリプトを変えたときも同じように実行する。Docker は、Debian のパッケージではなく Docker の公式の apt リポジトリから、setup.sh に書いた版でインストールする。Debian 13 の docker-compose（2.26）は、シークレットのファイルを展開せずに渡す env_file の format: raw（Compose 2.30 から）を読めないためである。名前は avahi で LAN 内に広告され、iPhone の Safari から `/health` を開ける。ホストに置く物は次のとおり。

| 置き場所 | 中身 | 権限 |
|---|---|---|
| /etc/srdcompanion/age-key.txt | setup.sh がホストの中で作った age のプライベートキー。ホストの外には出さない | root だけが読める |
| /run/srdcompanion/api.env、relay.env | サービスごとのシークレットの暗号文を上の鍵で復号した結果。メモリ上にだけ置き、compose.yaml が env_file の format: raw で読む | root だけが読める |
| /usr/local/lib/srdcompanion/ | 取得と実行のスクリプト、systemd の unit と timer | create.sh が写す |
| /var/lib/srdcompanion/repo | main の backend/ だけを取った浅いクローン | timer が毎回 main に合わせる |

ホストを再作成したら、create.sh が最後に表示する公開鍵を [deploy/host/age-recipient.txt](../deploy/host/age-recipient.txt) に書いて main に push する。backend-secrets がその鍵あての暗号文を再生成し、ホストは次の回からシークレットを受け取れる。会話の履歴（Docker の名前つきボリューム）は、新しいホストに引き継がれず、消える。残す処理はスクリプトに無い（どの操作で消えるかは [backend.md](backend.md) の履歴の所）。

## CI の版の固定

CI で使う物の版は、ランナーのイメージの更新で黙って変わらないよう、次の所で固定している。版を上げるときは、その所だけを直して ios-testflight を 1 回実行する。

| 何の版か | 固定している所 | いまの版 |
|---|---|---|
| ランナーの OS | 各 workflow の runs-on | ubuntu-26.04、macos-26 |
| Xcode | [ios-testflight.yml](../.github/workflows/ios-testflight.yml) の xcode-select | 26.6 |
| GitHub の Action | 各 workflow の uses（コミットの SHA、横にタグ） | actions/checkout v4.4.0 など |
| fastlane | [Gemfile](../Gemfile) と [Gemfile.lock](../Gemfile.lock)（ruby/setup-ruby がインストールしてキャッシュする） | 2.242.0 |
| Ruby | [mise.toml](../mise.toml)（ruby/setup-ruby が読む） | 3.4.13 |
| pyjwt、cryptography、urllib3 | [asc-requirements.txt](../.github/scripts/ios/asc-requirements.txt)（ハッシュつき） | 2.15.1、51.0.1、2.8.0 |
| ccache | [ccache-toolchain.sh](../.github/scripts/ios/ccache-toolchain.sh)（公式の macOS 版をハッシュで確認して取る） | 4.14.4 |
| Unity のイメージ | [app/ProjectSettings/ProjectVersion.txt](../app/ProjectSettings/ProjectVersion.txt) | 6000.3.30f1 |
| 1Password の CLI | 各 workflow の install-cli-action の version | 2.42.0 |
| ios-testflight と backend-secrets の age | [mise.toml](../mise.toml)（jdx/mise-action が age だけをインストールする） | 1.4.0 |
| バックエンドのイメージの Python | [backend/Dockerfile](../backend/Dockerfile) | 3.12.16（Debian trixie） |
| 自宅のホストの Docker と Compose | [deploy/host/setup.sh](../deploy/host/setup.sh)（Docker の公式の apt リポジトリ） | Docker 29.10.2、Compose 5.8.1 |

Action をタグではなくコミットの SHA で指すのは、GitHub の公式の手引き（Security hardening の「Pin actions to a full-length commit SHA」）が、SHA を、中身が後から差し替えられない唯一の指し方として勧めているからである。タグは持ち主が別のコミットに付け替えられる。読めるよう、SHA の横にタグを書いておく。

固定していないものもある。GitHub のランナーは、OS の版を選べても、毎週更新されるイメージそのものの版は選べない。このため、ランナーに入っている python3（op-load.py は標準ライブラリだけを使い、asc.py は上の requirements で固定した venv で動く）、zstd、xcbeautify、git の版は、イメージに従う。Xcode は、GitHub がイメージから外すと xcode-select で止まるので、そのとき上げる。バックエンドのイメージは、パッチ版と Debian の版まではタグで固定し、ダイジェストでは固定しない。同じタグは Debian のセキュリティ修正を含めてリビルドされるので、それを受け取るためである。

固定してもデプロイの時間は延びない見込みである（固定した版での実測は、main にマージしたあとの最初のデプロイで取る）。ccache は、Homebrew でインストールしていた手順（ccache-toolchain.sh の全体で 14 秒）が、ハッシュで確認する 2 MB の取得になる。ruby/setup-ruby と fastlane のキャッシュの復元は ship ジョブの前半に足されるが、ship ジョブは export ジョブのアーティファクトを 3 分 41 秒待っていた（2026-12-13 のデプロイ）ので、その中に収まり、全体の時間には出ない。

## シークレット

シークレットの正は 1Password の保管庫 SrdCompanion で、オーナーが、シークレットを 1 か所で人が見て管理できることを選んだ。repo の [secrets.op.env](../secrets.op.env) には参照（op://保管庫/アイテム/フィールド、どれも ID）だけを書き、CI とローカルマシンの両方がこれを読む。GitHub に置く secret は、1Password に入るためのサービスアカウントのトークン OP_SERVICE_ACCOUNT_TOKEN だけである。自宅のホストにはシークレットを手で置かない。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  OP["1Password<br/>保管庫 SrdCompanion"]:::stock
  IOS["ios-testflight<br/>ジョブごとに要るシークレットだけを読む"]:::custom
  BS["backend-secrets<br/>ホストの公開鍵だけを受け手に age で暗号化"]:::custom
  REL["リリース backend-secrets<br/>api.env.age と relay.env.age（認証なしで取れる）"]:::stock
  HOST["自宅のホスト<br/>自分の鍵で /run に復号"]:::custom
  DEV["ローカルマシン<br/>要るシークレットだけを op inject で読む"]:::stock
  OP --> IOS
  OP --> BS --> REL --> HOST
  OP --> DEV
```

| 名前 | 使う所 |
|---|---|
| ASC_ISSUER_ID、ASC_KEY_ID、ASC_KEY_P8 | ios-testflight（ビルド番号、アップロード、デプロイの確認） |
| ASSETS_REPO_SSH_KEY | ios-testflight（素材リポジトリと match の置き場所を読む、読み取り専用のデプロイ鍵） |
| MATCH_PASSWORD | ios-testflight（match の証明書置き場のパスワード） |
| CI_ARTIFACT_KEY | ios-testflight（Library、Xcode プロジェクト、ccache のキャッシュの暗号化。age-keygen で作った age のプライベートキー） |
| UNITY_EMAIL、UNITY_PASSWORD、UNITY_LICENSE | ios-testflight（Unity の有効化。.ulf はシリアルを取り出すためだけに使う） |
| BACKEND_URL | ios-testflight（アプリに埋めるバックエンドの場所。ネットワーク構成なので repo に書かない） |
| APP_TOKEN | ios-testflight（アプリに埋める）と backend-secrets（ホストにデプロイする）。アプリとバックエンドの間の Bearer |
| ANIWAFFLE_API_KEY、CLAUDE_CODE_OAUTH_TOKEN | backend-secrets（ホストにデプロイする） |
| SENTRY_DSN_APP | ios-testflight（アプリに埋める Sentry の DSN） |
| SENTRY_DSN_BACKEND | backend-secrets（ホストにデプロイする。api と relay が使う Sentry の DSN） |

| 決めたこと | 理由 |
|---|---|
| CI はジョブごとに op inject を 1 回だけ実行して、要るシークレットをまとめて読む（[op-load.py](../.github/scripts/op-load.py)） | サービスアカウントには、アカウント全体で 1 日 1,000 回の読み書きの上限があり、op を実行するたびに認証の分も数えられる。実測で op read も op item get も 1 回 2、op inject は参照の数によらず 1 だった。公式の 1password/load-secrets-action は参照ごとに op read を実行するので、デプロイ 1 回で 40（3 つのジョブの参照が合わせて 20）、1 日 50 回で 2,000 になり上限を超える。inject ならデプロイ 1 回で 3（ジョブごとに 1）、backend-secrets 1 回で 1。CLI そのものは公式の 1password/install-cli-action でインストールする |
| match のパスワードとアーティファクトの暗号化の鍵は、それぞれ独立したシークレットにする | デプロイ鍵から導くと、デプロイ鍵を入れ替えたときに match の暗号まで解けなくなる結びつきが、外から読めない |
| 自宅のホストは自分の中で age の鍵を作り、公開鍵だけを repo に置く。暗号文はリリースのアセットに置き、ホストが取りに行く | 自宅の LAN は外から開けず、ホストにシークレットを手で置かない。GHCR ではなくリリースにしたのは、GHCR の新しいパッケージは非公開で作られて公開に変える API がなく、リリースならホストが curl 1 本で取れるため |

シークレットを足すときは、1Password に項目を作り、secrets.op.env に 1 行足して、使うジョブの op-load.py の引数に名前を足す。ホストにデプロイするなら、[backend-secrets.yml](../.github/workflows/backend-secrets.yml) の API_SECRETS か RELAY_SECRETS（使うサービスの方）に足す。1Password の値を変えたら、ホストにデプロイする物は backend-secrets を手で実行し直す。ホストにデプロイするファイルはサービスごとに分け（api.env と relay.env）、`NAME=値` の形のまま、compose.yaml の env_file の format: raw で読ませる。raw は値を展開も解釈もしないので、`$` や引用符を含む値もそのまま渡る。1 行に 1 つの値なので、改行を含む値はデプロイできない。

## ログ収集

実機とホストで起きたことは、Sentry に集めて見る。ログはそれぞれの言語の標準の出し方で出し、Sentry の SDK がそれを拾って送る。アプリの Swift プラグインは os.Logger、Unity の C# は Debug.Log、バックエンドの api と relay は Python 標準の logging で出す。アプリは Sentry の Unity SDK（sentry-unity）、バックエンドは Python SDK（sentry-sdk）で送る。SDK のインストール方法と初期化は、アプリは app/ の中、バックエンドは [backend.md](backend.md) にある。

DSN はアプリ用とバックエンド用の 2 つで、シークレットと同じく 1Password の項目 Sentry DSN app と Sentry DSN backend が正である。SENTRY_DSN_APP は、ios-testflight の export ジョブが読み、BACKEND_URL や APP_TOKEN と同じく環境変数で Unity のエクスポートに渡す。SENTRY_DSN_BACKEND は、backend-secrets が API_SECRETS と RELAY_SECRETS の両方に書いて自宅のホストにデプロイし、compose.yaml の env_file で api と relay に入る。2 つの項目には本物の DSN が入っていて、アプリとバックエンドのイベントとログは Sentry の組織 tmp-on に届いている。最初は https://0000000000000000000000000000000a@o0.ingest.sentry.io/0 という、形式だけ正しく、どこにもイベントを送らない仮の DSN を入れていた。DSN を替えるときは項目の値を入れ替えるだけで、secrets.op.env の参照は変えない。仮の値を渡すための入力を ios-testflight の workflow_dispatch に足さなかったのは、本物に替えたあとに使われない入力が残るからである。

アプリでは、Sentry の Unity SDK がシーンを読む前に初期化される。C# の例外と Debug.LogError は Sentry のイベントに、Debug.Log と警告は構造化ログ（Logs）になる。設定は app/Assets/SrdCompanion/Editor/SentryConfig.cs がビルドのたびにコードで作る。リリース名は srdcompanion@<版>+<ビルド番号>、環境名は testflight なので、どのビルドのログかを Sentry で絞れる。Swift の os.Logger は Sentry に送られない。そのため SrdSpeech.swift の出来事（許可、認識モデル、音声のセッション、マイクの状態、エラー）は、C# へのコールバックを経て SpeechAnalyzerListener が Debug.Log に出し、構造化ログとして記録される。os.Logger の方は subsystem com.ymat19.srdcompanion（category は permission、audio、speech）で、iPhone を Mac につないだときの Console で読める。

Sentry の認証トークンは CI に渡さず、dSYM や IL2CPP の行番号の情報は Sentry に送らない。ネイティブのクラッシュのスタックは記号化されずアドレスのままになるが、デプロイの速さ（dSYM を作らない）を保ち、Sentry に書き込めるシークレットを CI に増やさないことを選んだ。

送らないものは、SpeechAnalyzer が認識した文字、会話の本文（利用者の発話と Claude の返答）、APP_TOKEN や match のパスワードなどのシークレットである。会話の中身はオーナーの私的な話で、外のサービスに出さない。ログには、出来事の名前、秒数、状態、エラーの種類だけを書く。
