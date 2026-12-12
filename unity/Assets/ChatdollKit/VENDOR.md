# ChatdollKit（同梱）

https://github.com/uezo/ChatdollKit のタグ v0.8.16（eb5ad8f）から、次のものを改変せずに置いている。ライセンスは Apache-2.0（LICENSE）。

- `Scripts/`（ChatdollKit 本体。ただし `SpeechListener/AzureStreamSpeechListener.cs` は Azure Speech SDK が要るので除く）
- `Plugins/iOS/libIOSNativeMicrophonePlugin.a`（エコーキャンセル付きのネイティブマイク）
- `Demo/AGIA.controller` と `Demo/Scripts/AGIARegistry.cs`（Anime Girl Idle Animations 用の Animator と名前の登録表）
- `Prefabs/AIAvatar.prefab` と、それが指す `Audio/CharacterAudioMixer.mixer`（ChatdollKit の README の手順でシーンに置く部品一式。BuildIOS がこれを置き、うちの部品だけを差し替える）
- 上の各ファイルの `.meta`（上流のまま。prefab はスクリプトを .meta の GUID で指すので、GUID を上流と同じにする）

足したもの: `Demo/Scripts/ChatdollKit.AGIA.asmdef`（AGIARegistry をアプリのアセンブリから参照するため）。

更新するときは、新しいタグから同じものを置き換える。VRM 1.0 用の部品は `Assets/Scripts/Chatdoll/`（同梱の Extension/VRM は VRM 0.x 用なので入れていない）。
