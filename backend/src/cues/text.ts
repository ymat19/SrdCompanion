// Waffle タグ付きテキストの扱い: 文の切り出し、タグの分解、拍数による発話時間の推定。

import type { Timing } from '../vocabulary.js'

export type Token =
  | { kind: 'text'; text: string }
  | { kind: 'open'; name: string }
  | { kind: 'close'; name: string }
  | { kind: 'sound'; name: string }

const TAG = /<(\/?)([a-z][a-z:]*)>|\[([a-z]+)\]/g

export function tokenize(text: string): Token[] {
  const out: Token[] = []
  let last = 0
  for (const m of text.matchAll(TAG)) {
    if (m.index > last) out.push({ kind: 'text', text: text.slice(last, m.index) })
    if (m[3]) out.push({ kind: 'sound', name: m[3] })
    else out.push({ kind: m[1] ? 'close' : 'open', name: m[2] })
    last = m.index + m[0].length
  }
  if (last < text.length) out.push({ kind: 'text', text: text.slice(last) })
  return out
}

/** 着替えのタグ [outfit:<id>]。声に出さず、Cue の outfit にする */
const OUTFIT_TAG = /\[outfit:([a-z0-9_-]+)\]/g

/** 着替えのタグを取り除き、その id を返す */
export function takeOutfits(text: string): { text: string; ids: string[] } {
  const ids = [...text.matchAll(OUTFIT_TAG)].map((m) => m[1])
  return { text: ids.length ? text.replace(OUTFIT_TAG, '') : text, ids }
}

/** タグを除いた言葉（字幕・身振りの判定用） */
export function spokenText(text: string): string {
  return text.replace(OUTFIT_TAG, '').replace(TAG, '')
}

/** 末尾で開いたままの囲みタグの数 */
export function openSpanDepth(text: string): number {
  let depth = 0
  for (const t of tokenize(text)) {
    if (t.kind === 'open') depth++
    else if (t.kind === 'close') depth = Math.max(0, depth - 1)
  }
  return depth
}

/**
 * 囲みタグの対応を取る。対応する開きがない閉じタグは捨て、閉じ忘れは末尾で閉じる。
 * Waffle TTS は閉じていない囲みタグがあると要求ごと拒むので、TTS に渡す前に必ず通す。
 */
export function balanceTags(text: string): string {
  const open: string[] = []
  let out = ''
  for (const t of tokenize(text)) {
    if (t.kind === 'text') out += t.text
    else if (t.kind === 'sound') out += `[${t.name}]`
    else if (t.kind === 'open') {
      open.push(t.name)
      out += `<${t.name}>`
    } else {
      const i = open.lastIndexOf(t.name)
      if (i < 0) continue
      // 内側で閉じ忘れたものを先に閉じる
      while (open.length > i + 1) out += `</${open.pop()}>`
      open.pop()
      out += `</${t.name}>`
    }
  }
  while (open.length) out += `</${open.pop()}>`
  return out.replace(/<([a-z][a-z:]*)>(\s*)<\/\1>/g, '$2')
}

const SMALL_KANA = /[ぁぃぅぇぉゃゅょゎァィゥェォャュョヮ]/u
const KANA = /[\p{Script=Hiragana}\p{Script=Katakana}ー]/u
const KANJI = /\p{Script=Han}/u
const LATIN = /[\p{Script=Latin}\p{Nd}]/u
const COMMA = /[、,，]/u
const STOP = /[。．.！!？?…♪]/u

/** タグなしの言葉の拍数 */
export function beatsOf(text: string, t: Timing): number {
  let beats = 0
  for (const ch of text) {
    if (SMALL_KANA.test(ch)) continue
    if (KANA.test(ch)) beats += t.kanaBeats
    else if (KANJI.test(ch)) beats += t.kanjiBeats
    else if (LATIN.test(ch)) beats += t.latinBeats
    else if (COMMA.test(ch)) beats += t.commaPauseBeats
    else if (STOP.test(ch)) beats += t.sentencePauseBeats
  }
  return beats
}

/** タグ付きテキストの推定発話時間（ms） */
export function durationMs(text: string, t: Timing): number {
  let beats = 0
  for (const tok of tokenize(text)) {
    if (tok.kind === 'text') beats += beatsOf(tok.text, t)
    else if (tok.kind === 'sound') beats += t.soundBeats
  }
  return (beats / t.beatsPerSecond) * 1000
}

/**
 * 話し始めから ms までに話し終えたテキスト（タグ付きのまま、開いた囲みは閉じる）。
 * 割り込まれた返答の履歴を、話したところまでに切るのに使う。
 */
export function truncateAtMs(text: string, ms: number, t: Timing): string {
  const budget = (ms / 1000) * t.beatsPerSecond
  let beats = 0
  let out = ''
  const open: string[] = []
  for (const tok of tokenize(text)) {
    if (tok.kind === 'open') {
      out += `<${tok.name}>`
      open.push(tok.name)
    } else if (tok.kind === 'close') {
      out += `</${tok.name}>`
      open.pop()
    } else if (tok.kind === 'sound') {
      if (beats + t.soundBeats > budget) break
      beats += t.soundBeats
      out += `[${tok.name}]`
    } else {
      let done = false
      for (const ch of tok.text) {
        const b = beatsOf(ch, t)
        if (b > 0 && beats + b > budget) {
          done = true
          break
        }
        beats += b
        out += ch
      }
      if (done) break
    }
  }
  while (open.length) out += `</${open.pop()}>`
  return out.replace(/<([a-z][a-z:]*)><\/\1>/g, '')
}

const SENTENCE_END = /[。！？!?…♪\n]+/gu
const CLAUSE_END = /[、，]+/gu

export interface SentenceSplitterOptions {
  /**
   * 返答の最初の1つだけ、読点（、）でも切る。最初の音声を早く出すため。
   * 切る前の言葉（タグを除く）がこの文字数以上のときだけ切る。0 なら読点では切らない。
   * 2つ目以降は文末だけで切り、読み上げの抑揚を崩さない。
   */
  firstClauseMinChars?: number
}

/**
 * LLM の出力を文に切る。囲みタグが閉じた文末だけで切るので、切り出した文はそのまま TTS に flush できる。
 */
export class SentenceSplitter {
  #pending = ''
  #emitted = 0
  #firstClauseMinChars: number

  constructor(o: SentenceSplitterOptions = {}) {
    this.#firstClauseMinChars = o.firstClauseMinChars ?? 0
  }

  push(delta: string): string[] {
    this.#pending += delta
    const out: string[] = []
    for (;;) {
      const cut = this.#findCut()
      if (cut <= 0) break
      const s = this.#pending.slice(0, cut)
      this.#pending = this.#pending.slice(cut)
      if (s.trim()) {
        out.push(s)
        this.#emitted++
      }
    }
    return out
  }

  /** 残りを全部返す（返答の終わり） */
  flush(): string[] {
    const rest = this.#pending
    this.#pending = ''
    return rest.trim() ? [rest] : []
  }

  #findCut(): number {
    const p = this.#pending
    // 文末: 最初に切れる位置。続きを待つ必要があればその位置で止める
    let sentence = -1
    let limit = p.length
    for (const m of p.matchAll(SENTENCE_END)) {
      const at = this.#cutAfter(p, m.index + m[0].length)
      if (at === 0) continue
      if (at > 0) sentence = at
      limit = m.index
      break
    }
    // 返答の最初の1つだけ、それより前の読点でも切る
    if (this.#emitted === 0 && this.#firstClauseMinChars > 0) {
      for (const m of p.matchAll(CLAUSE_END)) {
        if (m.index >= limit) break
        const end = m.index + m[0].length
        if ([...spokenText(p.slice(0, end)).trim()].length < this.#firstClauseMinChars) continue
        const at = this.#cutAfter(p, end)
        if (at === -1) return -1
        if (at > 0) return at
      }
    }
    return sentence
  }

  /** 区切り記号の直後 at で切れるなら切る位置、まだ分からなければ -1、囲みが開いていて切れなければ 0 */
  #cutAfter(p: string, at: number): number {
    // 区切り記号の直後に続く閉じタグは同じ文に含める
    const closing = /^(\s*<\/[a-z][a-z:]*>)+/.exec(p.slice(at))
    if (closing) at += closing[0].length
    const rest = p.slice(at).trimStart()
    // 区切り記号や閉じタグがまだ続くかもしれないときは、次の文字が来るまで待つ
    if (rest === '' || /^<\/?[a-z:]*$/.test(rest)) return -1
    return openSpanDepth(p.slice(0, at)) === 0 ? at : 0
  }
}
