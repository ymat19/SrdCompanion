# ChatdollKit（写し）

[uezo/ChatdollKit](https://github.com/uezo/ChatdollKit) v0.8.16（eb5ad8f9531e15d6e68b1e0a4bfbba7db2304f1d）の Scripts、Editor、Extension/VRM、Plugins/iOS を、改変せずにコピーした。ライセンスは同梱の LICENSE.txt（Apache-2.0）。

uezo/ChatdollKit のリリースは unitypackage だけで、UPM のパッケージが無いので、ソースをコピーしている。Scripts/SpeechListener/AzureStreamSpeechListener.cs は Azure Speech SDK がないとコンパイルできないので外した（uezo/ChatdollKit でも別パッケージ扱い）。Extension/VRM の AIAvatarVRM.prefab は、コピーしていないデモのアセットを参照するので外した。
