/*
一覧の行を、OS が決める読みやすい幅（UIKit の UIView.readableContentGuide）に収める。
型は ChatGPT の iPad の画面（製品の画像 chatgpt-ipad-1）の、画面の幅いっぱいに伸ばさない会話の列。
SwiftUI には読みやすい幅を返す API が無いので（Apple Developer Documentation の SwiftUI に readable の
語が無い。2026-12-14 に確認）、UIKit の readableContentGuide の幅を読み、通常の余白（layoutMargins）を超える分だけを
List の .contentMargins(.horizontal, _, for: .scrollContent) に渡す。iPhone では超える分が無く、余白は変わらない。
*/

import SwiftUI
import UIKit

struct ReadableContentMargins: ViewModifier {
    @State private var inset: CGFloat = 0

    func body(content: Content) -> some View {
        content
            .contentMargins(.horizontal, inset, for: .scrollContent)
            .background(ReadableGuideReader(inset: $inset))
    }
}

private struct ReadableGuideReader: UIViewRepresentable {
    @Binding var inset: CGFloat

    func makeUIView(context: Context) -> ReaderView {
        ReaderView(inset: $inset)
    }

    func updateUIView(_ view: ReaderView, context: Context) {
        view.inset = $inset
    }

    final class ReaderView: UIView {
        var inset: Binding<CGFloat>

        init(inset: Binding<CGFloat>) {
            self.inset = inset
            super.init(frame: .zero)
            isUserInteractionEnabled = false
        }

        required init?(coder: NSCoder) {
            fatalError("init(coder:) is not supported")
        }

        override func layoutSubviews() {
            super.layoutSubviews()
            let value = max(0, readableContentGuide.layoutFrame.minX - layoutMargins.left)
            guard value != inset.wrappedValue else { return }
            // 描画の途中で SwiftUI の状態を変えないよう、次の周回で渡す。
            DispatchQueue.main.async { self.inset.wrappedValue = value }
        }
    }
}

extension View {
    func readableContentMargins() -> some View {
        modifier(ReadableContentMargins())
    }
}
