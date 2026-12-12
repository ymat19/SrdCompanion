import { describe, expect, it } from 'vitest'
import { join } from 'node:path'
import { balanceTags, beatsOf, durationMs, openSpanDepth, SentenceSplitter, spokenText, truncateAtMs } from '../src/cues/text.js'
import { TagCueCompiler } from '../src/cues/tagCueCompiler.js'
import { loadCharacter, loadVocabulary, systemPrompt } from '../src/vocabulary.js'

const vocab = loadVocabulary(join(__dirname, '../../agent/vocabulary.yaml'))
const t = vocab.timing

describe('SentenceSplitter', () => {
  it('文末で切り、閉じタグは同じ文に入れる', () => {
    const s = new SentenceSplitter()
    const out = [...s.push('<happy>やった！</ha'), ...s.push('ppy>次は'), ...s.push('どうする？'), ...s.push('うん')]
    expect(out).toEqual(['<happy>やった！</happy>', '次はどうする？'])
    expect(s.flush()).toEqual(['うん'])
  })

  it('囲みが開いている間は切らない', () => {
    const s = new SentenceSplitter()
    expect(s.push('<sad>そうなんだ。残念だね。</sad>')).toEqual([])
    expect(s.push('また')).toEqual(['<sad>そうなんだ。残念だね。</sad>'])
  })

  it('返答の最初だけ、長さが足りる読点でも切る', () => {
    const s = new SentenceSplitter({ firstClauseMinChars: 6 })
    expect(s.push('うん、')).toEqual([])
    expect(s.push('今日はいい天気だね、散歩に')).toEqual(['うん、今日はいい天気だね、'])
    // 2つ目以降は文末だけ
    expect(s.push('行こうか、それとも家で')).toEqual([])
    expect(s.push('過ごす？そうしよう')).toEqual(['散歩に行こうか、それとも家で過ごす？'])
  })

  it('読点で切るのは囲みタグが閉じているときだけ', () => {
    const s = new SentenceSplitter({ firstClauseMinChars: 4 })
    expect(s.push('<happy>今日も会えて、うれしい</happy>。')).toEqual([])
    expect(s.push('また')).toEqual(['<happy>今日も会えて、うれしい</happy>。'])
    const t = new SentenceSplitter({ firstClauseMinChars: 4 })
    expect(t.push('<happy>こんにちは</happy>、元気？')).toEqual(['<happy>こんにちは</happy>、'])
    expect(t.push('うん')).toEqual(['元気？'])
  })

  it('読点の直後の閉じタグは前に含める', () => {
    const s = new SentenceSplitter({ firstClauseMinChars: 4 })
    expect(s.push('<sad>それは残念、</sad>でも')).toEqual(['<sad>それは残念、</sad>'])
  })

  it('既定では読点で切らない', () => {
    const s = new SentenceSplitter()
    expect(s.push('今日はいい天気だね、散歩に')).toEqual([])
  })

  it('文末記号の連続を待つ', () => {
    const s = new SentenceSplitter()
    expect(s.push('えっ！')).toEqual([])
    expect(s.push('？ほんと')).toEqual(['えっ！？'])
  })
})

describe('balanceTags', () => {
  it('閉じ忘れを末尾で閉じる', () => {
    expect(balanceTags('<sad>そうなんだ。')).toBe('<sad>そうなんだ。</sad>')
    expect(balanceTags('<happy>うれしい<surprised>えっ')).toBe('<happy>うれしい<surprised>えっ</surprised></happy>')
  })
  it('対応する開きのない閉じタグは捨てる', () => {
    expect(balanceTags('そうだね</sad>。')).toBe('そうだね。')
    expect(balanceTags('</happy>')).toBe('')
  })
  it('内側の閉じ忘れは外側を閉じる前に閉じる', () => {
    expect(balanceTags('<happy>a<sad>b</happy>c')).toBe('<happy>a<sad>b</sad></happy>c')
  })
  it('対応が取れた文と音のタグはそのまま', () => {
    const s = '<happy>今日も会えてうれしい</happy>。[laughing]'
    expect(balanceTags(s)).toBe(s)
  })
})

describe('拍数の推定', () => {
  it('かな・漢字・小書き文字', () => {
    expect(beatsOf('きょう', t)).toBe(2)
    expect(beatsOf('今日', t)).toBe(4)
    expect(beatsOf('ね、', t)).toBe(1 + t.commaPauseBeats)
  })
  it('タグは時間に入らず、音は入る', () => {
    expect(durationMs('<happy>あ</happy>', t)).toBeCloseTo(1000 / t.beatsPerSecond)
    expect(durationMs('[laughing]', t)).toBeCloseTo((t.soundBeats * 1000) / t.beatsPerSecond)
  })
  it('話したところまでで切り、開いた囲みは閉じる', () => {
    const ms = (3 * 1000) / t.beatsPerSecond
    expect(truncateAtMs('<happy>あいうえお</happy>かきく', ms, t)).toBe('<happy>あいう</happy>')
    expect(truncateAtMs('<happy>あ</happy>', 0, t)).toBe('')
  })
  it('spokenText と openSpanDepth', () => {
    expect(spokenText('<happy>やった[laughing]！</happy>')).toBe('やった！')
    expect(openSpanDepth('<happy><whispering>あ</whispering>')).toBe(1)
  })
})

describe('TagCueCompiler', () => {
  it('感情・音・身振りの Cue を時刻付きで作り、文ごとに時刻を進める', () => {
    const c = new TagCueCompiler(vocab)
    const msPerBeat = 1000 / t.beatsPerSecond
    const first = c.addSentence('こんにちは！')
    expect(first).toEqual([
      { atMs: 0, kind: 'gesture', name: 'hello', durationMs: vocab.gesture.hello.durationMs, intensity: 1, clip: 'VRMA_02' },
    ])
    const start = c.offsetMs
    expect(start).toBeCloseTo((5 + t.sentencePauseBeats) * msPerBeat, 0)

    const second = c.addSentence('ねえ<happy>うれしい[laughing]</happy>。')
    const happy = second.find((x) => x.kind === 'emotion')!
    expect(happy.name).toBe('happy')
    expect(happy.atMs).toBe(Math.round(start + 2 * msPerBeat))
    expect(happy.durationMs).toBe(Math.round((4 + t.soundBeats) * msPerBeat))
    const laugh = second.find((x) => x.kind === 'sound')!
    expect(laugh.atMs).toBe(Math.round(start + 6 * msPerBeat))
    expect(second.some((x) => x.kind === 'gesture' && x.name === 'laugh')).toBe(true)
  })

  it('表情・クリップ・姿勢を語彙から Cue に付ける', () => {
    const c = new TagCueCompiler(vocab)
    const cues = c.addSentence('<afraid><whispering>なるほど[sighing]</whispering></afraid>。')
    const by = (kind: string) => cues.find((x) => x.kind === kind)!
    expect(by('emotion')).toMatchObject({ name: 'afraid', expression: 'surprised', intensity: 0.5 })
    expect(by('tone')).toMatchObject({ name: 'whispering', pose: 'lean_forward' })
    expect(by('sound')).toMatchObject({ name: 'sighing', expression: 'relaxed' })
    const nod = by('gesture')
    expect(nod.name).toBe('nod')
    expect(nod.clip).toBeUndefined()
    expect(new TagCueCompiler(vocab).addSentence('[coughing]')[0].expression).toBeUndefined()
  })

  it('語彙にないタグは Cue にしない', () => {
    const c = new TagCueCompiler(vocab)
    expect(c.addSentence('<left:near>あ</left:near>')).toEqual([])
  })
})

describe('systemPrompt', () => {
  it('語彙のタグを全部含む', () => {
    const p = systemPrompt(vocab, loadCharacter(join(__dirname, '../../agent/character.yaml')))
    for (const n of Object.keys(vocab.emotion)) expect(p).toContain(`<${n}>`)
    for (const n of Object.keys(vocab.sound)) expect(p).toContain(`[${n}]`)
  })
})
