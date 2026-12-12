// local モード: 端末で認識したテキスト → OpenAI 互換 LLM → Waffle TTS。
// LLM の出力を文ごとに TTS へ flush し、同じ文から Cue を作る。

import { TagCueCompiler } from '../cues/tagCueCompiler.js'
import { balanceTags, SentenceSplitter, spokenText, takeOutfits, truncateAtMs } from '../cues/text.js'
import type { ChatLLM, ChatMessage } from '../llm.js'
import { AUDIO_SAMPLE_RATE, type Cue } from '../protocol.js'
import type { Tts, TtsUtterance } from '../tts/waffle.js'
import { outfitPrompt, type Vocabulary } from '../vocabulary.js'
import type { ConversationBackend, ConversationEvents, ConversationSession, StartOptions } from './types.js'

export interface LocalOptions {
  llm: ChatLLM
  /** セッションごとに TTS を作る（接続の先開きをセッション単位で持つため） */
  tts: () => Tts
  vocabulary: Vocabulary
  systemPrompt: string
  maxHistoryMessages?: number
  /** 返答の最初だけ読点でも TTS に flush する最小文字数（0 で無効）。最初の音声を早めるため */
  firstClauseMinChars?: number
  /** 計測値（初音声までの時間など）の受け口 */
  onMetric?: (name: string, value: number, extra?: Record<string, unknown>) => void
}

export class LocalPipelineBackend implements ConversationBackend {
  readonly kind = 'local' as const
  constructor(private o: LocalOptions) {}

  async start(s: StartOptions): Promise<ConversationSession> {
    return new LocalSession(this.o, s)
  }
}

interface Reply {
  id: number
  abort: AbortController
  tts: TtsUtterance | undefined
  /** LLM が書いた全文（タグ付き） */
  text: string
  /** Unity に送った音声の長さ（ms） */
  sentMs: number
  historyIndex: number
  done: Promise<void>
  interrupted: boolean
}

const BYTES_PER_MS = (AUDIO_SAMPLE_RATE * 2) / 1000

class LocalSession implements ConversationSession {
  readonly transport = { kind: 'native' } as const
  #o: LocalOptions
  #ev: ConversationEvents
  #history: ChatMessage[]
  #tts: Tts
  #nextReplyId = 1
  #current: Reply | undefined
  /** replyId → 履歴の位置（played で切り詰めるため） */
  #replyIndex = new Map<number, { index: number; text: string }>()
  #closed = false
  #outfits: Set<string>
  #systemPrompt: string

  constructor(o: LocalOptions, s: StartOptions) {
    this.#o = o
    this.#ev = s.events
    this.#history = [...s.history]
    this.#tts = o.tts()
    this.#outfits = new Set((s.outfits ?? []).map((x) => x.id))
    this.#systemPrompt = o.systemPrompt + outfitPrompt(s.outfits ?? [])
  }

  userText(e: { utteranceId: string; text: string; final: boolean }): void {
    if (this.#closed) return
    this.#ev.transcript('user', e.text, e.final)
    if (!e.final) {
      this.#tts.prewarm()
      return
    }
    const text = e.text.trim()
    if (!text) return
    const previous = this.#current
    if (previous) this.#interrupt(previous)
    void this.#reply(text, previous?.done)
  }

  userSpeechStarted(): void {
    if (this.#current) this.#interrupt(this.#current)
    this.#tts.prewarm()
  }

  played(e: { replyId: number; ms: number; interrupted: boolean }): void {
    const entry = this.#replyIndex.get(e.replyId)
    if (!entry || !e.interrupted) return
    const msg = this.#history[entry.index]
    if (!msg || msg.role !== 'assistant') return
    msg.content = truncateAtMs(entry.text, e.ms, this.#o.vocabulary.timing)
    this.#replyIndex.delete(e.replyId)
  }

  history(): ChatMessage[] {
    return this.#history.filter((m) => m.content.trim()).map((m) => ({ ...m }))
  }

  async close(): Promise<void> {
    this.#closed = true
    const cur = this.#current
    if (cur) {
      this.#interrupt(cur)
      await cur.done
    }
    this.#tts.close()
  }

  #interrupt(r: Reply) {
    if (r.interrupted) return
    r.interrupted = true
    r.abort.abort()
    r.tts?.abort()
  }

  async #reply(userText: string, after: Promise<void> | undefined) {
    let resolveDone!: () => void
    const r: Reply = {
      id: this.#nextReplyId++,
      abort: new AbortController(),
      tts: undefined,
      text: '',
      sentMs: 0,
      historyIndex: -1,
      done: new Promise((res) => (resolveDone = res)),
      interrupted: false,
    }
    this.#current = r
    try {
      await after // 前の返答の後始末（reply_end）を先に出す
      if (r.interrupted || this.#closed) return
      await this.#run(r, userText)
    } finally {
      if (this.#current === r) this.#current = undefined
      resolveDone()
    }
  }

  async #run(r: Reply, userText: string) {
    const t0 = performance.now()
    let firstAudio = true
    let odd: Buffer | undefined
    const compiler = new TagCueCompiler(this.#o.vocabulary)
    const splitter = new SentenceSplitter({ firstClauseMinChars: this.#o.firstClauseMinChars ?? 0 })

    this.#history.push({ role: 'user', content: userText })
    this.#trimHistory()
    const messages: ChatMessage[] = [{ role: 'system', content: this.#systemPrompt }, ...this.#history]
    this.#history.push({ role: 'assistant', content: '' })
    r.historyIndex = this.#history.length - 1

    this.#ev.replyStart(r.id)
    r.tts = this.#tts.begin({
      onAudio: (pcm) => {
        if (r.interrupted) return
        // 16bit の境目をまたいだ端数は次に回す
        if (odd) {
          pcm = Buffer.concat([odd, pcm])
          odd = undefined
        }
        if (pcm.byteLength % 2) {
          odd = pcm.subarray(pcm.byteLength - 1)
          pcm = pcm.subarray(0, pcm.byteLength - 1)
        }
        if (!pcm.byteLength) return
        if (firstAudio) {
          firstAudio = false
          this.#o.onMetric?.('first_audio_ms', performance.now() - t0, { replyId: r.id })
        }
        r.sentMs += pcm.byteLength / BYTES_PER_MS
        this.#ev.audio(r.id, pcm)
      },
    })

    const speak = (raw: string) => {
      if (r.interrupted) return
      // 着替えのタグは声に出さず、この文の始まりで Cue にする（アプリが送った服だけ）
      const { text, ids } = takeOutfits(raw)
      const outfitCues: Cue[] = ids
        .filter((id) => this.#outfits.has(id))
        .map((id) => ({ atMs: compiler.offsetMs, kind: 'outfit', name: id, durationMs: 0, intensity: 1 }))
      const sentence = balanceTags(text)
      if (!sentence.trim()) {
        if (outfitCues.length) this.#ev.cues(r.id, outfitCues, false)
        return
      }
      r.text += sentence
      this.#history[r.historyIndex].content = r.text
      r.tts!.sentence(sentence)
      const cues = [...outfitCues, ...compiler.addSentence(sentence)]
      if (cues.length) this.#ev.cues(r.id, cues, false)
      // 吹き出し用: ここまでに話すと決まった文（確定は最後に送る）
      this.#ev.transcript('assistant', spokenText(r.text), false)
    }

    let error: { code: string; message: string } | undefined
    try {
      let firstToken = true
      for await (const delta of this.#o.llm.stream(messages, r.abort.signal)) {
        if (r.interrupted) break
        if (firstToken) {
          firstToken = false
          this.#o.onMetric?.('first_token_ms', performance.now() - t0, { replyId: r.id })
        }
        for (const s of splitter.push(delta)) speak(s)
      }
      if (!r.interrupted) {
        for (const s of splitter.flush()) speak(s)
        await r.tts.end()
      }
    } catch (e) {
      if (!r.interrupted) {
        r.tts.abort()
        const err = e as { code?: string; message?: string }
        error = { code: typeof err.code === 'string' && err.code.startsWith('tts') ? err.code : 'reply_failed', message: String(err.message ?? e) }
      }
    }

    if (r.interrupted) {
      // played が届くまでは、送った音声の長さまでを話したとみなす
      this.#history[r.historyIndex].content = truncateAtMs(r.text, r.sentMs, this.#o.vocabulary.timing)
      this.#replyIndex.set(r.id, { index: r.historyIndex, text: r.text })
    }
    if (error) this.#ev.error(error.code, error.message)
    this.#ev.cues(r.id, [], true)
    this.#ev.transcript('assistant', spokenText(this.#history[r.historyIndex].content), true)
    this.#ev.replyEnd(r.id, r.interrupted || !!error)
    this.#o.onMetric?.('reply_ms', performance.now() - t0, { replyId: r.id, interrupted: r.interrupted })
  }

  #trimHistory() {
    const max = this.#o.maxHistoryMessages ?? 40
    if (this.#history.length <= max) return
    let drop = this.#history.length - max
    // 先頭は利用者の発話にそろえる
    while (drop < this.#history.length && this.#history[drop].role !== 'user') drop++
    this.#history.splice(0, drop)
    for (const [id, e] of this.#replyIndex) {
      e.index -= drop
      if (e.index < 0) this.#replyIndex.delete(id)
    }
  }
}
