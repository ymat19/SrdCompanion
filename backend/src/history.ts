// 利用者（endUserId）ごとの会話履歴。再接続時に引き継ぐため、ファイルに残す。

import { mkdir, readFile, rename, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import type { ChatMessage } from './llm.js'

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export function isEndUserId(id: string): boolean {
  return UUID.test(id)
}

export interface HistoryStore {
  load(endUserId: string): Promise<ChatMessage[]>
  save(endUserId: string, history: ChatMessage[]): Promise<void>
}

export class MemoryHistoryStore implements HistoryStore {
  #m = new Map<string, ChatMessage[]>()
  async load(id: string) {
    return [...(this.#m.get(id) ?? [])]
  }
  async save(id: string, h: ChatMessage[]) {
    this.#m.set(id, [...h])
  }
}

export class FileHistoryStore implements HistoryStore {
  constructor(private dir: string) {}

  async load(id: string): Promise<ChatMessage[]> {
    if (!isEndUserId(id)) return []
    try {
      const data = JSON.parse(await readFile(this.#path(id), 'utf8'))
      return Array.isArray(data) ? data.filter((m) => (m.role === 'user' || m.role === 'assistant') && typeof m.content === 'string') : []
    } catch {
      return []
    }
  }

  async save(id: string, history: ChatMessage[]): Promise<void> {
    if (!isEndUserId(id)) return
    await mkdir(this.dir, { recursive: true })
    const tmp = `${this.#path(id)}.tmp`
    await writeFile(tmp, JSON.stringify(history))
    await rename(tmp, this.#path(id))
  }

  #path(id: string) {
    return join(this.dir, `${id.toLowerCase()}.json`)
  }
}
