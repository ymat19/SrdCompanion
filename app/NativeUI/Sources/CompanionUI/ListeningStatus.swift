/*
Apple の公式のサンプル「Bringing advanced speech-to-text capabilities to your app」の
SwiftTranscriptionSampleApp/Views/TranscriptView.swift の、ツールバーの録音のボタンの Label を写したもの。
サンプルでは録音中に Label("Stop", systemImage: "pause.fill")、止めているときに
Label("Record", systemImage: "record.circle") を出し、どちらも .tint(.red)。このアプリは話しかけるだけで
録音を手で始め止めしないので、ボタンにせず、同じ Label で聞いているかどうかだけを出す。
Copyright © 2025 Apple Inc. ライセンスは LICENSES/SwiftTranscriptionSampleApp.txt。
*/

import SwiftUI

struct ListeningStatus: View {
    let isListening: Bool

    var body: some View {
        if isListening {
            Label("聞いています", systemImage: "pause.fill").tint(.red)
        } else {
            Label("聞いていません", systemImage: "record.circle").tint(.red)
        }
    }
}
