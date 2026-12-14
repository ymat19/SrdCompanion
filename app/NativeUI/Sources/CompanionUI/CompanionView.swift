/*
画面の型は、製品の画面 2 つに決めた。どの部分が、どの画像のどの要素に当たるかを書く。

アバターが端末の画面にいるとき（ELF-MN1 につないでいない）: 通話の画面の型。
- キャラクターを画面いっぱいに描き、顔の上には何も置かない（replika-2、characterai-2）。
- 上の中央に、キャラクターの名前（characterai-2 の上の中央の「(character.ai)」）。部品は UnicornChat の
  ConversationView の ToolbarItem(placement: .principal) の ConversationHeader。
- 下に、いまのやりとりだけの字幕（replika-2 の体の下の方の字幕。吹き出しは replika-1 の型）: CallCaptions。
  並べ方は FoundationModelsCoffeeGame の GameView の ZStack { キャラクター.ignoresSafeArea(); VStack { Spacer(); 会話の欄 } }。
- 下の中央に、状態（characterai-2 の「Listening...」）: ToolbarItem(placement: .status)。
- 下の端に、操作のボタン（replika-2、characterai-2 の下の丸いボタンの列）: ToolbarItem(placement: .bottomBar)。
  この画面で使える操作は、これまでの会話を開くことだけなので、ボタンは 1 つ。

ELF-MN1 につないでいるとき（アバターは ELF-MN1 だけに出す）: ChatGPT の音声会話の画面の型（chatgpt-1、chatgpt-ipad-1）。
- 会話の一覧を、読みやすい幅で（MessageList。UnicornChat の一覧）。
- 下の中央に、声の状態（chatgpt-1 の下の中央の球の位置）: 上と同じ ToolbarItem(placement: .status)。
- ELF-MN1 に出していることは、ナビゲーションの副題（navigationSubtitle）で出す。

Copyright © 2025 Apple Inc. ライセンスは LICENSES/FoundationModelsCoffeeGame.txt。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

public struct CompanionView<Character: View>: View {
    let model: CompanionModel
    let character: Character

    @State private var isShowingHistory = false

    public init(model: CompanionModel, @ViewBuilder character: () -> Character) {
        self.model = model
        self.character = character()
    }

    public var body: some View {
        NavigationStack {
            Group {
                if model.isDisplayConnected {
                    connected
                } else {
                    call
                }
            }
            .toolbarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .status) {
                    PhaseStatus(phase: model.phase)
                }
            }
        }
    }

    private var call: some View {
        ZStack {
            character
                .ignoresSafeArea()
            VStack {
                Spacer()
                CallCaptions(
                    messages: model.messages,
                    volatileTranscript: model.volatileTranscript,
                    isTypingVisible: model.phase == .thinking,
                    failure: model.failure
                )
            }
        }
        .frame(maxWidth: .infinity)
        .toolbar {
            ToolbarItem(placement: .principal) {
                ConversationHeader(displayName: model.characterName)
            }
            ToolbarItem(placement: .bottomBar) {
                Button("これまでの会話", systemImage: "text.bubble") {
                    isShowingHistory = true
                }
            }
        }
        .sheet(isPresented: $isShowingHistory) {
            NavigationStack {
                MessageList(messages: model.messages)
                    .navigationTitle("これまでの会話")
                    .toolbarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .topBarTrailing) {
                            Button(role: .close) {
                                isShowingHistory = false
                            }
                        }
                    }
            }
        }
    }

    private var connected: some View {
        MessageList(
            messages: model.messages,
            volatileTranscript: model.volatileTranscript,
            isTypingVisible: model.phase == .thinking,
            failure: model.failure
        )
        .navigationTitle(model.characterName)
        .navigationSubtitle("ELF-MN1 に表示しています")
    }
}
