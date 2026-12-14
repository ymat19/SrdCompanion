import CompanionUI
import SwiftUI
import UIKit

// 場面の名前は、起動の引数 -scene <名前> で届く（UserDefaults の引数のドメイン）。
@main
struct CompanionPreviewApp: App {
    var body: some Scene {
        WindowGroup {
            CompanionView(model: PreviewScene.model(named: UserDefaults.standard.string(forKey: "scene") ?? "")) {
                CharacterPlaceholder()
            }
            // 撮影のスクリプト（.github/scripts/ui-preview/shoot.sh）は、この印を待ってから撮る。起動が遅れたときに、
            // 決めた秒数だけ待って撮ると、描く前の黒い画面が撮れた（run 49238983508 の iPhone の thinking-dark）。
            .task {
                try? Data().write(to: URL.documentsDirectory.appending(path: "ui-preview-ready"))
            }
        }
    }
}

// Unity の描画の代わりに、手元のエディタで撮ったアバターの画像を置く。画像が無いとき（素材リポジトリから
// 写す前）は、何も描かない（後ろはシステムの背景）。
struct CharacterPlaceholder: View {
    var body: some View {
        let name = UIDevice.current.userInterfaceIdiom == .pad ? "avatar-ipad.png" : "avatar-iphone.png"
        if let url = Bundle.main.url(forResource: name, withExtension: nil),
           let image = UIImage(contentsOfFile: url.path) {
            Image(uiImage: image)
                .resizable()
                .scaledToFill()
        }
    }
}

enum PreviewScene {
    static let characterName = "イメリス"

    static func model(named name: String) -> CompanionModel {
        switch name {
        case "hearing":
            return CompanionModel(characterName: characterName, phase: .listening, messages: shortConversation,
                                  volatileTranscript: "今日はちょっと疲れちゃって")
        case "thinking":
            return CompanionModel(characterName: characterName, phase: .thinking,
                                  messages: shortConversation + [.init(isMe: true, text: "今日はちょっと疲れちゃって、何もしたくない気分。")])
        case "speaking":
            return CompanionModel(characterName: characterName, phase: .speaking,
                                  messages: shortConversation + [
                                      .init(isMe: true, text: "今日はちょっと疲れちゃって、何もしたくない気分。"),
                                      .init(isMe: false, text: "そっか、おつかれさま。何もしない日があってもいいと思うよ。"),
                                  ])
        case "error-chat":
            return CompanionModel(characterName: characterName, phase: .listening,
                                  messages: shortConversation + [.init(isMe: true, text: "明日の天気ってどうなるかな？")],
                                  failure: "返事を受け取れませんでした。通信の状態を確かめて、もう一度話しかけてください。")
        case "error-voice":
            return CompanionModel(characterName: characterName, phase: .listening,
                                  messages: shortConversation + [
                                      .init(isMe: true, text: "明日の天気ってどうなるかな？"),
                                      .init(isMe: false, text: "明日は晴れるみたい。お出かけ日和だね。"),
                                  ],
                                  failure: "声を作れませんでした。返事は文字で表示しています。")
        case "long":
            return CompanionModel(characterName: characterName, phase: .listening, messages: longConversation)
        case "connected":
            return CompanionModel(characterName: characterName, phase: .listening, messages: longConversation,
                                  isDisplayConnected: true)
        default:
            return CompanionModel(characterName: characterName, phase: .listening)
        }
    }

    static let shortConversation: [CompanionModel.Message] = [
        .init(isMe: true, text: "ただいま。"),
        .init(isMe: false, text: "おかえりなさい！今日はどんな一日だった？"),
    ]

    static let longConversation: [CompanionModel.Message] = shortConversation + [
        .init(isMe: true, text: "仕事が長引いて、さっきやっと帰ってこられたところ。"),
        .init(isMe: false, text: "遅くまでおつかれさま。晩ごはんはもう食べた？"),
        .init(isMe: true, text: "まだなんだ。何を作ろうか迷ってる。"),
        .init(isMe: false, text: "疲れているなら、温かいスープとか、すぐできるものがいいかも。冷蔵庫に何があるか教えてくれたら、一緒に考えるよ。"),
        .init(isMe: true, text: "卵と白菜とベーコンがあるよ。"),
        .init(isMe: false, text: "それなら、白菜とベーコンのスープに卵を落とすのはどうかな。鍋ひとつで十分くらいでできるよ。"),
        .init(isMe: true, text: "いいね、それにする。"),
        .init(isMe: false, text: "やった！できあがったら、味の感想も聞かせてね。"),
    ]
}
