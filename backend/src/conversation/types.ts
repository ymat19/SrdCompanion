import type { Cue, Outfit, Transport } from '../protocol.js'
import type { ChatMessage } from '../llm.js'

/** 会話実装が Unity へ出すもの。WebSocket への書き出しはセッション側が受け持つ。 */
export interface ConversationEvents {
  replyStart(replyId: number): void
  audio(replyId: number, pcm: Buffer): void
  cues(replyId: number, cues: Cue[], final: boolean): void
  replyEnd(replyId: number, interrupted: boolean): void
  transcript(role: 'user' | 'assistant', text: string, final: boolean): void
  error(code: string, message: string): void
}

export interface StartOptions {
  endUserId: string
  /** 前のセッションまでの会話履歴 */
  history: ChatMessage[]
  events: ConversationEvents
  /** アバターが着替えられる服（アプリが hello で送る。2着以上なら LLM が着替えられる） */
  outfits?: Outfit[]
}

/** 会話の差し替え口。CONVERSATION_BACKEND=local | aniwaffle-agents で選ぶ。 */
export interface ConversationBackend {
  readonly kind: 'local' | 'aniwaffle-agents'
  start(o: StartOptions): Promise<ConversationSession>
}

export interface ConversationSession {
  readonly transport: Transport
  /** local のみ: 認識済みテキスト。final: true が発話の区切り */
  userText?(e: { utteranceId: string; text: string; final: boolean }): void
  /** local のみ: 利用者が話し始めた（発話中なら割り込み） */
  userSpeechStarted?(): void
  /** local のみ: Unity が実際に鳴らした長さ。割り込まれた返答の履歴を切り詰める */
  played?(e: { replyId: number; ms: number; interrupted: boolean }): void
  history(): ChatMessage[]
  close(): Promise<void>
}
