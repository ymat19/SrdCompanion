/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Conversation/ConversationHeader.swift の、名前の部分を写したもの。相手の顔の画像
（RecipientsView）と、押して詳細を開く操作は、この画面に無いので外した。値は変えていない。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

struct ConversationHeader: View {
    let displayName: String

    var body: some View {
        Text(displayName)
            .font(.headline)
            .padding(.horizontal, 12)
            .padding(.vertical, 6)
            .glassEffect(.regular.interactive(), in: .capsule)
            .contentShape(Capsule())
            .bold()
    }
}
