/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Message/MessageList.swift を写したもの。SwiftData の問い合わせ、時刻ごとのまとめ（MessageDate）、
削除と編集、キーボードの処理は、この画面に無い機能なので外した。失敗の行（FailureRow）を、入力中の表示の後に足した。
値は変えていない。
キャラクターの描画の上に重ねるので（CompanionView）、一覧と行の既定の背景を消す（scrollContentBackground と
listRowBackground。UnicornChat には無い。Coffee Game の会話の欄も、描画の上で背景を持たない）。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

struct MessageList: View {
    // MARK: Properties

    let messages: [CompanionModel.Message]
    let isTypingVisible: Bool
    let failure: String?

    // MARK: Life cycle

    var body: some View {
        ScrollViewReader { proxy in
            List {
                ForEach(messages) { message in
                    MessageRow(message: message)
                        .listRowBackground(Color.clear)
                }
                if isTypingVisible {
                    MessageTypingIndicator()
                        .listRowBackground(Color.clear)
                }
                if let failure {
                    FailureRow(text: failure)
                        .listRowBackground(Color.clear)
                }
            }
            .listStyle(.plain)
            .scrollContentBackground(.hidden)
            .contentMargins(.top, 30)
            .onAppear {
                scrollToBottom(proxy)
            }
            .onChange(of: messages) {
                scrollToBottom(proxy)
            }
            .onChange(of: isTypingVisible) {
                scrollToBottom(proxy)
            }
        }
    }

    // MARK: Private methods

    private func scrollToBottom(_ proxy: ScrollViewProxy) {
        guard let last = messages.last else {
            return
        }

        // Scroll to the last message or typing indicator.
        let id: any Hashable = isTypingVisible ? 0 : last.id
        withAnimation {
            proxy.scrollTo(id, anchor: .bottom)
        }
    }
}
