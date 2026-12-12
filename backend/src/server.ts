// HTTP（ヘルスチェック、VRM と .vrma の配信）と WebSocket（/ws）のサーバー。

import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http'
import { timingSafeEqual } from 'node:crypto'
import { WebSocketServer, type WebSocket } from 'ws'
import type { ConversationBackend, ConversationSession } from './conversation/types.js'
import { isEndUserId, type HistoryStore } from './history.js'
import { encodeAudio, parseClientMessage, PROTOCOL_VERSION, type Outfit, type ServerMessage } from './protocol.js'

export interface ServerOptions {
  sharedToken: string
  /**
   * アプリ専用のトークン（ビルドに入れて入力なしで接続するため）。共有トークンとは別に入れ替えられる。
   * 受け付けるのはアプリの会話と素材の取得だけ（いまのサーバーにはそれ以外の操作が無い）。
   */
  appToken?: string
  backend: ConversationBackend
  history: HistoryStore
  vocabularyVersion: number
  helloTimeoutMs?: number
  /** 死んだ接続を見つける ping の間隔（ms）。1回分 pong が返らなければ切る */
  heartbeatMs?: number
  log?: (event: string, data?: Record<string, unknown>) => void
}

export function tokenMatches(expected: string, given: unknown): boolean {
  if (typeof given !== 'string' || !expected) return false
  const a = Buffer.from(expected)
  const b = Buffer.from(given)
  return a.length === b.length && timingSafeEqual(a, b)
}

/** 共有トークンかアプリ専用トークンのどちらかに一致するか */
export function clientAuthorized(o: Pick<ServerOptions, 'sharedToken' | 'appToken'>, given: unknown): boolean {
  const shared = tokenMatches(o.sharedToken, given)
  const app = !!o.appToken && tokenMatches(o.appToken, given)
  return shared || app
}

export interface AppServer extends Server {
  /**
   * 止める前に呼ぶ。開いている WebSocket をすべて 1001 Going Away で閉じ（クライアントには正常な切断として届く）、
   * 各接続の後始末（履歴の保存）が終わるか timeoutMs が過ぎるのを待ってから、HTTP サーバーを閉じる。
   * https://github.com/websockets/ws/blob/master/doc/ws.md#websocketclosecode-reason
   */
  shutdown(timeoutMs?: number): Promise<void>
}

/** サーバーが止まるときの close コード（RFC 6455 7.4.1 Going Away） */
export const CLOSE_GOING_AWAY = 1001

export function createAppServer(o: ServerOptions): AppServer {
  if (!o.sharedToken) throw new Error('SHARED_TOKEN が空。共有トークンなしでは起動しない')
  const log = o.log ?? (() => {})
  const server = createServer((req, res) => void handleHttp(o, req, res)) as AppServer
  const wss = new WebSocketServer({ server, path: '/ws', maxPayload: 64 * 1024 })
  const active = new Map<string, Connection>()
  const connections = new Set<Connection>()
  // 無音ではセッションを閉じない（常に聞き取る製品なので）。切れた接続は ws の README どおり ping/pong で見つけて閉じる
  // https://github.com/websockets/ws#how-to-detect-and-close-broken-connections
  const alive = new WeakMap<WebSocket, boolean>()
  wss.on('connection', (ws) => {
    alive.set(ws, true)
    ws.on('pong', () => alive.set(ws, true))
    const c = new Connection(o, ws, active, log)
    connections.add(c)
    void c.closed.then(() => connections.delete(c))
  })
  const heartbeat = setInterval(() => {
    for (const ws of wss.clients) {
      if (!alive.get(ws)) {
        ws.terminate()
        continue
      }
      alive.set(ws, false)
      ws.ping()
    }
  }, o.heartbeatMs ?? 30_000)
  server.on('close', () => clearInterval(heartbeat))
  server.shutdown = async (timeoutMs = 2500) => {
    clearInterval(heartbeat)
    const closed = Promise.all([...connections].map((c) => c.closed))
    for (const c of connections) c.terminate('server_shutdown', CLOSE_GOING_AWAY)
    let timer: NodeJS.Timeout | undefined
    await Promise.race([closed, new Promise<void>((r) => (timer = setTimeout(r, timeoutMs)))])
    clearTimeout(timer)
    for (const ws of wss.clients) ws.terminate()
    wss.close()
    await new Promise<void>((r) => server.close(() => r()))
  }
  return server
}

async function handleHttp(o: ServerOptions, req: IncomingMessage, res: ServerResponse) {
  const url = new URL(req.url ?? '/', 'http://localhost')
  if (url.pathname === '/healthz') {
    res.writeHead(200, { 'content-type': 'text/plain' }).end('ok')
    return
  }
  res.writeHead(404).end()
}

class Connection {
  #o: ServerOptions
  #ws: WebSocket
  #active: Map<string, Connection>
  #log: NonNullable<ServerOptions['log']>
  #endUserId: string | undefined
  #session: ConversationSession | undefined
  #starting = false
  #helloTimer: NodeJS.Timeout
  #outfits: Outfit[] = []
  /** 接続が閉じ、後始末（セッションの終了と履歴の保存）が終わったら解決する */
  readonly closed: Promise<void>
  #markClosed!: () => void

  constructor(o: ServerOptions, ws: WebSocket, active: Map<string, Connection>, log: NonNullable<ServerOptions['log']>) {
    this.#o = o
    this.#ws = ws
    this.#active = active
    this.#log = log
    this.closed = new Promise((r) => (this.#markClosed = r))
    this.#helloTimer = setTimeout(() => this.#fail('hello_timeout', 'hello が届かない'), o.helloTimeoutMs ?? 10_000)
    ws.on('message', (data, isBinary) => void this.#onMessage(isBinary ? null : String(data)))
    ws.on('close', () => void this.#onClose())
    ws.on('error', () => {})
  }

  send(m: ServerMessage) {
    if (this.#ws.readyState === this.#ws.OPEN) this.#ws.send(JSON.stringify(m))
  }

  terminate(reason: string, code = 1000) {
    this.send({ v: PROTOCOL_VERSION, type: 'session_end', reason })
    this.#ws.close(code, reason)
  }

  #fail(code: string, message: string) {
    this.send({ v: PROTOCOL_VERSION, type: 'error', code, message })
    this.#ws.close(4000 + (code === 'unauthorized' ? 1 : 0), code)
  }

  async #onMessage(raw: string | null) {
    const m = raw === null ? null : parseClientMessage(raw)
    if (!m) {
      this.send({ v: PROTOCOL_VERSION, type: 'error', code: 'bad_message', message: '読めないメッセージ' })
      return
    }
    if (m.type === 'hello') {
      if (this.#endUserId) return
      clearTimeout(this.#helloTimer)
      if (!clientAuthorized(this.#o, m.token)) {
        this.#log('auth_failed')
        this.#fail('unauthorized', '共有トークンが違う')
        return
      }
      if (!isEndUserId(m.endUserId)) {
        this.#fail('bad_end_user_id', 'endUserId は UUID にする')
        return
      }
      this.#endUserId = m.endUserId
      this.#outfits = m.outfits ?? []
      this.#active.get(m.endUserId)?.terminate('replaced')
      this.#active.set(m.endUserId, this)
      this.#log('hello', { appVersion: m.appVersion })
      this.send({
        v: PROTOCOL_VERSION,
        type: 'ready',
        vocabularyVersion: this.#o.vocabularyVersion,
      })
      return
    }
    if (!this.#endUserId) {
      this.#fail('unauthorized', '先に hello を送る')
      return
    }
    switch (m.type) {
      case 'start':
        await this.#start()
        break
      case 'stop':
        await this.#endSession('client_stop')
        break
      case 'user_speech_start':
        this.#session?.userSpeechStarted?.()
        break
      case 'user_text':
        if (!this.#session) this.send({ v: PROTOCOL_VERSION, type: 'error', code: 'no_session', message: '先に start を送る' })
        else {
          // 何を話したかは残さない。届いたことと長さだけ
          if (m.final) this.#log('user_text', { chars: m.text.length })
          this.#session.userText?.(m)
        }
        break
      case 'played':
        this.#session?.played?.(m)
        break
    }
  }

  async #start() {
    if (this.#session || this.#starting) return
    this.#starting = true
    try {
      const id = this.#endUserId!
      const history = await this.#o.history.load(id)
      const v = PROTOCOL_VERSION
      this.#session = await this.#o.backend.start({
        endUserId: id,
        history,
        outfits: this.#outfits,
        events: {
          replyStart: (replyId) => this.send({ v, type: 'reply_start', replyId }),
          audio: (replyId, pcm) => {
            if (this.#ws.readyState === this.#ws.OPEN) this.#ws.send(encodeAudio(replyId, pcm))
          },
          cues: (replyId, cues, final) => this.send({ v, type: 'cues', replyId, cues, final }),
          replyEnd: (replyId, interrupted) => {
            this.send({ v, type: 'reply_end', replyId, interrupted })
            void this.#saveHistory()
          },
          transcript: (role, text, final) => {
            if (final) this.#log('transcript', { role, chars: text.length })
            this.send({ v, type: 'transcript', role, text, final })
          },
          error: (code, message) => {
            this.#log('error', { code, message })
            this.send({ v, type: 'error', code, message })
          },
        },
      })
      this.send({ v, type: 'session', transport: this.#session.transport })
      this.#log('session_start', { backend: this.#o.backend.kind })
    } catch (e) {
      const err = e as { code?: string; message?: string }
      this.send({ v: PROTOCOL_VERSION, type: 'error', code: err.code ?? 'start_failed', message: String(err.message ?? e) })
    } finally {
      this.#starting = false
    }
  }

  async #endSession(reason: string) {
    const s = this.#session
    if (!s) return
    this.#session = undefined
    await s.close()
    await this.#saveHistory(s)
    this.send({ v: PROTOCOL_VERSION, type: 'session_end', reason })
    this.#log('session_end', { reason })
  }

  async #saveHistory(s = this.#session) {
    if (s && this.#endUserId) await this.#o.history.save(this.#endUserId, s.history()).catch(() => {})
  }

  async #onClose() {
    clearTimeout(this.#helloTimer)
    if (this.#endUserId && this.#active.get(this.#endUserId) === this) this.#active.delete(this.#endUserId)
    try {
      await this.#endSession('disconnected')
    } finally {
      this.#markClosed()
    }
  }
}
