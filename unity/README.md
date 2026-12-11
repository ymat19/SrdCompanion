# Unity アプリ（iOS）

URP、UniVRM（VRM 1.0、v0.131.5）、Sony Spatial Reality Display プラグイン 3.0.0、Swift の音声プラグイン（SpeechAnalyzer）。Unity 6000.7.0f1。

- Sony プラグインは再配布できないのでリポジトリに入れない。CI が非公開リポジトリから `ci/import_unitypackage.py` で `Assets/SRDisplayUnityPlugin` に展開する（Samples は除く）。
- プロジェクト設定、URP アセット、シーン（`Assets/Scenes/Main.unity`）は `Assets/Editor/BuildIOS.cs` が作る。Bundle ID は `com.ymat19.srdcompanion`、iOS 26 以上。
- 起動すると接続先（バックエンドの URL と共有トークン）を聞く。端末の PlayerPrefs に保存し、ビルドには入れない。
- ビルドと配布は `.github/workflows/ios.yml`。Linux で Xcode プロジェクトを書き出し、macOS で App Store Connect API キーを使って自動署名し、TestFlight に上げる。
- ELF-MN1 がつながっていなければ端末の画面に普通のカメラで描き、つなぐと自動で立体表示に切り替わる（外すと画面表示に戻る）。Sony プラグインの設定は「ELF-MN1 がなくても終了しない」にしてある。
