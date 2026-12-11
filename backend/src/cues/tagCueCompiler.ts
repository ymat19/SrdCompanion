// local モードの Cue 生成。LLM が書いた Waffle タグの位置と、拍数による発話時間の推定から Cue を作る。
// 推定の精度を上げるときはこのファイルと text.ts だけを書き換える。

import type { Cue } from '../protocol.js'
import type { Vocabulary } from '../vocabulary.js'
import { beatsOf, spokenText, tokenize } from './text.js'

export class TagCueCompiler {
  #v: Vocabulary
  #gestures: { name: string; re: RegExp; durationMs: number }[]
  /** これまでに足した文の推定発話時間の合計（= 次の文の開始時刻） */
  #offsetMs = 0

  constructor(v: Vocabulary) {
    this.#v = v
    this.#gestures = Object.entries(v.gesture)
      .filter(([, g]) => g.pattern)
      .map(([name, g]) => ({ name, re: new RegExp(g.pattern!, 'u'), durationMs: g.durationMs }))
  }

  get offsetMs(): number {
    return this.#offsetMs
  }

  /** 1文ぶんの Cue。文は TTS に flush した順に渡す。 */
  addSentence(sentence: string): Cue[] {
    const t = this.#v.timing
    const msPerBeat = 1000 / t.beatsPerSecond
    const start = this.#offsetMs
    const cues: Cue[] = []
    const open: { kind: 'emotion' | 'tone'; name: string; atBeat: number }[] = []
    let beats = 0

    const gesture = this.#gestureFor(spokenText(sentence))
    if (gesture) cues.push(this.#gesture(gesture.name, start))

    for (const tok of tokenize(sentence)) {
      if (tok.kind === 'text') {
        beats += beatsOf(tok.text, t)
      } else if (tok.kind === 'open') {
        const kind = tok.name in this.#v.emotion ? 'emotion' : tok.name in this.#v.tone ? 'tone' : null
        if (kind) open.push({ kind, name: tok.name, atBeat: beats })
      } else if (tok.kind === 'close') {
        const i = open.findLastIndex((o) => o.name === tok.name)
        if (i >= 0) {
          const o = open.splice(i, 1)[0]
          cues.push(this.#span(o.kind, o.name, start + o.atBeat * msPerBeat, (beats - o.atBeat) * msPerBeat))
        }
      } else if (tok.kind === 'sound') {
        const s = this.#v.sound[tok.name]
        if (s) {
          const at = start + beats * msPerBeat
          const dur = t.soundBeats * msPerBeat
          const cue: Cue = { atMs: at, kind: 'sound', name: tok.name, durationMs: dur, intensity: s.intensity ?? 1 }
          if (s.vrm) cue.expression = s.vrm
          cues.push(cue)
          if (s.gesture && this.#v.gesture[s.gesture]) cues.push(this.#gesture(s.gesture, at))
        }
        beats += t.soundBeats
      }
    }
    // 閉じ忘れの囲みは文末まで
    for (const o of open) cues.push(this.#span(o.kind, o.name, start + o.atBeat * msPerBeat, (beats - o.atBeat) * msPerBeat))

    this.#offsetMs = start + beats * msPerBeat
    return cues
      .map((c) => ({ ...c, atMs: Math.round(c.atMs), durationMs: Math.round(c.durationMs) }))
      .sort((a, b) => a.atMs - b.atMs)
  }

  #span(kind: 'emotion' | 'tone', name: string, atMs: number, durationMs: number): Cue {
    if (kind === 'tone') {
      const pose = this.#v.tone[name]?.pose
      return { atMs, kind, name, durationMs, intensity: 1, ...(pose ? { pose } : {}) }
    }
    const e = this.#v.emotion[name]
    return { atMs, kind, name, durationMs, intensity: e?.intensity ?? 1, ...(e?.vrm ? { expression: e.vrm } : {}) }
  }

  #gesture(name: string, atMs: number): Cue {
    const g = this.#v.gesture[name]
    return { atMs, kind: 'gesture', name, durationMs: g.durationMs, intensity: 1, ...(g.clip ? { clip: g.clip } : {}) }
  }

  #gestureFor(text: string) {
    return this.#gestures.find((g) => g.re.test(text.trim()))
  }
}
