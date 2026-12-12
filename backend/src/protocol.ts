// Unity とバックエンドの WebSocket メッセージ（v: 1）。
// JSON はテキストメッセージ。local の TTS 音声だけはバイナリメッセージで送る:
//   先頭4バイト = replyId（uint32 little-endian）、続き = 48 kHz モノラル 16bit little-endian PCM。

export const PROTOCOL_VERSION = 1
export const AUDIO_SAMPLE_RATE = 48000
export const AUDIO_HEADER_BYTES = 4

export type CueKind = 'emotion' | 'tone' | 'sound' | 'gesture' | 'outfit'

export interface Cue {
  /** 発話開始（相手の声が鳴り始めた時刻）からの相対時刻 */
  atMs: number
  kind: CueKind
  name: string
  durationMs: number
  intensity: number
  /** emotion / sound: 表情の VRM プリセット名（happy など）。語彙で決める */
  expression?: string
  /** gesture: .vrma のクリップ名（クリップなしの身振りでは付けない） */
  clip?: string
  /** tone: 姿勢の名前（lean_forward など） */
  pose?: string
}

/** アバターが着替えられる服（アプリが hello で送る。id は Cue の outfit の name） */
export interface Outfit {
  id: string
  label: string
}

export type Transport = { kind: 'native' } | { kind: 'livekit'; url: string; token: string }

// Unity → バックエンド
export type ClientMessage =
  | { v: 1; type: 'hello'; token: string; endUserId: string; appVersion?: string; outfits?: Outfit[] }
  | { v: 1; type: 'start' }
  | { v: 1; type: 'stop'; reason?: string }
  | { v: 1; type: 'user_speech_start' }
  | { v: 1; type: 'user_text'; utteranceId: string; text: string; final: boolean }
  | { v: 1; type: 'played'; replyId: number; ms: number; interrupted: boolean }

// バックエンド → Unity
export type ServerMessage =
  | { v: 1; type: 'ready'; vocabularyVersion: number }
  | { v: 1; type: 'session'; transport: Transport }
  | { v: 1; type: 'reply_start'; replyId: number }
  | { v: 1; type: 'cues'; replyId: number; cues: Cue[]; final: boolean }
  | { v: 1; type: 'reply_end'; replyId: number; interrupted: boolean }
  | { v: 1; type: 'transcript'; role: 'user' | 'assistant'; text: string; final: boolean }
  | { v: 1; type: 'session_end'; reason: string }
  | { v: 1; type: 'error'; code: string; message: string }

export type ServerMessageOf<T extends ServerMessage['type']> = Extract<ServerMessage, { type: T }>

export function encodeAudio(replyId: number, pcm: Uint8Array): Buffer {
  const out = Buffer.allocUnsafe(AUDIO_HEADER_BYTES + pcm.byteLength)
  out.writeUInt32LE(replyId >>> 0, 0)
  out.set(pcm, AUDIO_HEADER_BYTES)
  return out
}

export function decodeAudio(data: Buffer): { replyId: number; pcm: Buffer } {
  return { replyId: data.readUInt32LE(0), pcm: data.subarray(AUDIO_HEADER_BYTES) }
}

const OUTFIT_ID = /^[a-z0-9_-]+$/

function isOutfits(x: unknown): x is Outfit[] {
  return (
    Array.isArray(x) &&
    x.every((o) => o && typeof o === 'object' && typeof o.id === 'string' && OUTFIT_ID.test(o.id) && typeof o.label === 'string')
  )
}

/** 受け取った JSON を検査して ClientMessage にする。形が合わなければ null。 */
export function parseClientMessage(raw: string): ClientMessage | null {
  let m: unknown
  try {
    m = JSON.parse(raw)
  } catch {
    return null
  }
  if (!m || typeof m !== 'object') return null
  const o = m as Record<string, unknown>
  if (o.v !== PROTOCOL_VERSION || typeof o.type !== 'string') return null
  const str = (k: string) => typeof o[k] === 'string'
  switch (o.type) {
    case 'hello':
      return str('token') && str('endUserId') && (o.outfits === undefined || isOutfits(o.outfits)) ? (o as ClientMessage) : null
    case 'start':
    case 'stop':
    case 'user_speech_start':
      return o as ClientMessage
    case 'user_text':
      return str('utteranceId') && str('text') && typeof o.final === 'boolean' ? (o as ClientMessage) : null
    case 'played':
      return Number.isInteger(o.replyId) && typeof o.ms === 'number' && typeof o.interrupted === 'boolean'
        ? (o as ClientMessage)
        : null
    default:
      return null
  }
}
