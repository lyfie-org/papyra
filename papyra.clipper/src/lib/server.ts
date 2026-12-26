export interface ClipPayload {
  url: string
  title?: string
  markdown?: string
  selection?: string
  note?: string
  tags?: string[]
  collection?: string
  saveImages?: boolean
  again?: boolean
}

export interface ClipSaved {
  id: string
  created: boolean
  images: number
}

export type Problem = 'unreachable' | 'key' | 'scope' | 'tooLarge' | 'busy' | 'invalid' | 'server'

export class ClipError extends Error {
  readonly problem: Problem

  constructor(problem: Problem, detail?: string) {
    super(detail ?? problem)
    this.problem = problem
  }
}

const TIMEOUT_MS = 45_000

export function normalizeServer(input: string): string | null {
  const text = input.trim()
  if (!text) return null
  const withScheme = /^[a-z][a-z0-9+.-]*:\/\//i.test(text) ? text : `https://${text}`
  let url: URL
  try {
    url = new URL(withScheme)
  } catch {
    return null
  }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') return null
  if (!url.hostname || url.username || url.password) return null
  return url.origin + url.pathname.replace(/\/+$/, '')
}

export function originPattern(server: string): string {
  const url = new URL(server)
  return `${url.protocol}//${url.hostname}/*`
}

export function isExposed(server: string): boolean {
  const url = new URL(server)
  if (url.protocol === 'https:') return false
  return !['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)
}

async function call(server: string, path: string, init: RequestInit): Promise<Response> {
  try {
    return await fetch(server + path, { ...init, credentials: 'omit', cache: 'no-store', signal: AbortSignal.timeout(TIMEOUT_MS) })
  } catch {
    throw new ClipError('unreachable')
  }
}

async function problemOf(res: Response): Promise<ClipError> {
  const data = (await res.json().catch(() => null)) as { error?: string } | null
  const problem: Problem =
    res.status === 401 ? 'key'
      : res.status === 403 ? 'scope'
        : res.status === 413 ? 'tooLarge'
          : res.status === 429 ? 'busy'
            : res.status === 422 ? 'invalid'
              : 'server'
  return new ClipError(problem, data?.error)
}

async function answer<T>(res: Response): Promise<T> {
  if (!res.ok) throw await problemOf(res)
  try {
    return (await res.json()) as T
  } catch {
    throw new ClipError('server')
  }
}

export async function isPapyra(server: string): Promise<boolean> {
  const res = await call(server, '/health', {})
  const data = (await res.json().catch(() => null)) as { status?: string } | null
  return res.ok && typeof data?.status === 'string'
}

export async function check(server: string, key: string): Promise<void> {
  const data = await answer<{ ok?: boolean }>(await call(server, '/api/clip', { headers: { 'X-API-Key': key } }))
  if (!data.ok) throw new ClipError('server')
}

export async function clip(server: string, key: string, payload: ClipPayload): Promise<ClipSaved> {
  return answer<ClipSaved>(
    await call(server, '/api/clip', {
      method: 'POST',
      headers: { 'X-API-Key': key, 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  )
}

export async function claim(server: string, verifier: string): Promise<string | null> {
  const data = await answer<{ status?: string; token?: string }>(
    await call(server, '/api/clip/pair', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ verifier }),
    }),
  )
  return data.status === 'ok' && data.token ? data.token : null
}
