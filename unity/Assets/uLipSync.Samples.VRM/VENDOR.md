# uLipSync の VRM サンプル（同梱）

https://github.com/hecomi/uLipSync の `upm@3.1.5`（ece3272）にある `Samples~/04. VRM/Runtime` を、改変せずに置いている。ライセンスは MIT（LICENSE.md）。
Package Manager の「Import sample」で取り込むのと同じ中身。CI は対話の操作ができないので、取り込んだ状態をリポジトリに置く。

- `uLipSyncExpressionVRM`（VRM 1.0 の表情に口の形を書く公式の部品）を使う。UniVRM を UPM の `com.vrmc.vrm` で入れているので、asmdef の versionDefines で `USE_VRM10` が定義される。
- `uLipSyncBlendShapeVRM` は VRM 0.x 用（`USE_VRM0X` のときだけ中身がある）。サンプルの一部としてそのまま置いている。

更新するときは、manifest の uLipSync と同じ版の `Samples~/04. VRM/Runtime` から置き換える。
