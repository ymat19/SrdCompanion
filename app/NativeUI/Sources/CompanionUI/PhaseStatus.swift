/*
会話の状態（聞いている・考えている・話している）を、文字だけで出す。
型は Character.AI の通話の画面（製品の画像 characterai-2 の、下のボタンの上の中央の「Listening...」）。
置き場所は、呼ぶ側（CompanionView）が ToolbarItem(placement: .status) にする。SwiftUI の文書のとおり、
iOS と iPadOS では、下のツールバーの中央に出る（製品の画像 chatgpt-1 と chatgpt-ipad-1 の、下の中央の声の状態の球と
同じ位置）。
*/

import SwiftUI

struct PhaseStatus: View {
    let phase: CompanionModel.Phase

    var body: some View {
        Text(text)
    }

    private var text: String {
        switch phase {
        case .starting: "準備しています…"
        case .listening: "聞いています…"
        case .thinking: "考えています…"
        case .speaking: "話しています…"
        }
    }
}
