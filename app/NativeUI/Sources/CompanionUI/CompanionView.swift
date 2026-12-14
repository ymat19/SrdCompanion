/*
画面の組み方は Apple の公式のサンプルの 2 つを写したもの。
- 「Generate dynamic game content with guided generation and tools」（FoundationModelsCoffeeGame）の GameView.swift:
  ZStack { キャラクターの描画.ignoresSafeArea(); VStack { Spacer(); 会話の欄 } }。
  Copyright © 2025 Apple Inc. ライセンスは LICENSES/FoundationModelsCoffeeGame.txt。
- 「Integrating your messaging app with Apple Intelligence」（UnicornChat）の ConversationView.swift:
  一覧に .toolbarTitleDisplayMode(.inline)、ToolbarItem(placement: .principal) に見出し、
  .safeAreaInset(edge: .bottom) に下の欄。下の欄は、文字の入力欄（MessageTextField）の代わりに、
  「Bringing advanced speech-to-text capabilities to your app」の聞き取り中の文字（LiveTranscriptView）を置き、
  聞いているかどうかは同じサンプルのツールバーの Label（ListeningStatus）で出す。
  Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
ELF-MN1 につないでいる間は、アバターを ELF-MN1 だけに出すので、キャラクターの描画を置かない。
*/

import SwiftUI

public struct CompanionView<Character: View>: View {
    let model: CompanionModel
    let character: Character

    public init(model: CompanionModel, @ViewBuilder character: () -> Character) {
        self.model = model
        self.character = character()
    }

    public var body: some View {
        NavigationStack {
            ZStack {
                if !model.isDisplayConnected {
                    character
                        .ignoresSafeArea()
                }
                VStack {
                    if !model.isDisplayConnected {
                        Spacer()
                    }
                    MessageList(
                        messages: model.messages,
                        isTypingVisible: model.phase == .thinking,
                        failure: model.failure
                    )
                }
            }
            .frame(maxWidth: .infinity)
            .toolbarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .principal) {
                    ConversationHeader(displayName: model.characterName)
                }
                ToolbarItem {
                    ListeningStatus(isListening: model.phase == .listening)
                }
            }
            .safeAreaInset(edge: .bottom) {
                if !model.volatileTranscript.isEmpty {
                    LiveTranscriptView(volatileTranscript: model.volatileTranscript)
                }
            }
        }
    }
}
