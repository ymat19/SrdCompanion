// 初音声までの時間を計測する。実際の LLM（LLM_BASE_URL）と Aniwaffle TTS を使う。
// 使い方（backend コンテナ内）: node dist/scripts/latency.js [回数]。コンテナ外では LLM_BASE_URL を指定する
// 結果は JSON で標準出力に出す（秘密情報は出さない）。

import { join, resolve } from 'node:path'
import { LocalPipelineBackend } from '../src/conversation/local.js'
import { OpenAICompatibleLLM } from '../src/llm.js'
import { WaffleTts } from '../src/tts/waffle.js'
import { loadCharacter, loadVocabulary, systemPrompt } from '../src/vocabulary.js'

const runs = Number(process.argv[2] ?? 5)
const agentDir = resolve(process.env.AGENT_DIR ?? '../agent')
const vocabulary = loadVocabulary(join(agentDir, 'vocabulary.yaml'))
const character = loadCharacter(join(agentDir, 'character.yaml'))
const apiKey = process.env.ANIWAFFLE_API_KEY
if (!apiKey) throw new Error('ANIWAFFLE_API_KEY が要る')

const prompts = ['こんにちは！', '今日はちょっと疲れちゃった。', '好きな食べ物はなに？', 'さっきの話の続きをしよう。', 'おやすみ！']

interface Sample { firstTokenMs?: number; firstAudioMs?: number; replyMs?: number; error?: string }

const samples: Sample[] = []
for (let i = 0; i < runs; i++) {
  const sample: Sample = {}
  const backend = new LocalPipelineBackend({
    llm: new OpenAICompatibleLLM({
      baseURL: process.env.LLM_BASE_URL ?? 'http://llm-gateway:8000/v1',   // backend と同じ既定（コンテナ内でそのまま動く）
      model: process.env.LLM_MODEL ?? 'haiku',
      apiKey: process.env.LLM_API_KEY,
      timeoutMs: 120_000,
    }),
    tts: () =>
      new WaffleTts({
        apiKey,
        baseUrl: process.env.ANIWAFFLE_BASE_URL,
        voiceId: process.env.WAFFLE_VOICE_ID ?? 'builtin_voice_062',
        model: process.env.WAFFLE_MODEL,
      }),
    vocabulary,
    systemPrompt: systemPrompt(vocabulary, character),
    onMetric: (name, value) => {
      if (name === 'first_token_ms') sample.firstTokenMs = Math.round(value)
      if (name === 'first_audio_ms') sample.firstAudioMs = Math.round(value)
      if (name === 'reply_ms') sample.replyMs = Math.round(value)
    },
  })
  const done = new Promise<void>((resolveDone) => {
    void backend
      .start({
        endUserId: '00000000-0000-4000-8000-000000000000',
        history: [],
        events: {
          replyStart() {},
          audio() {},
          cues() {},
          transcript() {},
          error(code, message) {
            sample.error = `${code}: ${message}`
          },
          replyEnd() {
            resolveDone()
          },
        },
      })
      .then(async (s) => {
        // 認識の途中結果が出た時点で TTS を先に開く本番の動きに合わせる
        s.userText!({ utteranceId: `u${i}`, text: prompts[i % prompts.length], final: false })
        await new Promise((r) => setTimeout(r, 1000))
        s.userText!({ utteranceId: `u${i}`, text: prompts[i % prompts.length], final: true })
        await done
        await s.close()
      })
  })
  await done
  samples.push(sample)
  console.error(`run ${i + 1}/${runs}: ${JSON.stringify(sample)}`)
}

const ok = samples.map((s) => s.firstAudioMs).filter((x): x is number => x !== undefined).sort((a, b) => a - b)
const median = ok.length ? ok[Math.floor(ok.length / 2)] : null
console.log(JSON.stringify({ model: process.env.LLM_MODEL ?? 'haiku', runs, firstAudioMedianMs: median, samples }, null, 2))
