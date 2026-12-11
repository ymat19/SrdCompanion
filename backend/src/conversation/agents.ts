// agents モード（段階6）。Narya が Aniwaffle Agents を有効にした後に作る。
// startApplicationSession（outputMode: 'speech_state'、tools: []）で制御接続し、LiveKit の接続情報を返す。
// speech_state を StateCueCompiler で Cue にする。古い inputId / contextRevision の出力は捨てる。

import type { ConversationBackend, ConversationSession, StartOptions } from './types.js'

export class AniwaffleAgentsBackend implements ConversationBackend {
  readonly kind = 'aniwaffle-agents' as const

  async start(_s: StartOptions): Promise<ConversationSession> {
    throw Object.assign(new Error('aniwaffle-agents はまだ使えない（Aniwaffle 側で Agents が有効になっていない）'), {
      code: 'backend_unavailable',
    })
  }
}
