/*
Apple の公式のサンプル「Bringing advanced speech-to-text capabilities to your app」の
SwiftTranscriptionSampleApp/Views/TranscriptView.swift の liveRecordingView と、
Recording and Transcription/Transcription.swift の確定していない文字の色（.purple.opacity(0.4)）を写したもの。
値は変えていない。
Copyright © 2025 Apple Inc. ライセンスは LICENSES/SwiftTranscriptionSampleApp.txt。
*/

import SwiftUI

struct LiveTranscriptView: View {
    let volatileTranscript: String

    private var transcript: AttributedString {
        var text = AttributedString(volatileTranscript)
        text.foregroundColor = .purple.opacity(0.4)
        return text
    }

    var body: some View {
        VStack(alignment: .leading) {
            Text(transcript)
                .font(.title)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(20)
    }
}
