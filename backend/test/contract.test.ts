// 会話実装が守るイベント順序の契約テスト。agents 実装もこの順序に従う。
//   reply_start → (TTS 音声 | cues final:false)* → cues final:true → reply_end
// local は偽 LLM（OpenAI 互換 SSE）と偽 Waffle TTS を相手に、実際のクライアントを通して確かめる。

import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { join } from 'node:path'
import type { Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { WebSocket } from 'ws'
import { LocalPipelineBackend } from '../src/conversation/local.js'
import { AniwaffleAgentsBackend } from '../src/conversation/agents.js'
import { MemoryHistoryStore } from '../src/history.js'
import { OpenAICompatibleLLM } from '../src/llm.js'
import { decodeAudio, type ServerMessage } from '../src/protocol.js'
import { createAppServer } from '../src/server.js'
import { WaffleTts } from '../src/tts/waffle.js'
import { loadVocabulary } from '../src/vocabulary.js'
import { fakeOpenAI, fakeWaffle, listen } from './fakes.js'

const vocab = loadVocabulary(join(__dirname, '../../agent/vocabulary.yaml'))
const TOKEN = 'test-token'
const APP_TOKEN = 'app-only-token'
const USER = '6f1c2b1e-8d7a-4c3b-9a2e-1f0e9d8c7b6a'

type Event = ServerMessage | { type: 'audio'; replyId: number; bytes: number }

class TestClient {
  events: Event[] = []
  #ws: WebSocket
  #waiters: { pred: (e: Event) => boolean; resolve: (e: Event) => void }[] = []

  constructor(url: string) {
    this.#ws = new WebSocket(url)
    this.#ws.on('message', (data, isBinary) => {
      let e: Event
      if (isBinary) {
        const { replyId, pcm } = decodeAudio(data as Buffer)
        e = { type: 'audio', replyId, bytes: pcm.byteLength }
      } else e = JSON.parse(String(data))
      this.events.push(e)
      this.#waiters = this.#waiters.filter((w) => (w.pred(e) ? (w.resolve(e), false) : true))
    })
  }
  open() {
    return new Promise<void>((r) => this.#ws.once('open', () => r()))
  }
  send(m: object) {
    this.#ws.send(JSON.stringify({ v: 1, ...m }))
  }
  waitFor(pred: (e: Event) => boolean, timeoutMs = 5000): Promise<Event> {
    const found = this.events.find(pred)
    if (found) return Promise.resolve(found)
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('timeout')), timeoutMs)
      this.#waiters.push({ pred, resolve: (e) => (clearTimeout(timer), resolve(e)) })
    })
  }
  closed() {
    return new Promise<number>((r) => this.#ws.once('close', (code) => r(code)))
  }
  close() {
    this.#ws.close()
  }
}

/** 返答1件ぶんのイベント列が契約どおりか */
function expectReplyOrder(events: Event[], replyId: number) {
  const mine = events.filter((e) => 'replyId' in e && e.replyId === replyId)
  expect(mine[0].type).toBe('reply_start')
  expect(mine.at(-1)!.type).toBe('reply_end')
  expect(mine.at(-2)).toMatchObject({ type: 'cues', final: true })
  const finalAt = mine.findIndex((e) => e.type === 'cues' && e.final)
  expect(mine.slice(finalAt + 1).every((e) => e.type === 'reply_end')).toBe(true)
  expect(mine.filter((e) => e.type === 'reply_start')).toHaveLength(1)
}

describe('local バックエンドの契約', () => {
  let llm: Awaited<ReturnType<typeof fakeOpenAI>>
  let waffle: Awaited<ReturnType<typeof fakeWaffle>>
  let server: Server
  let url: string
  let history: MemoryHistoryStore
  const metrics: { name: string; value: number }[] = []

  async function setup(reply: string[], waffleOpts = {}, firstClauseMinChars = 0) {
    llm = await fakeOpenAI(reply)
    waffle = await fakeWaffle(waffleOpts)
    history = new MemoryHistoryStore()
    const backend = new LocalPipelineBackend({
      llm: new OpenAICompatibleLLM({ baseURL: llm.url, model: 'haiku', apiKey: 'k' }),
      tts: () => new WaffleTts({ apiKey: 'waffle-key', baseUrl: waffle.baseUrl, voiceId: 'v1' }),
      vocabulary: vocab,
      systemPrompt: 'SYSTEM',
      firstClauseMinChars,
      onMetric: (name, value) => metrics.push({ name, value }),
    })
    server = createAppServer({ sharedToken: TOKEN, appToken: APP_TOKEN, backend, history, vocabularyVersion: 1 })
    const port = await listen(server)
    url = `ws://127.0.0.1:${port}/ws`
  }

  async function connect() {
    const c = new TestClient(url)
    await c.open()
    c.send({ type: 'hello', token: TOKEN, endUserId: USER, appVersion: 'test' })
    await c.waitFor((e) => e.type === 'ready')
    c.send({ type: 'start' })
    await c.waitFor((e) => e.type === 'session')
    return c
  }

  beforeEach(() => {
    metrics.length = 0
  })
  afterEach(async () => {
    server?.close()
    await llm?.close()
    await waffle?.close()
  })

  it('user_text に reply_start、TTS 音声、cues、reply_end の順で応える', async () => {
    await setup(['こんにちは！', '<happy>今日も', '会えてうれしい</happy>。', 'なにを話す？'])
    const c = await connect()
    expect(c.events.find((e) => e.type === 'session')).toMatchObject({ transport: { kind: 'native' } })

    c.send({ type: 'user_text', utteranceId: 'u1', text: 'やあ', final: false })
    c.send({ type: 'user_text', utteranceId: 'u1', text: 'やあ', final: true })
    await c.waitFor((e) => e.type === 'reply_end')
    expectReplyOrder(c.events, 1)

    const audio = c.events.filter((e) => e.type === 'audio')
    expect(audio.length).toBeGreaterThan(0)
    expect(audio.every((e) => e.type === 'audio' && e.bytes % 2 === 0)).toBe(true)
    const cues = c.events.flatMap((e) => (e.type === 'cues' ? e.cues : []))
    expect(cues.map((x) => `${x.kind}:${x.name}`)).toEqual(expect.arrayContaining(['gesture:hello', 'emotion:happy', 'gesture:ask']))
    expect(c.events.find((e) => e.type === 'reply_end')).toMatchObject({ interrupted: false })

    // LLM には人格と履歴、TTS には文ごとの text と flush が届く
    expect(llm.requests[0]).toMatchObject({ model: 'haiku', stream: true, messages: [{ role: 'system', content: 'SYSTEM' }, { role: 'user', content: 'やあ' }] })
    expect(waffle.log.auth).toContain('Bearer waffle-key')
    const ev = waffle.log.events
    expect(ev[0]).toMatchObject({ event: 'start', request: { voice_id: 'v1', output_format: 'pcm_48000' } })
    expect(ev.filter((e) => e.event === 'text').map((e) => e.text)).toEqual(['こんにちは！', '<happy>今日も会えてうれしい</happy>。', 'なにを話す？'])
    expect(ev.at(-1)).toMatchObject({ event: 'stop' })
    expect(metrics.find((m) => m.name === 'first_audio_ms')).toBeDefined()

    c.send({ type: 'stop' })
    await c.waitFor((e) => e.type === 'session_end')
    const h = await history.load(USER)
    expect(h).toEqual([
      { role: 'user', content: 'やあ' },
      { role: 'assistant', content: 'こんにちは！<happy>今日も会えてうれしい</happy>。なにを話す？' },
    ])
    c.close()
  })

  it('返答の最初だけ読点で TTS に flush し、履歴と Cue は変わらない', async () => {
    await setup(['<happy>やっほ</happy>、今日は', 'いい天気だね、散歩に', '行こう！', 'うん、行こう。'], {}, 4)
    const c = await connect()
    c.send({ type: 'user_text', utteranceId: 'u1', text: 'ねえ', final: true })
    await c.waitFor((e) => e.type === 'reply_end')
    expect(c.events.find((e) => e.type === 'error')).toBeUndefined()
    const texts = waffle.log.events.filter((e) => e.event === 'text').map((e) => e.text)
    expect(texts).toEqual(['<happy>やっほ</happy>、', '今日はいい天気だね、散歩に行こう！', 'うん、行こう。'])
    const cues = c.events.flatMap((e) => (e.type === 'cues' ? e.cues : []))
    expect(cues.map((x) => `${x.kind}:${x.name}`)).toEqual(expect.arrayContaining(['gesture:hello', 'emotion:happy']))
    c.send({ type: 'stop' })
    await c.waitFor((e) => e.type === 'session_end')
    expect((await history.load(USER)).at(-1)).toEqual({ role: 'assistant', content: texts.join('') })
    c.close()
  })

  it('LLM が感情タグを閉じ忘れても TTS に拒まれない', async () => {
    await setup(['<sad>そうなんだ。', 'それはつらいね', '</sad>。', 'でも<happy>大丈夫'])
    const c = await connect()
    c.send({ type: 'user_text', utteranceId: 'u1', text: 'ねえ', final: true })
    await c.waitFor((e) => e.type === 'reply_end')
    expect(c.events.find((e) => e.type === 'error')).toBeUndefined()
    expect(c.events.find((e) => e.type === 'reply_end')).toMatchObject({ interrupted: false })
    const texts = waffle.log.events.filter((e) => e.event === 'text').map((e) => e.text)
    expect(texts.join('')).toBe('<sad>そうなんだ。それはつらいね</sad>。でも<happy>大丈夫</happy>')
    c.close()
  })

  it('hello の服が2着以上なら LLM が着替えのタグで着替えられる（タグは声に出ない）', async () => {
    await setup(['[outfit:maid]<happy>着替えたよ</happy>！', '[outfit:pajama]どう？'])
    const c = new TestClient(url)
    await c.open()
    const outfits = [{ id: 'default', label: 'いつもの服' }, { id: 'maid', label: 'フレンチメイド' }]
    c.send({ type: 'hello', token: TOKEN, endUserId: USER, appVersion: 'test', outfits })
    await c.waitFor((e) => e.type === 'ready')
    c.send({ type: 'start' })
    await c.waitFor((e) => e.type === 'session')
    c.send({ type: 'user_text', utteranceId: 'u1', text: 'メイド服に着替えて', final: true })
    await c.waitFor((e) => e.type === 'reply_end')
    expect(llm.requests[0].messages[0].content).toContain('[outfit:maid]（フレンチメイド）')
    const cues = c.events.flatMap((e) => (e.type === 'cues' ? e.cues : []))
    // 送られていない服（pajama）は無視する
    expect(cues.filter((x) => x.kind === 'outfit')).toEqual([{ atMs: 0, kind: 'outfit', name: 'maid', durationMs: 0, intensity: 1 }])
    const texts = waffle.log.events.filter((e) => e.event === 'text').map((e) => e.text)
    expect(texts.join('')).not.toContain('outfit')
    c.close()
  })

  it('user_speech_start で発話が止まり、履歴は話したところまでになる', async () => {
    // 1文字 = 96000 byte/s のうち 960 byte = 10ms。ゆっくり流して途中で割り込む
    await setup(['あいうえおかきくけこ。', 'さしすせそ。'], { chunkBytes: 960, chunkDelayMs: 20 })
    const c = await connect()
    c.send({ type: 'user_text', utteranceId: 'u1', text: 'ねえ', final: true })
    await c.waitFor((e) => e.type === 'audio')
    c.send({ type: 'user_speech_start' })
    const end = await c.waitFor((e) => e.type === 'reply_end')
    expect(end).toMatchObject({ interrupted: true })
    expectReplyOrder(c.events, 1)

    // 割り込み後に同じ返答の音声は来ない
    const endAt = c.events.indexOf(end)
    await new Promise((r) => setTimeout(r, 100))
    expect(c.events.slice(endAt + 1).some((e) => e.type === 'audio' && e.replyId === 1)).toBe(false)

    // Unity が鳴らした長さ（3拍ぶん）で履歴を切る
    const ms = (3 * 1000) / vocab.timing.beatsPerSecond
    c.send({ type: 'played', replyId: 1, ms, interrupted: true })
    c.send({ type: 'stop' })
    await c.waitFor((e) => e.type === 'session_end')
    const h = await history.load(USER)
    expect(h).toEqual([
      { role: 'user', content: 'ねえ' },
      { role: 'assistant', content: 'あいう' },
    ])
    c.close()
  })

  it('返答中の新しい発話は前の返答を割り込みで閉じてから次を始める', async () => {
    await setup(['あいうえおかきくけこ。'], { chunkBytes: 960, chunkDelayMs: 20 })
    const c = await connect()
    c.send({ type: 'user_text', utteranceId: 'u1', text: '一つ目', final: true })
    await c.waitFor((e) => e.type === 'audio')
    c.send({ type: 'user_text', utteranceId: 'u2', text: '二つ目', final: true })
    await c.waitFor((e) => e.type === 'reply_end' && e.replyId === 2, 8000)
    expectReplyOrder(c.events, 1)
    expectReplyOrder(c.events, 2)
    const end1 = c.events.findIndex((e) => e.type === 'reply_end' && e.replyId === 1)
    const start2 = c.events.findIndex((e) => e.type === 'reply_start' && e.replyId === 2)
    expect(end1).toBeLessThan(start2)
    c.close()
  })

  it('再接続すると前の履歴を LLM に渡す', async () => {
    await setup(['うん。'])
    const c1 = await connect()
    c1.send({ type: 'user_text', utteranceId: 'u1', text: '覚えてる？', final: true })
    await c1.waitFor((e) => e.type === 'reply_end')
    c1.close()
    await new Promise((r) => setTimeout(r, 50))
    const c2 = await connect()
    c2.send({ type: 'user_text', utteranceId: 'u2', text: 'もう一回', final: true })
    await c2.waitFor((e) => e.type === 'reply_end')
    expect((llm.requests[1] as { messages: unknown[] }).messages).toEqual([
      { role: 'system', content: 'SYSTEM' },
      { role: 'user', content: '覚えてる？' },
      { role: 'assistant', content: 'うん。' },
      { role: 'user', content: 'もう一回' },
    ])
    c2.close()
  })

  it('アプリ専用トークンでも接続できる', async () => {
    await setup(['x'])
    const c = new TestClient(url)
    await c.open()
    c.send({ type: 'hello', token: APP_TOKEN, endUserId: USER, appVersion: 'test' })
    expect(await c.waitFor((e) => e.type === 'ready' || e.type === 'error')).toMatchObject({ type: 'ready' })
    c.close()
  })

  it('共有トークンが違えば切る', async () => {
    await setup(['x'])
    const c = new TestClient(url)
    await c.open()
    const closed = c.closed()
    c.send({ type: 'hello', token: 'wrong', endUserId: USER })
    expect(await c.waitFor((e) => e.type === 'error')).toMatchObject({ code: 'unauthorized' })
    expect(await closed).toBe(4001)
  })

  it('hello の前のメッセージは受け付けない', async () => {
    await setup(['x'])
    const c = new TestClient(url)
    await c.open()
    c.send({ type: 'start' })
    expect(await c.waitFor((e) => e.type === 'error')).toMatchObject({ code: 'unauthorized' })
  })
})

describe('aniwaffle-agents バックエンド', () => {
  it('有効になるまでは start で backend_unavailable を返す', async () => {
    const server = createAppServer({
      sharedToken: TOKEN,
      backend: new AniwaffleAgentsBackend(),
      history: new MemoryHistoryStore(),
      vocabularyVersion: 1,
    })
    const port = await listen(server)
    const c = new TestClient(`ws://127.0.0.1:${(server.address() as AddressInfo).port || port}/ws`)
    await c.open()
    c.send({ type: 'hello', token: TOKEN, endUserId: USER })
    await c.waitFor((e) => e.type === 'ready')
    c.send({ type: 'start' })
    expect(await c.waitFor((e) => e.type === 'error')).toMatchObject({ code: 'backend_unavailable' })
    c.close()
    server.close()
  })
})
