import { readFileSync } from 'node:fs'
import { parse } from 'yaml'
import type { Outfit } from './protocol.js'

export interface Timing {
  beatsPerSecond: number
  kanaBeats: number
  kanjiBeats: number
  latinBeats: number
  commaPauseBeats: number
  sentencePauseBeats: number
  soundBeats: number
}

export interface ExpressionEntry { vrm?: string; intensity?: number; gesture?: string }
export interface ToneEntry { pose?: string }
export interface GestureEntry { clip: string | null; durationMs: number; pattern: string | null }

export interface Vocabulary {
  version: number
  timing: Timing
  emotion: Record<string, ExpressionEntry>
  tone: Record<string, ToneEntry>
  sound: Record<string, ExpressionEntry>
  gesture: Record<string, GestureEntry>
}

export interface Character { name: string; persona: string }

export function loadVocabulary(path: string): Vocabulary {
  const v = parse(readFileSync(path, 'utf8')) as Vocabulary
  for (const key of ['timing', 'emotion', 'tone', 'sound', 'gesture'] as const) {
    if (!v[key] || typeof v[key] !== 'object') throw new Error(`vocabulary: ${key} がない`)
  }
  for (const [name, g] of Object.entries(v.gesture)) {
    if (g.pattern) new RegExp(g.pattern, 'u') // 書式の誤りを起動時に出す
    if (!(g.durationMs > 0)) throw new Error(`vocabulary: gesture.${name}.durationMs が不正`)
  }
  return v
}

export function loadCharacter(path: string): Character {
  const c = parse(readFileSync(path, 'utf8')) as Character
  if (!c?.persona) throw new Error('character: persona がない')
  return c
}

/** 着替えの書き方（アプリが送った服が2着以上のときだけ）。システムプロンプトの後ろに足す */
export function outfitPrompt(outfits: Outfit[]): string {
  if (outfits.length < 2) return ''
  const list = outfits.map((o) => `[outfit:${o.id}]（${o.label}）`).join(' ')
  return [
    '',
    '',
    `着替え: 利用者に頼まれたときだけ、着る服のタグを返答の最初の文の先頭に1つ置く。服: ${list}`,
    '- 頼まれていないのに着替えない。タグは声に出ない。',
  ].join('\n')
}

/** LLM のシステムプロンプト。人格＋Waffle タグの書き方（語彙から生成）。 */
export function systemPrompt(v: Vocabulary, c: Character): string {
  const emotions = Object.keys(v.emotion).map((n) => `<${n}>`).join(' ')
  const tones = Object.keys(v.tone).map((n) => `<${n}>`).join(' ')
  const sounds = Object.keys(v.sound).map((n) => `[${n}]`).join(' ')
  return [
    c.persona.trim(),
    '',
    'あなたの返答はそのまま音声合成（Waffle TTS）で読み上げられ、立体ディスプレイ上のあなたの表情と身振りにもなる。',
    '次のタグで声と表情を演じること。ここにないタグは使わない。',
    `- 感情（囲んだ言葉をその気持ちで話す）: ${emotions}`,
    `- 声の調子（囲んだ言葉をその調子で話す）: ${tones}`,
    `- 音（その位置で鳴る。単独で置く）: ${sounds}`,
    '',
    'タグの決まり:',
    '- 入れ子は外側から 感情、声の調子、音 の順。例: <surprised><whispering>えっ、ほんとに？</whispering></surprised>',
    '- 囲みのタグは交差させず、文の終わり（。！？）までに必ず閉じる。',
    '- 音は [laughing] の形だけで、言葉の隣に置く。「ふふっ」のように言葉で書いた音には音タグを付けない。',
    '- 気持ちが変わるところに付け、平静な言葉には付けない。たいていの返答に1つは付ける。',
    '',
    '声に出す言葉だけを書く。マークダウン、箇条書き、絵文字、URL、名前の前置き、括弧で書く動作は書かない。',
  ].join('\n')
}
