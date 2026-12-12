// Aniwaffle のプリセット音声を一覧し、各音声で短い見本を合成する。
// 使い方: npm run build && ANIWAFFLE_API_KEY=... node dist/scripts/voice-samples.js <出力先>
// 出力: <出力先>/voices.json と <出力先>/<voice_id>_<n>.pcm（24 kHz mono s16le）。秘密情報は出さない。

import { mkdirSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import WebSocket from 'ws'

const outDir = process.argv[2] ?? 'voice-samples'
const apiKey = process.env.ANIWAFFLE_API_KEY?.trim()
if (!apiKey) throw new Error('ANIWAFFLE_API_KEY が要る')
const baseUrl = (process.env.ANIWAFFLE_BASE_URL ?? 'https://aniwaffle.com').replace(/\/+$/, '')
const model = process.env.WAFFLE_MODEL ?? 'waffle:0.1-flash-preview'
const headers = { Authorization: `Bearer ${apiKey}`, 'User-Agent': 'srdcompanion-voice-samples/0.1.0' }

const texts = ['こんにちは、今日はどんな一日だった？', '<happy>えへへ、会えてすっごくうれしいな！</happy>']

interface Voice { id: string; name: string; [k: string]: unknown }

function synth(voiceId: string, text: string): Promise<Buffer> {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(`${baseUrl.replace(/^http/, 'ws')}/v1/tts/stream`, { headers })
    const chunks: Buffer[] = []
    const timer = setTimeout(() => { ws.close(); reject(new Error('timeout')) }, 60_000)
    ws.on('open', () => {
      ws.send(JSON.stringify({ event: 'start', request: { voice_id: voiceId, model, output_format: 'pcm_24000' } }))
      ws.send(JSON.stringify({ event: 'text', text }))
      ws.send(JSON.stringify({ event: 'stop' }))
    })
    ws.on('message', (data, isBinary) => {
      if (isBinary) return
      const ev = JSON.parse(String(data)) as { event?: string; audio?: string; code?: string; detail?: string }
      if (ev.event === 'audio' && ev.audio) chunks.push(Buffer.from(ev.audio, 'base64'))
      else if (ev.event === 'finish') { clearTimeout(timer); ws.close(); resolve(Buffer.concat(chunks)) }
      else if (ev.event === 'error') { clearTimeout(timer); ws.close(); reject(new Error(`${ev.code ?? 'error'}${ev.detail ? `: ${ev.detail}` : ''}`)) }
    })
    ws.on('error', (e) => { clearTimeout(timer); reject(e) })
  })
}

// 同時に話せる数に上限がある（rate_limited）。1本ずつ、断られたら待って再試行する。
async function synthRetry(voiceId: string, text: string): Promise<Buffer> {
  for (let attempt = 1; ; attempt++) {
    try {
      return await synth(voiceId, text)
    } catch (e) {
      if (attempt >= 10 || !(e as Error).message.startsWith('rate_limited')) throw e
      await new Promise((r) => setTimeout(r, 2000 * attempt))
    }
  }
}

const res = await fetch(`${baseUrl}/v1/voices`, { headers })
if (!res.ok) throw new Error(`GET /v1/voices: ${res.status}`)
const { voices } = (await res.json()) as { voices: Voice[] }
console.log(`voices: ${voices.length}`)
mkdirSync(outDir, { recursive: true })

const results: (Voice & { samples: { text: string; file?: string; error?: string }[] })[] = voices.map((v) => ({ ...v, samples: [] }))
let next = 0
async function worker() {
  while (next < results.length) {
    const v = results[next++]
    for (const [i, text] of texts.entries()) {
      try {
        const pcm = await synthRetry(v.id, text)
        const file = `${v.id}_${i}.pcm`
        writeFileSync(join(outDir, file), pcm)
        v.samples.push({ text, file })
      } catch (e) {
        v.samples.push({ text, error: (e as Error).message })
      }
    }
    console.log(`${v.id}: ${v.samples.map((s) => (s.file ? 'ok' : `NG ${s.error}`)).join(', ')}`)
  }
}
await Promise.all(Array.from({ length: 1 }, worker))
writeFileSync(join(outDir, 'voices.json'), JSON.stringify({ model, texts, voices: results }, null, 2))
