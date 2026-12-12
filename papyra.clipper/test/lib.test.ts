import { createHash } from 'node:crypto'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { finishPairing } from '../src/lib/connect.ts'
import type { Extraction } from '../src/lib/extract.ts'
import { challengeOf, connectUrl, displayCode, newVerifier } from '../src/lib/pairing.ts'
import { defaultMode, isClippable, payloadFor, splitTags } from '../src/lib/payload.ts'
import { ClipError, check, claim, clip, isExposed, normalizeServer, originPattern } from '../src/lib/server.ts'

afterEach(() => vi.unstubAllGlobals())

const reply = (status: number, data: unknown) => new Response(JSON.stringify(data), { status })

describe('server address', () => {
  it.each([
    ['papyra.example.com', 'https://papyra.example.com'],
    [' https://Papyra.Example.com/ ', 'https://papyra.example.com'],
    ['http://192.168.1.4:8080', 'http://192.168.1.4:8080'],
    ['https://example.com/papyra/?x=1#y', 'https://example.com/papyra'],
  ])('%s', (input, expected) => {
    expect(normalizeServer(input)).toBe(expected)
  })

  it.each(['', '   ', 'ftp://example.com', 'https://user:pw@example.com', 'https://', 'not a url'])('refuses "%s"', (input) => {
    expect(normalizeServer(input)).toBeNull()
  })

  it('asks permission for that host only', () => {
    expect(originPattern('http://192.168.1.4:8080/papyra')).toBe('http://192.168.1.4/*')
    expect(originPattern('https://example.com/papyra')).toBe('https://example.com/*')
  })

  it('warns about plain http anywhere but this computer', () => {
    expect(isExposed('http://192.168.1.4')).toBe(true)
    expect(isExposed('http://localhost:8080')).toBe(false)
    expect(isExposed('https://example.com')).toBe(false)
  })
})

describe('talking to the server', () => {
  it('sends the key as a header and never cookies', async () => {
    const fetch = vi.fn<(url: string, init: RequestInit) => Promise<Response>>(async () => reply(200, { id: 'n1', created: true, images: 0 }))
    vi.stubGlobal('fetch', fetch)

    await expect(clip('https://s.example/papyra', 'papyra_c_x', { url: 'https://a.example' })).resolves.toEqual({ id: 'n1', created: true, images: 0 })

    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('https://s.example/papyra/api/clip')
    expect(init.credentials).toBe('omit')
    expect(init.headers).toMatchObject({ 'X-API-Key': 'papyra_c_x' })
  })

  it.each([
    [401, 'key'], [403, 'scope'], [413, 'tooLarge'], [422, 'invalid'], [429, 'busy'], [500, 'server'],
  ])('names the problem behind a %i', async (status, problem) => {
    vi.stubGlobal('fetch', async () => reply(status, { error: 'why' }))
    await expect(check('https://s.example', 'k')).rejects.toMatchObject({ problem })
  })

  it('says unreachable when there is no answer', async () => {
    vi.stubGlobal('fetch', async () => { throw new TypeError('offline') })
    await expect(check('https://s.example', 'k')).rejects.toBeInstanceOf(ClipError)
    await expect(check('https://s.example', 'k')).rejects.toMatchObject({ problem: 'unreachable' })
  })

  it('does not take a web page for an answer', async () => {
    vi.stubGlobal('fetch', async () => new Response('<html></html>', { status: 200 }))
    await expect(check('https://s.example', 'k')).rejects.toMatchObject({ problem: 'server' })
  })

  it('claims a key only once the server has one', async () => {
    vi.stubGlobal('fetch', async () => reply(200, { status: 'pending' }))
    await expect(claim('https://s.example', 'v')).resolves.toBeNull()
    vi.stubGlobal('fetch', async () => reply(200, { status: 'ok', token: 'papyra_c_t' }))
    await expect(claim('https://s.example', 'v')).resolves.toBe('papyra_c_t')
  })
})

describe('pairing', () => {
  it('makes a long secret and shows a short code of its hash', async () => {
    const verifier = newVerifier()
    expect(verifier).toMatch(/^[0-9a-f]{64}$/)
    expect(newVerifier()).not.toBe(verifier)
    const challenge = await challengeOf(verifier)
    expect(challenge).toBe(createHash('sha256').update(verifier).digest('hex'))
    expect(displayCode(challenge)).toBe(`${challenge.slice(0, 3)}-${challenge.slice(3, 6)}`.toUpperCase())
  })

  it('opens the approve page with the hash, never the secret', () => {
    expect(connectUrl('https://s.example/papyra', 'abc', 'Clipper (Chrome)'))
      .toBe('https://s.example/papyra/connect-clipper?challenge=abc&name=Clipper+%28Chrome%29')
  })

  function storage(initial: Record<string, unknown>) {
    const data = { ...initial }
    vi.stubGlobal('chrome', { storage: { local: {
      get: async () => ({ ...data }),
      set: async (patch: Record<string, unknown>) => { Object.assign(data, patch) },
      remove: async (keys: string[]) => { for (const k of keys) delete data[k] },
    } } })
    return data
  }

  const pending = { verifier: 'v', challenge: 'c', server: 'https://s.example', expires: 1000 }

  it('keeps the key when it arrives, and forgets the secret', async () => {
    const data = storage({ pending })
    vi.stubGlobal('fetch', async () => reply(200, { status: 'ok', token: 'papyra_c_t' }))
    await expect(finishPairing(500)).resolves.toBe('connected')
    expect(data).toEqual({ server: 'https://s.example', key: 'papyra_c_t' })
  })

  it('waits, and gives up after the time is out', async () => {
    const data = storage({ pending })
    vi.stubGlobal('fetch', async () => reply(200, { status: 'pending' }))
    await expect(finishPairing(500)).resolves.toBe('waiting')
    await expect(finishPairing(2000)).resolves.toBe('expired')
    expect(data).toEqual({})
    await expect(finishPairing(2000)).resolves.toBe('none')
  })
})

describe('what gets sent', () => {
  const page: Extraction = { url: 'https://a.example/x', title: 'T', markdown: 'body', selection: null, articleShaped: true }
  const fields = { title: ' T ', tags: 'a, #b, a, ', collection: ' Reading ', note: '', saveImages: true }

  it('starts on what you most likely meant', () => {
    expect(defaultMode(page)).toBe('article')
    expect(defaultMode({ ...page, selection: 'x' })).toBe('selection')
    expect(defaultMode({ ...page, articleShaped: false })).toBe('bookmark')
    expect(defaultMode({ ...page, markdown: null })).toBe('bookmark')
  })

  it('tidies tags', () => {
    expect(splitTags('a, #b, a, ')).toEqual(['a', 'b'])
  })

  it('sends only what the chosen mode needs', () => {
    expect(payloadFor(page, 'article', fields)).toEqual({ url: page.url, title: 'T', collection: 'Reading', tags: ['a', 'b'], markdown: 'body', saveImages: true })
    expect(payloadFor(page, 'bookmark', fields)).toEqual({ url: page.url, title: 'T', collection: 'Reading', tags: ['a', 'b'] })
    expect(payloadFor({ ...page, selection: 'q' }, 'selection', { ...fields, note: ' mine ', tags: '' }))
      .toEqual({ url: page.url, title: 'T', collection: 'Reading', note: 'mine', selection: 'q' })
  })

  it('clips web pages only', () => {
    expect(isClippable('https://a.example')).toBe(true)
    for (const url of ['chrome://settings', 'about:blank', 'file:///x', undefined]) expect(isClippable(url)).toBe(false)
  })
})
