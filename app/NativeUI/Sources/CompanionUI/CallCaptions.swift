/*
アバターの画面の下に、いまのやりとりだけを字幕として出す（多くて 2 本と、失敗の 1 本）。
型は 2 つの製品の画面から取った。
- Replika の通話の画面（製品の画像 replika-2）: 字幕を体の下の方に置き、顔の上には何も置かない。
- Replika のチャットの画面（製品の画像 replika-1 と replika-ipad-1）: キャラクターの発言は左、利用者の発言は右の
  吹き出しで、胸から下の帯に、新しいものを下に積む。
吹き出しそのものは UnicornChat の MessageRow と MessageTypingIndicator（onCharacter）。並べ方は
FoundationModelsCoffeeGame の GameView の、キャラクターの描画の上で会話の欄を下に置く VStack。
これまでのやりとりは、ツールバーのボタンから開く一覧（MessageList）で読む。
*/

import SwiftUI

struct CallCaptions: View {
    let messages: [CompanionModel.Message]
    let volatileTranscript: String
    let isTypingVisible: Bool
    let failure: String?

    private static let volatileID = UUID()

    // 聞いている間は、直前のキャラクターの発言と、認識の途中の文字。考えている間は、利用者の発言と入力中の表示。
    // それ以外は、最後のやりとり（利用者の発言と、それへの返答）。
    private var visible: [CompanionModel.Message] {
        var rows = messages
        if !volatileTranscript.isEmpty {
            rows.append(.init(id: Self.volatileID, isMe: true, text: volatileTranscript))
        }
        return Array(rows.suffix(isTypingVisible ? 1 : 2))
    }

    var body: some View {
        VStack(spacing: 0) {
            ForEach(visible) { message in
                MessageRow(message: message, onCharacter: true)
            }
            if isTypingVisible {
                MessageTypingIndicator(onCharacter: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            if let failure {
                FailureRow(text: failure, onCharacter: true)
            }
        }
        .animation(.default, value: visible)
    }
}
