/*
Apple の公式のサンプル「Adding intelligent app features with generative models」（FoundationModelsTripPlanner）の
Views/Itinerary/MessageView.swift の、失敗の文の出し方（Text(...).foregroundStyle(.red).padding(5)）を写したもの。
文そのものは、HIG の Generative AI の「If something goes wrong, describe what happened in plain language and
offer a clear next step.」に合わせて、呼ぶ側が書く。
Copyright 2025 Apple Inc. ライセンスは LICENSES/FoundationModelsTripPlanner.txt。
*/

import SwiftUI

struct FailureRow: View {
    let text: String

    var body: some View {
        Text(text)
            .foregroundStyle(.red)
            .padding(5)
            .listRowSeparator(.hidden)
    }
}
