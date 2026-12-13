# ChatdollKit（同梱）

https://github.com/uezo/ChatdollKit のタグ v0.8.16（eb5ad8f）から、次のものを改変せずに置いている。ライセンスは Apache-2.0（LICENSE）。

- `Scripts/`（ChatdollKit 本体。ただし次は除く。`SpeechListener/AzureStreamSpeechListener.cs` は Azure Speech SDK が要るため。カメラの `IO/SimpleCamera.cs` と、それを使う uGUI の入力部品 `UI/CameraButton.cs`・`UI/MessageInput.cs`・`UI/RequestInput.cs`・`UI/UIControlContainer.cs`（MessageInput を参照）は、アプリがカメラを使わず、WebCamTexture がビルドに入ると Unity がカメラの利用目的の記述を求めてビルドを止めるため）
- `Plugins/iOS/libIOSNativeMicrophonePlugin.a`（エコーキャンセル付きのネイティブマイク）
- `Demo/AGIA.controller` と `Demo/Scripts/AGIARegistry.cs`（Anime Girl Idle Animations 用の Animator と名前の登録表）
- `Prefabs/AIAvatar.prefab` と、それが指す `Audio/CharacterAudioMixer.mixer`（ChatdollKit の README の手順でシーンに置く部品一式。BuildIOS がこれを置き、うちの部品だけを差し替える）
- 上の各ファイルの `.meta`（上流のまま。prefab はスクリプトを .meta の GUID で指すので、GUID を上流と同じにする）

足したもの: `Demo/Scripts/ChatdollKit.AGIA.asmdef`（AGIARegistry をアプリのアセンブリから参照するため）。

`Scripts/Model/ModelController.cs.meta` だけは、スクリプトの実行順（Script Execution Order）を -100 にしている（上流は 0）。
`AIAvatar.Awake` は `ModelController.SpeechController` をすぐ使うが、それを入れるのは `ModelController.Awake` で、
Unity は実行順を決めていないスクリプトどうしの Awake の順番を保証しない（https://docs.unity3d.com/Manual/class-MonoManager.html ）。
順番が逆になると AIAvatar.Awake が NullReferenceException で止まり、会話が起動しない（build 244 の実機で起きた）。

`Plugins/iOS/libIOSNativeMicrophonePlugin.a.meta` は上流のまま guid だけで、プラグインの設定（対応するプラットフォーム）を持たない。iOS 用にする設定は `BuildIOS.EnsureMicrophonePlugin` が PluginImporter で入れる。

更新するときは、新しいタグから同じものを置き換える。VRM 1.0 用の部品は `Assets/Scripts/Chatdoll/`（同梱の Extension/VRM は VRM 0.x 用なので入れていない）。
