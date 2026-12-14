// swift-tools-version: 6.2
// iPad と iPhone の画面（1 つめのディスプレイ）を SwiftUI で描く部品。画面の構成と値は Apple の公式のサンプルを写す。
// 写したサンプルのライセンスは LICENSES/ にある。
import PackageDescription

let package = Package(
    name: "NativeUI",
    platforms: [.iOS(.v26)],
    products: [
        .library(name: "CompanionUI", targets: ["CompanionUI"]),
    ],
    targets: [
        .target(name: "CompanionUI"),
    ]
)
