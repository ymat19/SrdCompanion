/*
Apple の公式のサンプル「Integrating your messaging app with Apple Intelligence」（UnicornChat）の
UnicornChat/Views/Message/MessageTypingIndicator.swift をそのまま写したもの。
アバターの画面の字幕（CallCaptions）に置くときだけ、下地を MessageBubble と同じ明るい外観の Liquid Glass にする（onCharacter）。
Copyright © 2026 Apple Inc. ライセンスは LICENSES/UnicornChat.txt。
*/

import SwiftUI

struct MessageTypingIndicator: View {
    // MARK: Properties

    private let dotSize: CGFloat = 8
    private let dotSpacing: CGFloat = 6
    private let animationDuration: Double = 0.6

    var onCharacter = false
    @Environment(\.colorScheme) private var colorScheme

    @State private var isAnimating = false

    // MARK: Life cycle

    public var body: some View {
        HStack(spacing: dotSpacing) {
            ForEach(0..<3) { index in
                Circle()
                    .frame(width: dotSize, height: dotSize)
                    .foregroundColor(.secondary)
                    .scaleEffect(isAnimating ? 1 : 0.3)
                    .opacity(isAnimating ? 1 : 0.3)
                    .animation(
                        Animation
                            .easeInOut(duration: animationDuration)
                            .repeatForever()
                            .delay(Double(index) * 0.2),
                        value: isAnimating
                    )
            }
        }
        .padding()
        .background(
            RoundedRectangle(cornerRadius: 24, style: .continuous)
                .fill(onCharacter ? Color.clear : Color(.systemGray5))
        )
        .glassEffect(onCharacter ? .regular : .identity, in: .rect(cornerRadius: 24))
        .environment(\.colorScheme, onCharacter ? .light : colorScheme)
        .onAppear {
            isAnimating = true
        }
        .onDisappear {
            isAnimating = false
        }
        .accessibilityLabel("Typing")
        .listRowSeparator(.hidden)
        .listRowInsets(EdgeInsets())
        .padding(.horizontal)
        .padding(.vertical, 4)
        .id(0)
    }
}
