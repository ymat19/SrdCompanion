// e2e テスト（ci/e2e/run-simulator.sh）用: 本物のバックエンドの上流（LLM と Aniwaffle TTS）の偽物。外部には繋がない。
//   POST /v1/chat/completions: 決まった返答を OpenAI 互換 SSE で返す
//   POST /v1/tts             : Aniwaffle の同期 TTS と同じ形。文字数ぶんの声らしい音（48 kHz s16le、倍音つき 160 Hz）を返す
// 使い方: node ci/e2e/fake-upstreams.mjs <port>
import { createServer } from 'node:http'

const port = Number(process.argv[2] ?? 18081)
const REPLY = ['こんにちは、', '今日も一緒に', 'お話ししようね。']
const SAMPLES_PER_CHAR = 48000 * 0.12 // 1文字 120 ms

function voicePcm(samples, phase) {
  const buf = Buffer.alloc(samples * 2)
  for (let i = 0; i < samples; i++) {
    const t = (phase + i) / 48000
    // 母音らしく: 基本 160 Hz と 700 Hz・1200 Hz あたりの倍音、音節ごとの抑揚
    const env = 0.55 + 0.45 * Math.sin(2 * Math.PI * 4 * t)
    const v = 0.5 * Math.sin(2 * Math.PI * 160 * t) + 0.3 * Math.sin(2 * Math.PI * 800 * t) + 0.2 * Math.sin(2 * Math.PI * 1120 * t)
    buf.writeInt16LE(Math.round(v * env * 0.6 * 32767), i * 2)
  }
  return buf
}

const server = createServer(async (req, res) => {
  if (req.method === 'POST' && req.url?.endsWith('/chat/completions')) {
    for await (const _ of req);
    res.writeHead(200, { 'content-type': 'text/event-stream' })
    const chunk = (delta, finish = null) =>
      `data: ${JSON.stringify({ id: 'smoke', object: 'chat.completion.chunk', created: 0, model: 'smoke', choices: [{ index: 0, delta, finish_reason: finish }] })}\n\n`
    for (const piece of REPLY) {
      res.write(chunk({ content: piece }))
      await new Promise((r) => setTimeout(r, 20))
    }
    res.write(chunk({}, 'stop'))
    res.end('data: [DONE]\n\n')
    console.log(JSON.stringify({ fake: 'llm', replied: REPLY.join('') }))
    return
  }
  if (req.method === 'POST' && req.url === '/v1/tts') {
    let body = ''
    for await (const c of req) body += c
    const text = String(JSON.parse(body).text ?? '').replace(/<[^>]+>|\[[a-z]+\]/g, '')
    const pcm = voicePcm(Math.round([...text].length * SAMPLES_PER_CHAR), 0)
    res.writeHead(200, { 'content-type': 'audio/pcm;rate=48000;channels=1' }).end(pcm)
    console.log(JSON.stringify({ fake: 'tts', samples: pcm.length / 2 }))
    return
  }
  res.writeHead(404).end()
})

server.listen(port, '127.0.0.1', () => console.log(JSON.stringify({ fake: 'listening', port })))
