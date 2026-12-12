// 身振りのアニメーション（.vrma）の配信: トークン必須、語彙にあるものだけ、ETag で変わっていなければ 304。
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import type { Server } from 'node:http'
import { MemoryHistoryStore } from '../src/history.js'
import { createAppServer } from '../src/server.js'
import { listen } from './fakes.js'

const TOKEN = 'test-token'

describe('/assets/motions/*.vrma', () => {
  let server: Server
  let base: string
  beforeAll(async () => {
    const dir = mkdtempSync(join(tmpdir(), 'vrma-'))
    writeFileSync(join(dir, 'VRMA_02.vrma'), Buffer.from('glTF-dummy'))
    server = createAppServer({
      sharedToken: TOKEN,
      backend: {} as never,
      history: new MemoryHistoryStore(),
      vocabularyVersion: 1,
      motions: ['VRMA_02'],
      motionsDir: dir,
      idleTimeoutMs: 60_000,
    })
    base = `http://127.0.0.1:${await listen(server)}`
  })
  afterAll(() => server?.close())

  it('トークンが無ければ 401', async () => {
    expect((await fetch(`${base}/assets/motions/VRMA_02.vrma`)).status).toBe(401)
  })

  it('語彙に無いものは 404', async () => {
    const auth = { authorization: `Bearer ${TOKEN}` }
    expect((await fetch(`${base}/assets/motions/VRMA_99.vrma`, { headers: auth })).status).toBe(404)
  })

  it('ETag を返し、同じ ETag なら 304', async () => {
    const auth = { authorization: `Bearer ${TOKEN}` }
    const first = await fetch(`${base}/assets/motions/VRMA_02.vrma`, { headers: auth })
    expect(first.status).toBe(200)
    expect(Buffer.from(await first.arrayBuffer()).toString()).toBe('glTF-dummy')
    const etag = first.headers.get('etag')!
    expect(etag).toMatch(/^".+"$/)
    const again = await fetch(`${base}/assets/motions/VRMA_02.vrma`, { headers: { ...auth, 'if-none-match': etag } })
    expect(again.status).toBe(304)
  })
})
