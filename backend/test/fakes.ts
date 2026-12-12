// テスト用の偽 LLM（OpenAI 互換 SSE）と偽 Waffle TTS（/v1/tts/stream）。外部サービスには繋がない。

import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { WebSocketServer, WebSocket } from 'ws'

export function listen(server: Server): Promise<number> {
  return new Promise((res) => server.listen(0, '127.0.0.1', () => res((server.address() as AddressInfo).port)))
}

/** 決まった返答を少しずつ SSE で返す OpenAI 互換サーバー */
export async function fakeOpenAI(reply: string[], delayMs = 5) {
  const requests: unknown[] = []
  const server = createServer(async (req, res) => {
    let body = ''
    for await (const c of req) body += c
    requests.push(JSON.parse(body))
    res.writeHead(200, { 'content-type': 'text/event-stream' })
    for (const piece of reply) {
      if (res.destroyed) return
      res.write(`data: ${JSON.stringify({ id: 'x', object: 'chat.completion.chunk', created: 0, model: 'fake', choices: [{ index: 0, delta: { content: piece }, finish_reason: null }] })}\n\n`)
      await new Promise((r) => setTimeout(r, delayMs))
    }
    res.write(`data: ${JSON.stringify({ id: 'x', object: 'chat.completion.chunk', created: 0, model: 'fake', choices: [{ index: 0, delta: {}, finish_reason: 'stop' }] })}\n\n`)
    res.end('data: [DONE]\n\n')
  })
  const port = await listen(server)
  return { url: `http://127.0.0.1:${port}/v1`, requests, close: () => new Promise((r) => server.close(r)) }
}

function firstUnclosed(text: string): string | undefined {
  const open: string[] = []
  for (const m of text.matchAll(/<(\/?)([a-z][a-z:]*)>/g)) {
    if (!m[1]) open.push(m[2])
    else if (open.at(-1) === m[2]) open.pop()
    else return m[2]
  }
  return open[0]
}

export interface FakeWaffleLog {
  auth: (string | undefined)[]
  events: { event: string; text?: string; request?: unknown }[]
}

/**
 * 偽 Waffle: flush ごとに、その文の文字数 × bytesPerChar の PCM を chunkBytes ずつ間隔を空けて返す。
 * stop で残りを返し終えたら finish。
 */
export async function fakeWaffle(o: { bytesPerChar?: number; chunkBytes?: number; chunkDelayMs?: number } = {}) {
  const bytesPerChar = o.bytesPerChar ?? 960
  const chunkBytes = o.chunkBytes ?? 1921 // 奇数にして端数の扱いも確かめる
  const delay = o.chunkDelayMs ?? 5
  const log: FakeWaffleLog = { auth: [], events: [] }
  const server = createServer()
  const wss = new WebSocketServer({ server, path: '/v1/tts/stream' })
  wss.on('connection', (ws, req) => {
    log.auth.push(req.headers.authorization)
    let buffered = ''
    let chain = Promise.resolve()
    const emit = (bytes: number) => {
      chain = chain.then(async () => {
        for (let off = 0; off < bytes; off += chunkBytes) {
          if (ws.readyState !== WebSocket.OPEN) return
          const n = Math.min(chunkBytes, bytes - off)
          ws.send(JSON.stringify({ event: 'audio', audio: Buffer.alloc(n, 1).toString('base64') }))
          await new Promise((r) => setTimeout(r, delay))
        }
      })
    }
    ws.on('message', (data) => {
      const ev = JSON.parse(String(data))
      log.events.push(ev)
      if (ev.event === 'text') buffered += ev.text
      else if (ev.event === 'flush') {
        // 本物と同じく、閉じていない囲みタグがあれば要求ごと拒む
        const unclosed = firstUnclosed(buffered)
        if (unclosed) {
          ws.send(JSON.stringify({ event: 'error', message: `<${unclosed}> is never closed` }))
          ws.close()
          return
        }
        emit([...buffered.replace(/<[^>]+>|\[[a-z]+\]/g, '')].length * bytesPerChar)
        buffered = ''
      } else if (ev.event === 'stop') {
        emit(buffered.length * bytesPerChar)
        chain = chain.then(() => {
          if (ws.readyState === WebSocket.OPEN) {
            ws.send(JSON.stringify({ event: 'usage', characters: 1 }))
            ws.send(JSON.stringify({ event: 'finish' }))
          }
        })
      }
    })
  })
  const port = await listen(server)
  return {
    baseUrl: `http://127.0.0.1:${port}`,
    log,
    close: () => {
      for (const c of wss.clients) c.terminate()
      return new Promise((r) => server.close(r))
    },
  }
}
