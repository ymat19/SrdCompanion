// Aniwaffle TTS の /v1/tts/stream（WebSocket）クライアント。
// 送る: start → (text, flush)* → stop。受ける: audio（base64 PCM）, usage, finish, error。
// Waffle は flush か stop で話し始めるので、文ごとに text と flush を送る。

import WebSocket from 'ws'

export interface WaffleOptions {
  apiKey: string
  baseUrl?: string
  voiceId: string
  model?: string
  userAgent?: string
}

export interface TtsSink {
  onAudio(pcm: Buffer): void
}

export interface TtsUtterance {
  /** 1文を送って読み上げを始めさせる */
  sentence(text: string): void
  /** これ以上送らない。サーバーが話し終えたら解決する */
  end(): Promise<void>
  /** すぐ止める（割り込み） */
  abort(): void
}

export interface Tts {
  /** 次の返答用の接続を先に開く（接続待ちを利用者の発話中に済ませる） */
  prewarm(): void
  begin(sink: TtsSink): TtsUtterance
  close(): void
}

export class TtsError extends Error {
  constructor(message: string, readonly code = 'tts_error') {
    super(message)
  }
}

export class WaffleTts implements Tts {
  #url: string
  #o: WaffleOptions
  #spare: WebSocket | undefined

  constructor(o: WaffleOptions) {
    this.#o = o
    this.#url = `${(o.baseUrl ?? 'https://aniwaffle.com').replace(/^http/, 'ws').replace(/\/+$/, '')}/v1/tts/stream`
  }

  prewarm(): void {
    if (this.#spare && this.#spare.readyState <= WebSocket.OPEN) return
    this.#spare = this.#connect()
    this.#spare.on('error', () => {}) // 使う時に作り直す
  }

  close(): void {
    this.#spare?.close()
    this.#spare = undefined
  }

  begin(sink: TtsSink): TtsUtterance {
    const ws = this.#take()
    const queue: string[] = []
    let started = false
    let ended = false
    let aborted = false
    let sentAny = false

    const send = (o: object) => ws.send(JSON.stringify(o))
    const pump = () => {
      if (!started || aborted) return
      while (queue.length) {
        send({ event: 'text', text: queue.shift() })
        send({ event: 'flush' })
        sentAny = true
      }
      if (ended) send({ event: 'stop' })
    }

    const finished = new Promise<void>((resolve, reject) => {
      ws.on('message', (data, isBinary) => {
        if (aborted || isBinary) return
        let ev: { event?: string; audio?: string; code?: string; detail?: string }
        try {
          ev = JSON.parse(String(data))
        } catch {
          return
        }
        if (ev.event === 'audio' && ev.audio) sink.onAudio(Buffer.from(ev.audio, 'base64'))
        else if (ev.event === 'finish') resolve()
        else if (ev.event === 'error') reject(new TtsError(`Aniwaffle ${ev.code ?? 'error'}${ev.detail ? `: ${ev.detail}` : ''}`))
      })
      ws.on('error', (e) => reject(new TtsError(`Aniwaffle 接続エラー: ${e.message}`, 'tts_connection')))
      ws.on('close', (code) => (aborted ? resolve() : reject(new TtsError(`Aniwaffle が接続を閉じた (${code})`, 'tts_connection'))))
    })
    finished.catch(() => {})

    const onOpen = () => {
      if (aborted) return
      send({
        event: 'start',
        request: { voice_id: this.#o.voiceId, model: this.#o.model ?? 'waffle:0.1-flash-preview', output_format: 'pcm_48000', realtime: true },
      })
      started = true
      pump()
    }
    if (ws.readyState === WebSocket.OPEN) onOpen()
    else ws.once('open', onOpen)

    return {
      sentence(text) {
        if (ended || aborted) return
        queue.push(text)
        pump()
      },
      async end() {
        if (aborted) return
        ended = true
        if (!sentAny && queue.length === 0) {
          aborted = true
          ws.close()
          return
        }
        pump()
        try {
          await finished
        } finally {
          ws.close()
        }
      },
      abort() {
        if (aborted) return
        aborted = true
        ws.close()
      },
    }
  }

  #take(): WebSocket {
    const ws = this.#spare
    this.#spare = undefined
    return ws && ws.readyState <= WebSocket.OPEN ? ws : this.#connect()
  }

  #connect(): WebSocket {
    return new WebSocket(this.#url, {
      headers: { Authorization: `Bearer ${this.#o.apiKey}`, 'User-Agent': this.#o.userAgent ?? 'srdcompanion-backend' },
    })
  }
}
