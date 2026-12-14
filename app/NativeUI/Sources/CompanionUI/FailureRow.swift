/*
Apple の公式のサンプル「Adding intelligent app features with generative models」（FoundationModelsTripPlanner）の
Views/Itinerary/MessageView.swift の、失敗の文の出し方（Text(...).foregroundStyle(.red).padding(5)）を写したもの。
文そのものは、HIG の Generative AI の「If something goes wrong, describe what happened in plain language and
offer a clear next step.」に合わせて、呼ぶ側が書く。
Copyright 2025 Apple Inc. ライセンスは LICENSES/FoundationModelsTripPlanner.txt。

アバターの画面の字幕（CallCaptions）に置くときは、地の上に色の文字だけを置くと髪や目の上で読めなかったので
（関門の理由の 3）、キャラクターの返答と同じ吹き出し（MessageBubble の onCharacter の下地と幅）の中に置く。
型は、製品の画面で文字をすべて吹き出しか下地の上に置いていること（replika-1、characterai-2）。
*/

import SwiftUI

struct FailureRow: View {
    let text: String
    var onCharacter = false

    var body: some View {
        if onCharacter {
            Text(text)
                .font(.body)
                .foregroundStyle(.red)
                .padding(.horizontal)
                .padding(.vertical, 8)
                .glassEffect(.regular, in: .rect(cornerRadius: 24))
                .environment(\.colorScheme, .light)
                .frame(maxWidth: 350, alignment: .leading)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal)
                .padding(.vertical, 4)
        } else {
            Text(text)
                .foregroundStyle(.red)
                .padding(5)
                .listRowSeparator(.hidden)
        }
    }
}
