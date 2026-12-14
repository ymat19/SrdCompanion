/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Message/MessageList.swift を写したもの。SwiftData の問い合わせ、時刻ごとのまとめ（MessageDate）、
削除と編集、キーボードの処理は、この画面に無い機能なので外した。値は変えていない。
足したもの:
- 認識の途中の文字（volatileTranscript）を、利用者の吹き出しとして最後に置く。型は ChatGPT の音声会話の画面
  （製品の画像 chatgpt-1）の、利用者の発言を右寄せの吹き出しで一覧に並べる形。
- 失敗の行（FailureRow）を、入力中の表示の後に置く。
- 行を読みやすい幅に収める（ReadableContentMargins）。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

struct MessageList: View {
    // MARK: Properties

    let messages: [CompanionModel.Message]
    var volatileTranscript = ""
    var isTypingVisible = false
    var failure: String?

    private static let volatileID = UUID()

    private var rows: [CompanionModel.Message] {
        volatileTranscript.isEmpty
            ? messages
            : messages + [.init(id: Self.volatileID, isMe: true, text: volatileTranscript)]
    }

    // MARK: Life cycle

    var body: some View {
        ScrollViewReader { proxy in
            List {
                ForEach(rows) { message in
                    MessageRow(message: message)
                }
                if isTypingVisible {
                    MessageTypingIndicator()
                }
                if let failure {
                    FailureRow(text: failure)
                        .id(1)
                }
            }
            .listStyle(.plain)
            .contentMargins(.top, 30)
            .readableContentMargins()
            .onAppear {
                scrollToBottom(proxy)
            }
            .onChange(of: rows) {
                scrollToBottom(proxy)
            }
            .onChange(of: isTypingVisible) {
                scrollToBottom(proxy)
            }
        }
    }

    // MARK: Private methods

    private func scrollToBottom(_ proxy: ScrollViewProxy) {
        guard let last = rows.last else {
            return
        }

        // Scroll to the last message or typing indicator.
        let id: any Hashable
        if failure != nil {
            id = 1
        } else if isTypingVisible {
            id = 0
        } else {
            id = last.id
        }
        withAnimation {
            proxy.scrollTo(id, anchor: .bottom)
        }
    }
}
