/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Message/MessageRow.swift と、MessageBubble.swift の ContentView を写したもの。
グループの会話の送り手の名前、文脈のメニュー（編集、取り消し、コピー、削除）、添付、既読の処理は、
この画面に無い機能なので外した。値は変えていない。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

struct MessageRow: View {
    // MARK: Properties

    let message: CompanionModel.Message

    private var isMe: Bool {
        message.isMe
    }

    // MARK: Life cycle

    var body: some View {
        HStack(alignment: .lastTextBaseline, spacing: 0) {
            VStack(alignment: isMe ? .trailing : .listRowSeparatorLeading) {
                MessageBubble(isMe: isMe, text: message.text)
            }
        }
        .frame(maxWidth: .infinity, alignment: isMe ? .trailing : .leading)
        .listRowSeparator(.hidden)
        .listRowInsets(EdgeInsets())
        .padding(.horizontal)
        .padding(.vertical, 4)
    }
}

struct MessageBubble: View {
    let isMe: Bool
    let text: String

    var body: some View {
        Text(text)
            .font(.body)
            .foregroundStyle(isMe ? .white : .primary)
            .padding(.horizontal)
            .padding(.vertical, 8)
            .background(
                isMe ? Color.accentColor : Color(.systemGray5)
            )
            .cornerRadius(24)
    }
}
