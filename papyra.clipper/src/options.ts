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
  const pairing = !connected && !!settings.pending
  element('connected').hidden = !connected
  element('setup').hidden = connected || pairing
  element('pairing').hidden = !pairing
  element('server-name').textContent = settings.server ?? ''
  element('code').replaceChildren(...[...(settings.pending ? displayCode(settings.pending.challenge) : '')].map((letter) => {
    const box = document.createElement('span')
    box.textContent = letter
    if (letter === '-') box.className = 'dash'
    return box
  }))
  step(connected ? 3 : pairing ? 2 : 1)
  const input = element<HTMLInputElement>('server')
  if (!input.value) input.value = settings.pending?.server ?? settings.server ?? ''
  if (connected) await test()
}

function step(now: number): void {
  for (const item of Array.from(element('stepper').querySelectorAll<HTMLElement>('li'))) {
    const n = Number(item.dataset.step)
    const done = n < now || now === 3
    item.classList.toggle('is-done', done)
    item.classList.toggle('is-now', n === now && !done)
    item.querySelector('.dot')!.textContent = done ? '✓' : String(n)
    if (n === now) item.setAttribute('aria-current', 'step')
    else item.removeAttribute('aria-current')
  }
}

function mark(id: string, state: 'busy' | 'ok' | 'bad'): void {
  element(id).dataset.state = state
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
  await render()
}

async function test(): Promise<void> {
  const { server, key } = await load()
  if (!server || !key) return
  mark('check-reach', 'busy')
  mark('check-key', 'busy')
  say(TEXT.checking)
  try {
    await check(server, key)
    mark('check-reach', 'ok')
    mark('check-key', 'ok')
    element('ready-title').textContent = 'You’re ready'
    element('connected').classList.remove('is-broken')
    say(TEXT.testOk)
  } catch (error) {
    const unreachable = error instanceof ClipError && error.problem === 'unreachable'
    mark('check-reach', unreachable ? 'bad' : 'ok')
    mark('check-key', 'bad')
    element('ready-title').textContent = 'Something’s not right'
    element('connected').classList.add('is-broken')
    explain(error)
  }
}

async function reopen(): Promise<void> {
  const { pending } = await load()
  if (pending) await chrome.tabs.create({ url: connectUrl(pending.server, pending.challenge, `Web clipper (${browserName()})`) })
}

async function cancel(): Promise<void> {
  clearTimeout(polling)
  await forget(['pending'])
  say('')
  await render()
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
  element('reopen').addEventListener('click', () => void reopen())
  element('cancel').addEventListener('click', () => void cancel())
  element('disconnect').addEventListener('click', () => void disconnect())
  await render()
  warn()
  if ((await load()).pending) void poll()
}

void start()
