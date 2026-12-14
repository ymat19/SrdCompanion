import Foundation
import Observation

// 画面に出すものの、ただ 1 つの状態。Unity（ChatdollKit と音声認識）が書き、CompanionView が読む。
@Observable
public final class CompanionModel {
    public enum Phase: Sendable {
        case starting
        case listening
        case thinking
        case speaking
    }

    public struct Message: Identifiable, Hashable, Sendable {
        public let id: UUID
        public let isMe: Bool
        public var text: String

        public init(id: UUID = UUID(), isMe: Bool, text: String) {
            self.id = id
            self.isMe = isMe
            self.text = text
        }
    }

    public var characterName: String
    public var phase: Phase
    public var messages: [Message]
    /// 認識の途中の文字（確定していない分）。
    public var volatileTranscript: String
    /// 利用者に読ませる失敗。HIG の Generative AI の「何が起きたかを平易な言葉で、次の操作と一緒に」に合わせた文。
    public var failure: String?
    /// ELF-MN1 につないでいる間は、アバターは ELF-MN1 だけに出す。
    public var isDisplayConnected: Bool

    public init(
        characterName: String,
        phase: Phase = .starting,
        messages: [Message] = [],
        volatileTranscript: String = "",
        failure: String? = nil,
        isDisplayConnected: Bool = false
    ) {
        self.characterName = characterName
        self.phase = phase
        self.messages = messages
        self.volatileTranscript = volatileTranscript
        self.failure = failure
        self.isDisplayConnected = isDisplayConnected
    }
}
