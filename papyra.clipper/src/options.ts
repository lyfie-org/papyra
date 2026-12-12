import { finishPairing } from './lib/connect.ts'
import { challengeOf, connectUrl, displayCode, newVerifier } from './lib/pairing.ts'
import { ClipError, check, isExposed, isPapyra, normalizeServer, originPattern } from './lib/server.ts'
import { PAIRING_MS, forget, load, save } from './lib/store.ts'
import { TEXT, problemText } from './messages.ts'
import { element, followSystemTheme, say } from './theme.ts'

const POLL_MS = 3000
let polling: ReturnType<typeof setTimeout> | undefined

const browserName = (): string =>
  navigator.userAgent.includes('Firefox/') ? 'Firefox' : navigator.userAgent.includes('Edg/') ? 'Edge' : 'Chrome'

function explain(error: unknown): void {
  const known = error instanceof ClipError ? error : new ClipError('server')
  say(problemText(known.problem, known.message), true)
}

async function render(): Promise<void> {
  const settings = await load()
  const connected = !!settings.server && !!settings.key
  element('connected').hidden = !connected
  element('setup').hidden = connected
  element('server-name').textContent = settings.server ?? ''
  element('pairing').hidden = !settings.pending
  element('code').textContent = settings.pending ? displayCode(settings.pending.challenge) : ''
  const input = element<HTMLInputElement>('server')
  if (!input.value) input.value = settings.pending?.server ?? settings.server ?? ''
}

async function poll(): Promise<void> {
  clearTimeout(polling)
  let state: Awaited<ReturnType<typeof finishPairing>>
  try {
    state = await finishPairing()
  } catch (error) {
    explain(error)
    polling = setTimeout(() => void poll(), POLL_MS)
    return
  }
  if (state === 'waiting') {
    say(TEXT.waiting)
    polling = setTimeout(() => void poll(), POLL_MS)
    return
  }
  if (state === 'connected') say(TEXT.connected)
  if (state === 'expired') say(TEXT.expired, true)
  await render()
}

async function askFor(server: string): Promise<boolean> {
  return chrome.permissions.request({ origins: [originPattern(server)] })
}

function addressTyped(): string | null {
  const server = normalizeServer(element<HTMLInputElement>('server').value)
  if (!server) say(TEXT.badAddress, true)
  return server
}

function warn(): void {
  const server = normalizeServer(element<HTMLInputElement>('server').value)
  const note = element('exposed')
  note.textContent = TEXT.exposed
  note.hidden = !server || !isExposed(server)
}

async function connect(): Promise<void> {
  const server = addressTyped()
  if (!server) return
  if (!(await askFor(server))) {
    say(TEXT.noPermission, true)
    return
  }
  try {
    if (!(await isPapyra(server))) {
      say(TEXT.notPapyra, true)
      return
    }
  } catch (error) {
    explain(error)
    return
  }
  const verifier = newVerifier()
  const challenge = await challengeOf(verifier)
  await save({ pending: { verifier, challenge, server, expires: Date.now() + PAIRING_MS } })
  await render()
  await chrome.tabs.create({ url: connectUrl(server, challenge, `Web clipper (${browserName()})`) })
  void poll()
}

async function useKey(): Promise<void> {
  const server = addressTyped()
  if (!server) return
  const key = element<HTMLInputElement>('key').value.trim()
  if (!key.startsWith('papyra_c_')) {
    say(TEXT.badKey, true)
    return
  }
  if (!(await askFor(server))) {
    say(TEXT.noPermission, true)
    return
  }
  try {
    await check(server, key)
  } catch (error) {
    explain(error)
    return
  }
  await save({ server, key })
  await forget(['pending'])
  element<HTMLInputElement>('key').value = ''
  say(TEXT.connected)
  await render()
}

async function test(): Promise<void> {
  const { server, key } = await load()
  if (!server || !key) return
  try {
    await check(server, key)
    say(TEXT.testOk)
  } catch (error) {
    explain(error)
  }
}

async function disconnect(): Promise<void> {
  const { server } = await load()
  await forget(['key', 'pending'])
  if (server) await chrome.permissions.remove({ origins: [originPattern(server)] }).catch(() => false)
  say(TEXT.disconnected)
  await render()
}

async function start(): Promise<void> {
  followSystemTheme()
  element('connect-form').addEventListener('submit', (e) => { e.preventDefault(); void connect() })
  element('key-form').addEventListener('submit', (e) => { e.preventDefault(); void useKey() })
  element('server').addEventListener('input', warn)
  element('test').addEventListener('click', () => void test())
  element('disconnect').addEventListener('click', () => void disconnect())
  await render()
  warn()
  if ((await load()).pending) void poll()
}

void start()
