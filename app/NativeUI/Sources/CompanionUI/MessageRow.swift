/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Message/MessageRow.swift と、MessageBubble.swift の ContentView を写したもの。
グループの会話の送り手の名前、文脈のメニュー（編集、取り消し、コピー、削除）、添付、既読の処理は、
この画面に無い機能なので外した。一覧（MessageList）では、値は変えていない。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。

アバターの画面の字幕（CallCaptions）に置くときだけ、次の 2 つを変える（onCharacter）。
- 吹き出しの幅を、FoundationModelsCoffeeGame の DialogBoxView の、キャラクターの描画の上に出す会話の欄と同じ
  .frame(maxWidth: 350) で抑える（Copyright © 2025 Apple Inc. ライセンスは LICENSES/FoundationModelsCoffeeGame.txt）。
- キャラクターの返答の吹き出しの下地を、systemGray5 の代わりに Liquid Glass（.glassEffect）にし、明るい外観で描く。
  型は Replika のチャットの画面（製品の画像 replika-1 と replika-ipad-1）の、人物の上に置いた白い吹き出し。
  systemGray5 のままでは、ダークの外観で黒い帯になり、人物を切った（関門の理由の 9）。
*/

import SwiftUI

struct MessageRow: View {
    // MARK: Properties

    let message: CompanionModel.Message
    var onCharacter = false

    private var isMe: Bool {
        message.isMe
    }

    // MARK: Life cycle

    var body: some View {
        HStack(alignment: .lastTextBaseline, spacing: 0) {
            VStack(alignment: isMe ? .trailing : .listRowSeparatorLeading) {
                MessageBubble(isMe: isMe, text: message.text, onCharacter: onCharacter)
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
    var onCharacter = false

    var body: some View {
        let bubble = Text(text)
            .font(.body)
            .foregroundStyle(isMe ? .white : .primary)
            .padding(.horizontal)
            .padding(.vertical, 8)
        if !onCharacter {
            bubble
                .background(
                    isMe ? Color.accentColor : Color(.systemGray5)
                )
                .cornerRadius(24)
        } else if isMe {
            bubble
                .background(Color.accentColor)
                .cornerRadius(24)
                .frame(maxWidth: 350, alignment: .trailing)
        } else {
            bubble
                .glassEffect(.regular, in: .rect(cornerRadius: 24))
                .environment(\.colorScheme, .light)
                .frame(maxWidth: 350, alignment: .leading)
        }
    }
}
