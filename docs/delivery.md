# デプロイ

アプリを TestFlight にデプロイする経路と、バックエンドを自宅のホストにデプロイする経路、および、両方の経路で使うシークレットの保管場所をまとめる。自動化するのはデプロイだけで、テストは実行しない。アプリとバックエンドの役割分担は [architecture.md](architecture.md) に、ローカルマシンでの手順は [development.md](development.md) に書いている。

## 全体

アプリは、main へのプッシュで ios-testflight が実行され、TestFlight にデプロイされる。レビューに合格した変更が、デプロイの指示を待って止まらないようにするためである。対象は、app/ か、ios-testflight が使うファイル（.github/workflows/ios-testflight.yml、.github/scripts/ios/、.github/scripts/op-load.py、secrets.op.env、Gemfile、Gemfile.lock、mise.toml）を変更したプッシュだけである。mise.toml と secrets.op.env は、バックエンドと共用である。そのため、バックエンドのためにこの 2 つを変更したプッシュでも、ios-testflight は実行される。docs や README だけのプッシュでは、実行されない。main にマージする前のブランチは、手動でトリガーする。バックエンドは、main へのプッシュでイメージがビルドされ、自宅のホストが 2 分ごとに自分で取得する。自宅の LAN を外部に公開せず、公開リポジトリに自宅用のランナーも登録しないためである。シークレットの正本は 1Password で、どちらの経路も 1Password から読み込む。

```mermaid
flowchart LR
  classDef stock fill:#e4e6ea,stroke:#8a919c,color:#1b2230
  classDef config fill:#d6f0dc,stroke:#3f8a55,color:#1b2230
  classDef custom fill:#cfe3ff,stroke:#2a63c7,color:#1b2230
  RUN["main に push（app/ などの変更）<br/>または手動でトリガー<br/>gh workflow run ios-testflight.yml"]:::stock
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

main へのプッシュ（対象は「全体」に書いたファイル）で実行される。この場合は、IMERIS をインポートし、TestFlight にアップロードする。手動では、`gh workflow run ios-testflight.yml -R ymat19/SrdCompanion --ref <ブランチ>` でトリガーする。ブランチを指定できるため、main にマージする前のコードもデプロイできる。手動の場合、インポートする VRM は、`-f avatar=<名前>` で選択できる（既定は IMERIS。切り替えの本実装は、ロードマップの 6 で行う）。[ios-testflight.yml](../.github/workflows/ios-testflight.yml) には、実行のタイミング、使うランナー、キャッシュの対象だけを書き、処理は [.github/scripts/ios/](../.github/scripts/ios/) のスクリプトに実装している。export と ship は同時に開始し、confirm は export の完了後に開始する（confirm は `needs: export` を指定しており、ビルド番号を export から受け取る）。

TestFlight にデプロイするビルドには、オーナーが確認中のアプリの変更を、必ずすべて含める。オーナーは、番号の新しいビルドを最新としてインストールする。そのため、内容の古いビルドが新しい番号でデプロイされると、オーナーは、確認中の変更を古いコードで確認することになる（ビルド 328 で発生した。328 は期限切れにした）。

このため、デプロイの処理（ワークフロー、スクリプト、暗号化、アップロード）を検証するときは、TestFlight にビルドをデプロイしない。export だけを実行するか、アップロードの直前までを実行して確認する。検証は、main にマージする前のブランチで行う。ワークフローとスクリプトの変更を main にプッシュすると、アップロードまで実行されるためである。アップロードの直前までは、`-f no_upload=true` を付けて手動でトリガーすると実行できる。この場合、ship の App Store Connect へのアップロードと、confirm のジョブをスキップする。署名、IPA の作成、ccache のキャッシュの保存までは実行する。run の名前は「ios-testflight（アップロードなし）」になる。

ビルド番号の採番（asc.py の next-build-number）は、App Store Connect のビルド一覧を読むだけで、何も作成しない。アップロード（buildUploads を作成する処理）はスキップする。したがって、アップロードしない run は、App Store Connect にビルドを作成しない。署名の match は readonly で、git に保存した証明書とプロファイルを読むだけである。ただし、run の番号は 1 つ進むため、次の本番のビルド番号は 1 つ飛ぶ（Apple の規則は、前の番号より大きいことだけである）。

アップロード処理そのものを変更するときだけは、ビルドがデプロイされることを避けられない。その場合は、アプリを次回デプロイするブランチにその変更をマージし、その 1 回のデプロイで確認する。

| ジョブ | ランナー | すること | 1Password から読むシークレット |
|---|---|---|---|
| export | Linux | 素材リポジトリから、VRM、待機アニメーション、試聴用の音声などをコピーする（コピーの対象は assets.txt に書く）。ビルド番号を run の番号から決定する。Unity 入りのイメージ（unityci/editor。バージョンは ProjectVersion.txt に従う。取得元は mirror.gcr.io、docker.io、クレデンシャルを付けない docker.io の順に試す）でライセンスを有効化し、iOS の Xcode プロジェクトへエクスポートして、ライセンスを返却する。アプリに埋め込むバックエンドの URL と Bearer、Sentry の DSN も Unity に渡す | ASC_*、ASSETS_REPO_SSH_KEY、CI_ARTIFACT_KEY、UNITY_*、BACKEND_URL、APP_TOKEN、SENTRY_DSN_APP |
| ship | macOS | export と並行して、fastlane match（readonly）で、署名用の証明書とプロファイルをキーチェーンにインポートする。export のジョブが Xcode プロジェクトを用意したら、Unity-iPhone にプロファイルを適用して ipa を作成し、App Store Connect API の build uploads で直接アップロードする。Apple の処理は待たない。署名の有効期限を、ジョブのサマリーに出力する | ASC_*、ASSETS_REPO_SSH_KEY、MATCH_PASSWORD、CI_ARTIFACT_KEY |
| confirm | Linux | Apple の処理が完了し、内部グループ「Internal」のテスターが利用できる状態になったことを確認して、サマリーに出力する。ship が失敗した場合は、すぐに停止する | ASC_* |

内部グループ「Internal」は、すべてのビルドを自動で受け取る。そのため、処理が完了した時点で、iPhone の TestFlight からインストールできる。トリガーからインストールできるまでの時間は 6〜7 分前後で、そのうち Apple の処理が 1 分 20 秒〜3 分ほどを占める。

```mermaid
sequenceDiagram
  autonumber
  participant G as main への push か、手動のトリガー
  participant L as export（Linux）
  participant M as ship（macOS）
  participant A as App Store Connect
  participant C as confirm（Linux）
  G->>L: トリガー
  G->>M: 同時にトリガー
  L->>A: 最新のビルド番号を聞き、run の番号 + 283 と比べて大きい方を採る
  L->>L: Unity のイメージを取得（裏で開始）、素材をコピーする
  M->>M: fastlane match（readonly）でキーチェーンを用意
  L->>L: 有効化 → iOS へエクスポート → 返却
  L->>M: Xcode プロジェクトを暗号化し、アーティファクトで渡す（受け取ったら消す）
  M->>M: プロファイルを当て、Xcode で ipa を作る
  M->>A: build uploads API で直接アップロード
  C->>A: 10 秒ごとに処理の状態を見る
  A-->>C: VALID・IN_BETA_TESTING
```

VRM とアセットストアの素材は、ライセンス上、公開リポジトリに置けない。そのため、export が素材リポジトリからコピーするだけにし、コピー先は .gitignore で除外する。

公開リポジトリでは、Actions のアーティファクトは、ログインしていれば誰でもダウンロードできる。キャッシュは、フォークからの PR でも読める。そこで、次のものは、age を使い、CI_ARTIFACT_KEY の鍵で暗号化してから保存する（age は認証付き暗号で、改変されたデータは復号時にエラーになる）。対象は、素材を含む Unity の Library と Xcode プロジェクト、および、IL2CPP が素材から生成したオブジェクトを含む ccache のキャッシュである。ccache のキャッシュは、展開や暗号化に失敗しても、ccache なしでビルドを続行し、ship を失敗にしない。ジョブ間で受け渡すアーティファクトは、ship が受け取った直後に削除する。

Unity は、ライセンスの有効化時に、最後のグループだけを伏せたシリアルをログに出力する。これはシークレットそのものではないため、マスクでは隠れない。そこで、Unity の出力はすべてフィルターに通して伏せる。ライセンスクライアントが出力するアクセストークンの先頭部分と、マシンやセッションの ID も、同じフィルターで伏せる。

異なるブランチのデプロイは、並行して実行される。同じブランチを続けてトリガーした場合と、main へのプッシュが続いた場合は、実行中の run を止めず、後の 1 本を待機させる（concurrency の group をブランチごとにし、cancel-in-progress を false にしている。GitHub は待機中の run を 1 本しか保持しないため、3 本目が始まると、待機していた 2 本目はキャンセルされる）。最後まで待機していた run が、最新のコミットをビルドするので、キャンセルされた run の変更も、そのビルドに含まれる。cancel-in-progress を true にしない理由は、App Store Connect へのアップロードの途中で run を止めないためである。

このため、ビルド番号を「App Store Connect の最新 + 1」にはしない。同時に実行される 2 本が同じ最新の番号を読み、同じ番号になるからである。代わりに、run ごとに一意で増加する run の番号に、283 を加える（283 は、切り替えた時点の最新 317 が run 34 のビルドで、次の run 35 から 318 に続くように選んだ値である）。ワークフローを再作成して run の番号が戻ったときに番号が下がらないよう、最新 + 1 を下限にする。

Apple の規則（TN2420）では、同じバージョンの中で、新しくアップロードする番号は、以前にアップロードした番号より大きくなければならない。ほぼ同時にトリガーした 2 本で、後からトリガーした方が先にアップロードを終えると、先にトリガーした方は、番号が小さいという理由で拒否される。その場合は、asc.py の upload が理由を出力して停止する。再実行すれば、新しい番号で成功する。

### ビルドが PROCESSING のまま止まったとき

アップロードしたビルドが、App Store Connect で PROCESSING のまま進まないことがある。2026-12-14 には、ビルド 329 が、アップロード後 70 分以上 PROCESSING のままで、errors は空だった。内容を変えずに 337 として再アップロードすると、5 分で処理が完了した。Apple の開発者フォーラムにも、同じ症状の報告がある（[807622](https://developer.apple.com/forums/thread/807622)、[812681](https://developer.apple.com/forums/thread/812681)、[772880](https://developer.apple.com/forums/thread/772880)）。807622 では、App Store Connect のエンジニアが Apple 側の問題として扱い、続く場合は Feedback Assistant に報告するよう案内している。ただし、原因は示されていない。ビルド番号だけを変えた再アップロードについては、成功した報告と、成功しなかった報告の両方がある。

この日は、1 回の停滞だけを根拠に、設定（External Accessory のキー）が原因だと推測した。そして、そのキーを削除したビルドをデプロイし、1 時間半を無駄にした。ビルドが止まったときは、次の順に進める。

| 順 | すること | 理由 |
|---|---|---|
| 1 | buildUploads の state、errors、warnings を読む | errors があれば、それが原因である |
| 2 | errors が空のまま 15 分以上 PROCESSING が続く場合は、Apple の System Status と、開発者フォーラムの直近の報告を確認する | Apple 側の停滞は、System Status が正常のままでも発生している（812681） |
| 3 | アプリの内容と設定を変えずに、ビルド番号だけを変えて再アップロードする | 原因が自分たちのビルドにあるのか、Apple 側にあるのかを切り分けるため。設定を削除したり、変更する要素を増やしたりしない |
| 4 | 再アップロードも止まる場合、または停滞が繰り返される場合は、Feedback Assistant に、ビルド番号とアップロードの時刻を添えて報告する | オーナーの名前で報告するため、報告の前にオーナーに確認する |

原因が確定するまでは、報告にも docs にも「原因」と書かない。

### VALID のあと内部テスターが利用できる状態にならないとき

2026-12-15 のビルド 358 では、アップロード（03:59:09、日本時間）から VALID（04:14:46）までに約 15 分かかった（それまでのビルドは約 4 分）。VALID になったあとも、約 8 分半、内部テストの状態が READY_FOR_BETA_TESTING のままだった。IN_BETA_TESTING になったのは 04:23:19 で、アップロードから約 24 分後だった。

当時の confirm（run 49363847853）は、内部テストの状態を、`GET /v1/builds?include=buildBetaDetail` の included から読んでいた。included は、`GET /v1/builds/{id}/buildBetaDetail` より遅れて埋まることがある（ビルド 471 では、このエンドポイントが IN_BETA_TESTING を返したときも、included が空だった。Item 60）。そのため、上の約 8 分半と約 24 分は、Apple の処理時間ではなく、included の遅れを含む可能性がある。現在の confirm は、`GET /v1/builds/{id}/buildBetaDetail` の internalBuildState で判定し、ログの各行に included の値も並べて出す。

この間に API で取得した事実は、次のとおりである（読み取りだけで、書き込みはしていない）。

- 内部グループへの割り当ては、asc.py ではなく、App Store Connect が自動で行う。内部グループ Internal は、すべてのビルドを自動で受け取る設定（hasAccessToAllBuilds=True）になっている。
- 358 は、VALID になっても Internal に含まれていなかった。IN_BETA_TESTING になったビルド 355 と比較して、異なっていたのはこの 1 点だけだった。usesNonExemptEncryption（False）、暗号化の申告、buildAudienceType は同じだった。
- buildUploads の state は、PROCESSING のあと COMPLETE になり、errors は空だった。warnings は、2027 年 4 月から iOS 27 SDK が必須になるという予告（90725）だけだった。
- Apple の Developer System Status では、App Processing、App Upload、TestFlight のいずれにも、事象の表示が無かった。開発者フォーラムにも、同じ症状の直近の報告は無かった。

こちらの設定とコードは変更せずに待ったところ、自動の割り当てが遅れて実行された。原因は分かっていない。VALID から 20 分たっても内部グループに含まれない場合は、App Store Connect API の POST /v1/betaGroups/{id}/relationships/builds（本文は、data の要素に type=builds と id を指定する。成功すると 204 が返る）で、そのビルドを Internal に追加する。これは、画面から手動で追加するのと同じ操作で、あとで割り当てを解除できる。この方法は、358 ではまだ使っていない。confirm のジョブは、VALID から 45 分たっても IN_BETA_TESTING にならないと、失敗と表示される。その場合は、`GET /v1/builds/{id}/buildBetaDetail` の internalBuildState が IN_BETA_TESTING になったことを確認してから、confirm のジョブだけを再実行する（Re-run failed jobs）。run 全体は再実行しない。confirm が `GET builds/{id}/buildBetaDetail: HTTP 4xx` で失敗した場合も、同じ確認をしてから、confirm のジョブだけを再実行する（confirm は 4xx をリトライせず、その場で失敗にする。ビルド 472 と過去 6 件の run では、4xx は返っていない。Item 60）。

### ship にランナーが付かないとき

ship（macos-26、arm64）に GitHub のランナーが割り当てられず、queued のまま 15 分たつと、GitHub が ship をキャンセルする。2026-12-14 00:11 から 12-17 03:03 まで（日本時間）に作成された ios-testflight の run のうち、ship のジョブがある run は 113 件だった。1 回目の ship の状態は、次のとおりである。

| 1 回目の ship | run の件数 |
|---|---|
| queued から 1 分以内に開始した | 77 |
| queued から 5 分 4〜5 秒後に開始した | 8 |
| queued から 10 分 6 秒後に開始した（run 49538285879） | 1 |
| ランナーが割り当てられないまま、キャンセルされた | 27 |

27 件のうち 4 件は、export の完了前に run ごとキャンセルされた。1 件（ビルド 349）は、export の成功後にキャンセルされ、再実行されなかった。残りの 22 件は、再実行された。2 回目の ship は、9 件で 10 秒以内に開始し、6 件で約 5 分後に開始し、1 件で 54 秒後に開始した。残りの 6 件では、2 回目の ship にもランナーが割り当てられなかった（GitHub のキャンセルが 2 件、cancel が 4 件）。

次の表は、このうち 4 件の時刻である（時刻は日本時間）。ビルド 348 と 352 は、1 回目の ship を GitHub がキャンセルした 2 件で、再実行すると数秒で割り当てられた。ビルド 437 は、再実行の 5 分 11 秒後に ship が開始した。ビルド 439 は、cancel と再実行を 2 回行っても割り当てられず、GitHub が 3 回目の ship をキャンセルしたあとの再実行で開始した。

| ビルド | ship が queued になった時刻 | GitHub の取り消し | export の成功 | やり直し |
|---|---|---|---|---|
| 348（run 49288494973） | 12-14 21:40:58 | 21:55:59 | 21:46:11 | 21:57:07 に rerun、4 秒後に ship が開始 |
| 352（run 49342075061） | 12-15 02:00:22 | 02:15:24 | 02:04:46 | 02:15:48 に rerun、5 秒後に ship が開始 |
| 437（run 49827727797） | 12-17 00:04:34 | なし（00:12:37 に cancel） | 00:09:40 | 00:12:49 に rerun、5 分 11 秒後の 00:18:00 に ship が開始 |
| 439（run 49866865635） | 12-17 03:03:26 | 03:26:03（3 回目の ship） | 03:08:24 | 03:08:39 に cancel、03:08:55 に rerun。03:10:43 に cancel、03:10:57 に rerun。03:26:18 に rerun、9 秒後に ship が開始 |

キャンセルされた ship には、注記「Due to capacity constraints, jobs targeting macOS arm64 runners may experience longer queue times.」と、失敗の理由「The job was not acquired by Runner of type hosted even after multiple attempts」が付いていた。GitHub 側で arm64 のランナーを割り当てられない問題であり、こちらでは解決できない。

このため、15 分後のキャンセルを待たない。export が成功した時点で ship がまだ queued（ジョブの runner_name が空）であれば、次の順に進める。上の 22 件のうち、348 と 352 を除く 20 件は、export の成功後に ship を cancel して再実行した run である。この 20 件のうち 7 件は、2 回目の ship が 10 秒以内に開始し、15 分のキャンセルを待たずに済んだ。437 と 439 を含む残りの run では、再実行のあとも、ランナーの割り当てを待った。

1. export の conclusion が success であることを確認する。export の完了前に cancel すると、export も停止し、ビルド番号と成果物が残らない。
2. キャンセルの直前に、`gh run view <run> -R ymat19/SrdCompanion --json jobs` で ship の status を読み直す。queued で、ランナーが割り当てられていないときだけ、`gh run cancel <run> -R ymat19/SrdCompanion` で run をキャンセルする。監視からの通知は数十秒前の状態を示すため、通知を根拠にキャンセルしない（2026-12-15 に、通知のあとでランナーが割り当てられて実行を開始していた ship をキャンセルし、割り当て待ちに戻してしまった）。confirm も同時に停止する。
3. run が completed になったら、`gh run rerun <run> --failed -R ymat19/SrdCompanion` で再実行する。キャンセルされた ship と confirm だけが再実行され、export の成果物（保持期間は 1 日）とビルド番号は、そのまま使われる。

ship が、成果物を受け取ったあとに失敗した場合は、`--failed` で再実行しても成果物は無い。ship は成果物をダウンロードした直後に削除するためである。このとき、[receive-artifact.sh](../.github/scripts/ios/receive-artifact.sh) は待たずに失敗し、「export は success で終わったが、成果物 xcode が無い」と出力する。この出力が出たら、`gh run rerun <run> -R ymat19/SrdCompanion`（`--failed` を付けない）で、run 全体を再実行する。

別のラベルも試したが、採用しない。2026-12-15 に、ブランチで ship を macos-26-intel（Intel、4 CPU。Xcode 26.6 を含む無料のラベル）に変更して、1 回実行した。ランナーは 12 秒で割り当てられたが、ship には 15 分 42 秒かかり、arm64 の 4 分 36 秒より 11 分遅かった。ipa の作成に 11 分 2 秒かかり（arm64 は 1 分 58 秒）、arm64 で保存した ccache のキャッシュは、509 件中 1 件もヒットしなかった。arm64 が 15 分待たされる場合と同程度の時間がかかるうえ、キャッシュのキーもアーキテクチャごとに分ける必要がある。ccache（GitHub の ccache/ccache の Releases にある macOS 用のバイナリは、x86_64 と arm64 のユニバーサルバイナリ）と署名は Intel でも動作し、作成された ipa は arm64 だった。Xcode 26.6 を含むほかのラベル（-large、-xlarge）は、GitHub の Team か Enterprise Cloud のプランが必要である。macos-15 系のイメージには、Xcode 26.6 が含まれていない（[actions/runner-images](https://github.com/actions/runner-images)、[GitHub-hosted runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)）。

### 速くした手と、採らなかった手

2026-12-13 に、トリガーから、TestFlight でインストールできるようになるまでの時間を短縮した。フェーズ 0 の空のアプリでは、11 分 8 秒から 4 分 58 秒になった。フェーズ 1 で UniVRM と ChatdollKit を追加すると 10 分 25 秒に戻ったが、これを 6 分 15 秒〜6 分 58 秒にした。

| 手 | 前 | 後 | 理由と根拠 |
|---|---|---|---|
| Apple の処理を macOS で待たない | 処理待ちの 2 分 35 秒が run に含まれる | 0 秒（confirm が並行して確認する） | 内部グループが自動で受け取るため、待たなくても、内部テスターが利用できる状態になる |
| Unity のエクスポートを Linux に移し、macOS と並行させる | Xcode 開始まで 4 分 30 秒 | 2 分 36 秒 | macOS に Unity をインストールすると 3 分 40 秒かかる。Linux なら、エディター入りのイメージを 1 分半ほどで取得できる |
| Library をキャッシュする | エクスポート 1 分 0 秒 | 18 秒 | キャッシュのキーは、Packages と ProjectSettings のハッシュである。内容が変わったときだけ保存し直す。キャッシュはブランチごとに分かれるため、別のブランチの初回には使えない |
| dSYM を作らない | 15 秒 | 0 秒 | MVP の間は、クラッシュのシンボリケーションよりも、デプロイの速度を優先する |
| IL2CPP のコード生成をサイズ優先に | C++ のビルド 1 分 44 秒 | 1 分 27 秒 | 生成される C++ が減る |
| IL2CPP の C++ を最適化なし（Debug 構成）でビルド | C++ のビルド 1 分 28 秒 | 28 秒 | 実行速度は低下するが、MVP の間はデプロイの速度を優先する |
| IL2CPP のコンパイラに ccache を挟む | フェーズ 1 の ipa 作成 3 分 58 秒（うち C++ 2 分 20 秒） | 51〜67 秒（416 件すべてヒット） | 生成された C++ の内容のハッシュで再利用するため、再エクスポートでタイムスタンプが変わっても有効である。C# を変更した run では、変更された部分（実測 18 件）だけが再ビルドされる。キャッシュ（ccache の集計で 0.5GB、Actions のキャッシュで 478MB）は、素材から生成したオブジェクトを含むため、暗号化して保存する。暗号化に切り替えたあと、アップロードなしの実行（`-f no_upload=true`）で 2 回測定した（2026-12-15、run 49411831624 と 49417003076）。1 回目はキャッシュが無く、ipa の作成 331 秒（509 件すべてミス）、pack 3 秒、save 4 秒で、暗号化したキャッシュは 141.6MB だった（ccache の集計で 0.1GB。平文のときは、古いバージョンのエントリーがたまって 0.5GB だった）。2 回目は、restore 5 秒、unpack 1 秒、509 件すべてヒットで ipa の作成 147 秒、pack 2 秒、save 4 秒、ship 249 秒だった（暗号化前の 364・362・358 は、202・203・290 秒）。暗号化で増えた時間は、unpack と pack を合わせて 3 秒ほどだった。キャッシュは、run ごとに新しいキーで保存する。ccache の上限（以前は 1500M を指定）までは、使わなくなったエントリーも残るので、2026-12-17 には、ccache の集計で 0.5 / 1.5 GB、暗号化したキャッシュで 436MB（run 49954919238）まで増えていた。そのため、ipa を作れた ship では、保存の前に、その ship で使わなかったエントリーを `ccache --evict-older-than <ジョブの開始からの秒>s` で消す（hendrikmuhs/ccache-action の evict-old-files: job と同じ処理）。上限は ccache の既定値（5 GiB）である。キャッシュのサイズとヒットの数は、ship の `ccache --show-stats` と、ccache-pack のステップの「Removed files」で確認する |
| gym をやめ、xcodebuild を直接呼ぶ | 前処理 約 30 秒 | 0 秒 | gym は、毎回 resolvePackageDependencies と showBuildSettings を実行していた |
| アップロードを altool から build uploads API での直接アップロードに | 1 分 18 秒（ipa は 8.9MB） | 5 秒 | altool 自体の待ち時間が大半だった |
| 1Password から読む | ― | 約 2 秒増えた | 各ジョブで、CLI のインストールに 0〜2 秒、読み込みに 1〜2 秒かかる。エクスポートを待つ時間と重なる |

採用しなかった方法もある。

macOS への Unity のインストール結果をキャッシュする方法は、復元に 2 分 34 秒かかり、速くならなかった。また、gtar が拡張属性を保存しないため、ライセンスクライアントの署名検証も失敗した。

DerivedData を保持する方法は、IL2CPP が毎回すべてをリビルドするため、効果が無かった。Xcode のコンパイルキャッシュも、10〜20 秒しか短縮しなかった。

エクスポートを待つ間に ibtool を空実行して、ローンチスクリーンの storyboard の処理を速くする方法は、65 秒と 66 秒で、差が無かった。

Managed Stripping Level を上げる方法は、リフレクションを使う UniVRM や ChatdollKit の動作を変えるおそれがあるため、導入していない。

Apple の処理（ipa が 8.9MB でも 48MB でも、同じ程度にばらつく）と、Unity のイメージの取得（5.6GB の取得と展開。展開はすでに並列である）は、こちらでは短縮できない。

アセットストアの unitypackage を、Unity 公式の -importPackage で一括してインポートする方法も、必要な 2 つのファイルだけをコピーする現在の方法より遅い。-importPackage は、-executeMethod と同じ実行に指定すると、エクスポートのほうが先に実行される。そのため、インポートだけのために、Unity をもう 1 回実行する必要がある。2026-12-14 の計測では、その実行に 94 秒かかった（Library のキャッシュがヒットしない回の値である。ヒットする回でも、実行 1 回分の時間は増える）。

Unity の有効化、エクスポート、返却を、GameCI の game-ci/unity-builder（v6）に置き換える方法も、採用しない。GameCI の文書によると、ワークフローの環境変数は Unity に渡らず、-customParameters のコマンドラインで渡すことになる。その場合、エクスポートに渡している APP_TOKEN などのシークレットがコマンドラインに現れ、Assets/SrdCompanion/Editor/BuildIOS.cs での受け取り方も変わる。GameCI は、イメージをそのステップの中で取得する。現在は、unity.sh pull-start で先に取得を開始している。2026-12-14 のデプロイでは、取得の 74 秒のうち 36 秒が、ほかのステップと並行していた。GameCI にすると、その 36 秒が export ジョブに加わる。Library のキャッシュは、GameCI でも actions/cache を自分で追加する必要がある。ライセンスの制約がある素材を含むため、暗号化も引き続き必要である。Unity の出力に含まれるシリアルやアクセストークンを伏せる処理が GameCI にあるかどうかは、文書に書かれていない。

unity.sh pull-start は、unityci/editor を、mirror.gcr.io（Google が提供する Docker Hub のキャッシュ）、docker.io、クレデンシャルを付けない docker.io の順に取得し、最初に取得できたイメージに `docker tag` で `unityci/editor:<タグ>` の名前を付ける。どの取得元から取得したか、どの取得元で失敗したかは、pull-wait のログに出力する。2026-12-16 20:43 UTC 以降の run で、GitHub-hosted runner の docker pull が Docker Hub に「authentication required - incorrect username or password」で拒否され、export が失敗したためである（Item 55）。mirror.gcr.io は、Google の文書（Pull cached Docker Hub images）のとおり、キャッシュの保持を保証しない。キャッシュに無いタグは Google が Docker Hub から取得するので、Unity のバージョンを上げた直後や Docker Hub 全体の障害では、この対応は効かない場合がある。取得元ごとのタイムアウトは無く、取得全体の上限は pull-wait の `timeout-minutes: 6` である。

3 番目の取得元は、Docker CLI の環境変数 DOCKER_CONFIG に、mktemp -d で作った空のディレクトリを渡して `docker pull` する。そのコマンドだけが、ランナーの ~/.docker/config.json を読まない。取得後に、そのディレクトリを削除する。2026-12-16 の事象では、拒否されたのが GitHub-hosted runner に事前設定された Docker Hub のクレデンシャル（actions/runner-images の issue 15549）だったと推測しているためである（確定していない）。docker logout は使わない。logout はランナーの config.json からクレデンシャルを削除し、後続のステップにも影響する。pull-start は取得の前に、config.json の `auths` のキー名（レジストリのホスト名）と、`credsStore`、`credHelpers` の有無だけを pull-wait のログに出力する。値は出力しない。

クレデンシャルを付けない取得は、Docker Hub が匿名の取得に IP アドレスごとに設ける上限を受ける。GitHub-hosted runner は、IP アドレスを他の利用者と共有する。ほかの利用者が取得して上限に達していれば、3 番目の取得も失敗する。そのため、3 番目は先頭に置かない。3 番目から取得した場合は、`::warning::` でワークフローのアノテーションに出力する。前の 2 つが別の原因で失敗し続けても、気づけるようにするためである。auth.docker.io のロックが IP アドレスに対するものであれば、3 番目の取得も失敗する。

## バックエンドが自宅のホストにデプロイされるまで

backend/ を変更して main にプッシュすると、[backend-image.yml](../.github/workflows/backend-image.yml) がイメージをビルドし、コミットの SHA のタグで GHCR（公開）にプッシュする。続けて [backend/check_image.sh](../backend/check_image.sh) を実行し、すべて通ったときだけ、`latest` と、backend/ の内容から決まる `tree-<ハッシュ>` のタグを付ける。イメージにシークレットは含めない。自宅のホストは、2 分ごとに main の backend/ だけを取得する。同じハッシュの `tree-` のイメージを pull できたときだけ、compose とイメージを同時に切り替える。deploy.sh は、pull の前に `docker buildx imagetools inspect` でタグを GHCR に問い合わせる。応答が `<参照>: not found`（タグがまだ無い）なら、いまのまま次の回を待ち、成功で終わる。それ以外の問い合わせの失敗（認証、名前解決など）と、pull の失敗では、Docker のエラーを出力して exit 1 で終わる。systemd の unit は failed になり、journal にエラーが残る。timer は、失敗のあとも次の回を実行する。pull のエラーで判断しないのは、エラーの文がデーモンのイメージストアで変わるためである。ホストの Docker 29.10.2 は、新しくインストールしたので containerd image store を使い、無いタグの pull で `manifest unknown` を返さない（docker:29.10.2-dind で確認した）。buildx の問い合わせはデーモンを通らないので、イメージストアの影響を受けない。compose には、そのタグを `BACKEND_TAG` で渡す。`latest` は、ホストでは使わない。イメージができる前に新しい compose を取得して、古いイメージで動作してしまうことを防ぐためである。プッシュから新しいバージョンが動き始めるまでの時間は、約 1 分 20 秒から 4 分 30 秒である（2026-12-27 の 5 回。タグが付くまでの CI は 67〜162 秒である。いまの check_image.sh は 68 秒かかり、162 秒の回にあたる。残りは timer の待ち時間と、ホストでの切り替えである）。動作中のバージョンは、`/health` の `revision` で確認できる。バックエンドの詳細は [backend.md](backend.md) に書いている。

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
  A->>R: イメージを push（SHA）
  A->>A: イメージを pull して backend/check_image.sh を実行
  A->>R: 通ったら、latest と tree-<ハッシュ> のタグを付ける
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

ホストは、Proxmox 上の LXC（Debian 13、nesting 有効、2 コア、2GB）である。ローカルマシンから [deploy/host/create.sh](../deploy/host/create.sh) を `create.sh <Proxmox の ssh 先> <VMID> <ホスト名>` と実行すると作成できる。VMID が既に存在する場合は、作成をスキップし、スクリプトの配置と setup.sh の実行だけをやり直す。そのため、deploy/host/ のスクリプトを変更したときも、同じように実行する。Docker は、Debian のパッケージではなく、Docker 公式の apt リポジトリから、setup.sh に書いたバージョンでインストールする。Debian 13 の docker-compose（2.26）は、env_file の format: raw（Compose 2.30 から）に対応していないためである。format: raw は、シークレットのファイルを展開せずに渡すための指定である。ホスト名は avahi で LAN 内に広告され、iPhone の Safari から `/health` を開ける。ホストに置くものは、次の表のとおりである。

deploy.sh は、取得の前に、2 回続けて pause だったコンテナを再開する（[backend.md](backend.md) の「固まった relay と api は、起動し直す」）。

| 置き場所 | 置いているもの | 権限 |
|---|---|---|
| /etc/srdcompanion/age-key.txt | setup.sh がホストの中で生成した age のプライベートキー。ローカルマシンや GitHub には置かない。Proxmox の vzdump のバックアップ（Proxmox の local）には含まれる（下の「ホストのバックアップ」） | root だけが読める |
| /run/srdcompanion/api.env、relay.env | サービスごとのシークレットの暗号文を、上の鍵で復号した結果。メモリー上にだけ置き、compose.yaml が env_file の format: raw で読み込む | root だけが読める |
| /usr/local/lib/srdcompanion/ | 取得と実行のスクリプト、systemd の unit と timer | create.sh がコピーする |
| /var/lib/srdcompanion/repo | main の backend/ だけを取得した浅いクローン | timer が毎回 main に合わせる |

ホストを再作成した場合は、setup.sh が表示する公開鍵（create.sh の出力の、バックアップの確認の前にある）を [deploy/host/age-recipient.txt](../deploy/host/age-recipient.txt) に書き、main にプッシュする。backend-secrets が、その公開鍵で暗号文を再生成し、ホストは次回からシークレットを受け取れるようになる。会話履歴（Docker の名前付きボリューム history と、Claude Code のセッションを置く sessions）は、新しく作ったホストには引き継がれない。引き継ぐには、作り直す前に、下の「ホストのバックアップ」のアーカイブから `pct restore` で LXC を復元する（どの操作で失われるかは、[backend.md](backend.md) の履歴の説明に書いている）。

### ホストのバックアップ

create.sh は、最後（setup.sh のあと）に、Proxmox の vzdump でその LXC を毎日バックアップするジョブを登録する。このジョブは、create.sh を実行するまで登録されない。既に create.sh で作成したホストでは、同じ VMID で create.sh をもう一度実行すると登録される（LXC の作成はスキップされる）。create.sh を実行する前に、次の表を確認する。

| 項目 | 内容 |
|---|---|
| バックアップに含まれるもの | LXC の rootfs 全体。age のプライベートキー（/etc/srdcompanion/age-key.txt）、会話の本文（ボリューム history の aiavatar.db と、sessions の transcript）、api と relay のコンテナに渡したシークレットの平文（Docker がコンテナの環境変数を /var/lib/docker/containers の下に保存すると推測している。ホストのファイルは確認していない）を含む |
| 置き場所と残る数 | Proxmox のストレージ local。新しいものから 3 つ残す（prune-backups の keep-last=3）。LXC を削除したあとや、ジョブが失敗し続けている間は prune が実行されず、最後の 3 つが残り続ける。不要になったら、Proxmox の Web UI か `pvesm free` で削除する |
| 実行する時刻 | 毎日 04:00（Proxmox のホストの時刻）。圧縮は zstd、モードは snapshot（どちらも vzdump と Web UI の既定値）。snapshot は、rootfs のストレージ local-lvm がスナップショットに対応する（LVM-thin など）ことを前提にする。Proxmox の管理ガイドの snapshot mode の節には「First, the container will be suspended to ensure data consistency」とある。local-lvm がスナップショットに対応しない場合に、vzdump がどのモードで動き、コンテナ（会話）がどれだけ止まるかは、確認していない。04:00 の圧縮と書き込みの負荷が、同じ Proxmox のほかのゲストに与える影響も、確認していない |
| 読める人 | アーカイブは Proxmox の中に置き、LAN の外には出ない。Proxmox の root は、いまでも LXC の rootfs を読める。Proxmox の root 以外のユーザーに、local の Datastore の権限を与えている場合に、そのユーザーがアーカイブを読めるかは、確認していない |
| シークレットのローテーション | アーカイブに age のプライベートキーが含まれる。backend-secrets の暗号文は公開リリースに置くので、古いアーカイブを持つ人は、同じ鍵あての新しい暗号文も復号できる。そのため、シークレットをローテーションするときは、age の鍵も作り直す。手順は、ホストの中で `/etc/srdcompanion/age-key.txt` を削除して `/usr/local/lib/srdcompanion/setup.sh` を実行し、表示された公開鍵を age-recipient.txt に書いて main にプッシュする。backend-secrets が暗号文を作り直すまでの間、deploy.sh の復号が失敗する（動いているコンテナは古い値のまま動く）。古い値と古い鍵は、prune で消えるまで（最長 3 日）、アーカイブに残る |
| local の空きの確認 | create.sh は、登録の前に、local の空き（`pvesh get /nodes/<ノード>/storage/local/status` の avail）が、LXC の rootfs の使用量（`pvesh get /nodes/<ノード>/lxc/<VMID>/status/current` の disk）の 4 倍以上かを確認し、足りなければ登録せずに exit 1 で終わる。4 倍は、残す 3 つと作成中の 1 つの分である。確認は登録のときの 1 回だけである。あわせて `df -h /var/lib/vz /` を表示する。2 行が同じファイルシステムなら、local が埋まると Proxmox 本体にも影響する |
| 登録しない場合 | local に backup のコンテンツが無い場合は、登録せずに exit 1 で終わる。この VMID を含むジョブ（すべてのゲストを対象にするジョブを含む）が既にあれば、登録しない。どちらの場合も、ホストの作成と setup.sh は済んでいる |
| 復元 | `pct restore <VMID> <アーカイブ>`（アーカイブは `pvesm list local --content backup` で探す） |

登録したら、`pvesh get /cluster/backup` にジョブが出ること、翌日に `pvesm list local --content backup` にこの VMID のアーカイブが出ることを確認する。

## CI のバージョンの固定

CI で使うツールのバージョンは、ランナーのイメージの更新によって意図せず変わることがないよう、次の表の箇所で固定している。バージョンを上げるときは、その箇所だけを変更し、ios-testflight を 1 回実行する。

| 対象 | 固定している所 | いまのバージョン |
|---|---|---|
| ランナーの OS | 各ワークフローの runs-on | ubuntu-26.04、macos-26 |
| Xcode | [ios-testflight.yml](../.github/workflows/ios-testflight.yml) の xcode-select | 26.6 |
| GitHub の Action | 各ワークフローの uses（コミットの SHA。横にタグを書く） | actions/checkout v4.4.0 など |
| fastlane | [Gemfile](../Gemfile) と [Gemfile.lock](../Gemfile.lock)（ruby/setup-ruby がインストールしてキャッシュする） | 2.242.0 |
| Ruby | [mise.toml](../mise.toml)（ruby/setup-ruby が読む） | 3.4.13 |
| pyjwt、cryptography、urllib3 | [asc-requirements.txt](../.github/scripts/ios/asc-requirements.txt)（ハッシュつき） | 2.15.1、51.0.1、2.8.0 |
| ccache | [ccache-toolchain.sh](../.github/scripts/ios/ccache-toolchain.sh)（GitHub の ccache/ccache の Releases から macOS 用のバイナリを取得し、ハッシュで検証する） | 4.14.4 |
| webrtc-audio-processing（AEC3）と、ビルドに使う meson、ninja | [webrtc-apm.env](../.github/scripts/ios/webrtc-apm.env)（タグとコミットのハッシュで固定する。abseil は、webrtc-audio-processing の wrap がハッシュつきで取得する） | v2.1、meson 1.7.0、ninja 1.11.1.3 |
| LiveKit WakeWord と、ONNX Runtime の Objective-C のバインディング | [wake-word.env](../.github/scripts/ios/wake-word.env)（タグとコミットのハッシュで固定する） | v2.2.0、1.24.2（ONNX Runtime の本体は sherpa-onnx と同じ 1.28.2） |
| Unity のイメージ | [app/ProjectSettings/ProjectVersion.txt](../app/ProjectSettings/ProjectVersion.txt) | 6000.3.30f1 |
| 1Password の CLI | 各ワークフローの install-cli-action の version | 2.42.0 |
| ios-testflight と backend-secrets の age | [mise.toml](../mise.toml)（jdx/mise-action が age だけをインストールする） | 1.4.0 |
| バックエンドのイメージの Python | [backend/Dockerfile](../backend/Dockerfile) | 3.12.16（Debian trixie） |
| 自宅のホストの Docker と Compose | [deploy/host/setup.sh](../deploy/host/setup.sh)（Docker 公式の apt リポジトリ） | Docker 29.10.2、Compose 5.8.1 |

Action を、タグではなくコミットの SHA で指定している理由は、次のとおりである。GitHub 公式のガイド（Security hardening の「Pin actions to a full-length commit SHA」）は、SHA による指定を、内容を後から差し替えられない唯一の指定方法として推奨している。タグは、所有者が別のコミットに付け替えられる。人が読んで分かるように、SHA の横にタグを書いている。

固定していないものもある。GitHub のランナーは、OS のバージョンは選択できるが、毎週更新されるイメージ自体のバージョンは選択できない。このため、ランナーにインストールされている python3、zstd、xcbeautify、git のバージョンは、イメージに従う（op-load.py は標準ライブラリだけを使う。asc.py は、上の requirements で固定した venv で動作する）。Xcode は、GitHub がイメージから削除すると、xcode-select でエラーになる。そのときにバージョンを上げる。バックエンドのイメージは、パッチバージョンと Debian のバージョンまでをタグで固定し、ダイジェストでは固定しない。同じタグのイメージは、Debian のセキュリティ修正を含めてリビルドされるため、その修正を適用するためである。

バージョンを固定しても、デプロイの時間は延びない見込みである（固定したバージョンでの実測値は、main にマージしたあとの最初のデプロイで取得する）。ccache は、Homebrew でインストールしていた手順（ccache-toolchain.sh 全体で 14 秒）が、2 MB のファイルを取得してハッシュで検証する手順に変わる。ruby/setup-ruby と fastlane のキャッシュの復元は、ship ジョブの前半に追加される。ただし、ship ジョブは、export ジョブのアーティファクトを 3 分 41 秒待っていた（2026-12-13 のデプロイ）。追加される時間はこの待ち時間に収まるため、全体の時間は延びない。

## シークレット

シークレットの正本は、1Password の保管庫 SrdCompanion である。リポジトリの [secrets.op.env](../secrets.op.env) には、参照（op://保管庫/アイテム/フィールド。いずれも ID）だけを書き、CI とローカルマシンの両方がこれを読み込む。GitHub に登録する secret は、1Password にアクセスするためのサービスアカウントのトークン OP_SERVICE_ACCOUNT_TOKEN だけである。このトークンは、サービスアカウントが読める保管庫のアイテムをすべて読める。そのため、ワークフローの env には書かず、op-load.py を実行するステップの env にだけ書く。自宅のホストには、シークレットを手動で配置しない。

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
| ASSETS_REPO_SSH_KEY | ios-testflight（素材リポジトリと、match の保存先を読み取る、読み取り専用のデプロイ鍵） |
| MATCH_PASSWORD | ios-testflight（match の証明書保存先のパスワード） |
| CI_ARTIFACT_KEY | ios-testflight（Library、Xcode プロジェクト、ccache のキャッシュの暗号化。age-keygen で生成した age のプライベートキー） |
| UNITY_EMAIL、UNITY_PASSWORD、UNITY_LICENSE | ios-testflight（Unity の有効化。.ulf は、シリアルを取り出すためだけに使う） |
| BACKEND_URL | ios-testflight（アプリに埋め込むバックエンドの URL。ネットワーク構成に当たるため、リポジトリには書かない） |
| APP_TOKEN | ios-testflight（アプリに埋め込む）と backend-secrets（ホストにデプロイする）。アプリとバックエンドの間の Bearer |
| ANIWAFFLE_API_KEY、CLAUDE_CODE_OAUTH_TOKEN | backend-secrets（ホストにデプロイする） |
| SENTRY_DSN_APP | ios-testflight（アプリに埋め込む Sentry の DSN） |
| SENTRY_DSN_BACKEND | backend-secrets（ホストにデプロイする。api と relay が使う Sentry の DSN） |

| 決めたこと | 理由 |
|---|---|
| CI では、ジョブごとに op inject を 1 回だけ実行し、必要なシークレットをまとめて読み込む（[op-load.py](../.github/scripts/op-load.py)） | サービスアカウントには、アカウント全体で 1 日 1,000 回という読み書きの上限があり、op を実行するたびに、認証の分も数えられる。実測では、op read も op item get も 1 回につき 2、op inject は参照の数によらず 1 だった。公式の 1password/load-secrets-action は、参照ごとに op read を実行する。そのため、デプロイ 1 回で 40（3 つのジョブの参照が、合わせて 20）、1 日 50 回で 2,000 になり、上限を超える。inject なら、デプロイ 1 回で 3（ジョブごとに 1）、backend-secrets 1 回で 1 で済む。CLI 自体は、公式の 1password/install-cli-action でインストールする |
| match のパスワードと、アーティファクトの暗号化の鍵は、それぞれ独立したシークレットにする | デプロイ鍵から導出すると、デプロイ鍵を交換したときに、match の暗号文まで復号できなくなる。しかも、この依存関係は外からは分からない |
| 自宅のホストは、自身の中で age の鍵を生成し、公開鍵だけをリポジトリに置く。暗号文はリリースのアセットに置き、ホストが取得する | 自宅の LAN は外部に公開せず、ホストにはシークレットを手動で配置しない。GHCR ではなくリリースを選んだ理由は、次の 2 つである。GHCR の新しいパッケージは非公開で作成され、公開に変更する API が無い。リリースなら、ホストが curl 1 回で取得できる |

シークレットを追加するときは、1Password に項目を作成し、secrets.op.env に 1 行追加する。さらに、そのシークレットを使うジョブで、op-load.py の引数に名前を追加する。ホストにデプロイする場合は、[backend-secrets.yml](../.github/workflows/backend-secrets.yml) の API_SECRETS か RELAY_SECRETS（使用するサービスの側）に追加する。1Password の値を変更した場合、ホストにデプロイするシークレットについては、backend-secrets を手動で再実行する。ホストにデプロイするファイルは、サービスごとに分ける（api.env と relay.env）。`NAME=値` の形式のまま、compose.yaml の env_file の format: raw で読み込ませる。raw は、値を展開も解釈もしないため、`$` や引用符を含む値もそのまま渡る。1 行に 1 つの値を書く形式のため、改行を含む値はデプロイできない。

## ログ収集

実機とホストで発生した事象は、Sentry に集約して確認する。ログは、各言語の標準的な方法で出力し、Sentry の SDK がそれを収集して送信する。アプリの Swift プラグインは os.Logger、Unity の C# は Debug.Log、バックエンドの api と relay は Python 標準の logging で出力する。送信には、アプリでは Sentry の Unity SDK（sentry-unity）を、バックエンドでは Python SDK（sentry-sdk）を使う。SDK のインストール方法と初期化は、アプリについては app/ の中に、バックエンドについては [backend.md](backend.md) に書いている。

DSN は、アプリ用とバックエンド用の 2 つである。シークレットと同じく、1Password の項目 Sentry DSN app と Sentry DSN backend が正本である。SENTRY_DSN_APP は、ios-testflight の export ジョブが読み込み、BACKEND_URL や APP_TOKEN と同じく、環境変数で Unity のエクスポートに渡す。SENTRY_DSN_BACKEND は、backend-secrets が API_SECRETS と RELAY_SECRETS の両方に書いて、自宅のホストにデプロイする。api と relay には、compose.yaml の env_file で渡る。2 つの項目には実際の DSN が設定されており、アプリとバックエンドのイベントとログは、Sentry の組織 tmp-on に送信されている。当初は、https://0000000000000000000000000000000a@o0.ingest.sentry.io/0 という、形式だけが正しく、どこにもイベントを送信しない仮の DSN を設定していた。DSN を変更するときは、項目の値を置き換えるだけでよく、secrets.op.env の参照は変更しない。仮の値を渡すための入力を、ios-testflight の workflow_dispatch に追加しなかった理由は、実際の DSN に置き換えたあとに、使われない入力が残るからである。

アプリでは、シーンを読み込む前に、Sentry の Unity SDK が初期化される。C# の例外と Debug.LogError は Sentry のイベントになり、Debug.Log と警告は構造化ログ（Logs）になる。設定は、app/Assets/SrdCompanion/Editor/SentryConfig.cs が、ビルドのたびにコードで生成する。リリース名は srdcompanion@<PlayerSettings.bundleVersion>+<ビルド番号>、環境名は testflight である。そのため、どのビルドのログかを Sentry で絞り込める。Swift の os.Logger の出力は、Sentry に送信されない。そこで、SrdSpeech.swift が C# に送る通知（権限の許可、認識モデル、オーディオセッション、マイクの状態、エラー）は、C# へのコールバックを経由して、SpeechAnalyzerListener が Debug.Log に出力し、構造化ログとして送信される。os.Logger の出力は、subsystem com.ymat19.srdcompanion（category は permission、audio、speech）で、iPhone を Mac に接続したときに Console で読める。

Sentry の認証トークンは CI に渡さず、dSYM や IL2CPP の行番号情報は Sentry に送信しない。そのため、ネイティブのクラッシュのスタックトレースは、シンボリケーションされず、アドレスのままになる。それでも、デプロイの速度を保つこと（dSYM を作らない）と、Sentry に書き込めるシークレットを CI に増やさないことを優先した。

送信しないものは、SpeechAnalyzer が認識したテキスト、会話の本文（利用者の発話と Claude の返答）、APP_TOKEN や match のパスワードなどのシークレットである。会話の内容はオーナーの私的な話であり、外部のサービスには送信しない。ログには、イベントの名前、秒数、状態、エラーの種類だけを書く。

ChatdollKit の .cs は変更しないため、ChatdollKit が返答の文を含めて出力する 2 種類の警告と、context_id を含めて出力する 1 種類のエラーは、アプリの側で次のように扱う。詳細は [architecture.md](architecture.md) の SentryFilter と ReportingSpeechSynthesizer の行に書いている。

| 警告とエラー | 扱い |
|---|---|
| AIAvatarKitService の `Deserialize error: …`（SSE の行が分かれたとき） | SentryFilter が SetBeforeSendLog で送信しない |
| AIAvatarKitService の `Error in AIAvatarKit: …`（aiavatar が error の応答を返したとき。JSON に context_id と session_id を含む） | SentryFilter が SetBeforeSend でイベントのメッセージを `Error in AIAvatarKit` に置き換え、SetBeforeSendLog で構造化ログを送信しない |
| Unity の `Calling Animator.GotoState on Synchronize layer …`（ChatdollKit の ModelController.ResetLayers が、同期レイヤーにも CrossFadeInFixedTime を呼んだとき） | SentryFilter が SetBeforeSendLog で送信しない。返答の文は含まないが、約 7 秒ごとに出て、ほかの警告が埋もれるため |
| SpeechSynthesizerBase の `Download task ends with no cache: …` と `Download task for … timed out.`（キャッシュのキーを含む） | ReportingSpeechSynthesizer.GetCacheKey が、キーを HMAC-SHA256 の 16 進にする。警告は送信するが、返答の文は含まない |
