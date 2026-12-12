import { join, resolve } from 'node:path'
import * as Sentry from '@sentry/node'
import { AniwaffleAgentsBackend } from './conversation/agents.js'
import { LocalPipelineBackend } from './conversation/local.js'
import type { ConversationBackend } from './conversation/types.js'
import { FileHistoryStore } from './history.js'
import { OpenAICompatibleLLM } from './llm.js'
import { createAppServer } from './server.js'
import { WaffleTts } from './tts/waffle.js'
import { loadCharacter, loadVocabulary, systemPrompt } from './vocabulary.js'

function env(name: string, fallback?: string): string {
  const v = process.env[name]?.trim()
  if (v) return v
  if (fallback !== undefined) return fallback
  throw new Error(`環境変数 ${name} が要る`)
}

// 秘密情報は出さない。値ではなくイベント名と数値だけを JSON 1行で出す。
function log(event: string, data?: Record<string, unknown>) {
  console.log(JSON.stringify({ t: new Date().toISOString(), event, ...data }))
  // 会話中のエラー（LLM、TTS など）は Bugsink にも送る（instrument.ts）。code ごとに1つの issue にまとめる
  if (event === 'error') {
    const code = String(data?.code ?? 'unknown')
    Sentry.captureMessage(`${code}: ${String(data?.message ?? '')}`, {
      level: 'error',
      tags: { code },
      fingerprint: ['session_error', code],
    })
  }
}

const agentDir = resolve(env('AGENT_DIR', '../agent'))
const vocabulary = loadVocabulary(join(agentDir, 'vocabulary.yaml'))
const character = loadCharacter(join(agentDir, 'character.yaml'))

const mode = env('CONVERSATION_BACKEND', 'local')
let backend: ConversationBackend
if (mode === 'local') {
  const llm = new OpenAICompatibleLLM({
    baseURL: env('LLM_BASE_URL', 'http://llm-gateway:8000/v1'),
    model: env('LLM_MODEL', 'haiku'),
    apiKey: process.env.LLM_API_KEY,
    maxTokens: Number(env('LLM_MAX_TOKENS', '400')),
  })
  const waffle = {
    apiKey: env('ANIWAFFLE_API_KEY'),
    baseUrl: env('ANIWAFFLE_BASE_URL', 'https://aniwaffle.com'),
    voiceId: env('WAFFLE_VOICE_ID', 'builtin_voice_062'),
    model: env('WAFFLE_MODEL', 'waffle:0.1-flash-preview'),
    userAgent: 'srdcompanion-backend/0.1.0',
  }
  backend = new LocalPipelineBackend({
    llm,
    tts: () => new WaffleTts(waffle),
    vocabulary,
    systemPrompt: systemPrompt(vocabulary, character),
    maxHistoryMessages: Number(env('HISTORY_MAX_MESSAGES', '40')),
    firstClauseMinChars: Number(env('FIRST_CLAUSE_MIN_CHARS', '6')),
    onMetric: (name, value, extra) => log('metric', { name, ms: Math.round(value), ...extra }),
  })
} else if (mode === 'aniwaffle-agents') {
  backend = new AniwaffleAgentsBackend()
} else {
  throw new Error(`CONVERSATION_BACKEND は local か aniwaffle-agents（指定: ${mode}）`)
}

const dataDir = resolve(env('DATA_DIR', './data'))
const server = createAppServer({
  sharedToken: env('SHARED_TOKEN'),
  appToken: process.env.APP_TOKEN?.trim() || undefined,
  backend,
  history: new FileHistoryStore(join(dataDir, 'history')),
  vocabularyVersion: vocabulary.version,
  log,
})

const port = Number(env('PORT', '8080'))
server.listen(port, () => log('listening', { port, backend: mode }))

for (const sig of ['SIGINT', 'SIGTERM'] as const) {
  process.on(sig, () => {
    log('shutdown', { signal: sig })
    // 接続中のアプリには 1001 Going Away で閉じたことを伝え（異常切断に見せない）、履歴を保存してから終わる。
    // Docker の既定の猶予（10 秒）より前に必ず終わる
    void server.shutdown(2500).finally(() => process.exit(0))
    setTimeout(() => process.exit(0), 5000).unref()
  })
}
