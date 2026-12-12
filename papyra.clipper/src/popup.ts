import { finishPairing } from './lib/connect.ts'
import type { Extraction } from './lib/extract.ts'
import { readPage } from './lib/page.ts'
import { defaultMode, isClippable, payloadFor, type Mode } from './lib/payload.ts'
import { ClipError, clip } from './lib/server.ts'
import { load, save, type Settings } from './lib/store.ts'
import { TEXT, problemText } from './messages.ts'
import { element, followSystemTheme, say } from './theme.ts'

const form = element<HTMLFormElement>('form')
const submit = element<HTMLButtonElement>('clip')

function radios(): HTMLInputElement[] {
  return Array.from(form.querySelectorAll<HTMLInputElement>('input[name="mode"]'))
}

function mode(): Mode {
  return (radios().find((r) => r.checked)?.value ?? 'bookmark') as Mode
}

function showImagesRow(): void {
  element('images-row').hidden = mode() !== 'article'
}

function offer(page: Extraction, readable: boolean): void {
  const start = defaultMode(page)
  for (const radio of radios()) {
    radio.disabled = (radio.value === 'article' && !page.markdown) || (radio.value === 'selection' && !page.selection)
    radio.checked = radio.value === start
    radio.addEventListener('change', showImagesRow)
  }
  const hint = element('mode-hint')
  const why = !readable ? TEXT.unreadable : !page.selection && !page.articleShaped ? TEXT.notArticle : ''
  hint.textContent = why
  hint.hidden = why === ''
  showImagesRow()
}

async function send(page: Extraction, settings: Settings): Promise<void> {
  const fields = {
    title: element<HTMLInputElement>('title').value,
    tags: element<HTMLInputElement>('tags').value,
    collection: element<HTMLInputElement>('collection').value,
    note: element<HTMLTextAreaElement>('note').value,
    saveImages: element<HTMLInputElement>('images').checked,
  }
  submit.disabled = true
  submit.textContent = TEXT.saving
  say('')
  try {
    await save({ collection: fields.collection.trim(), saveImages: fields.saveImages })
    const saved = await clip(settings.server!, settings.key!, payloadFor(page, mode(), fields))
    say(saved.created ? TEXT.saved : TEXT.already)
    const open = element<HTMLAnchorElement>('open-note')
    open.href = `${settings.server}/note/${encodeURIComponent(saved.id)}`
    open.hidden = false
    form.hidden = true
  } catch (error) {
    const known = error instanceof ClipError ? error : new ClipError('server')
    say(problemText(known.problem, known.message), true)
  } finally {
    submit.disabled = false
    submit.textContent = TEXT.clip
  }
}

async function start(): Promise<void> {
  followSystemTheme()
  element('settings').addEventListener('click', () => void chrome.runtime.openOptionsPage())
  element('open-options').addEventListener('click', () => void chrome.runtime.openOptionsPage())

  await finishPairing().catch(() => 'waiting')
  const settings = await load()
  if (!settings.server || !settings.key) {
    element('connect').hidden = false
    return
  }

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true })
  if (!tab?.id || !isClippable(tab.url)) {
    say(TEXT.notClippable, true)
    return
  }

  const read = await readPage(tab.id)
  const page: Extraction = read ?? { url: tab.url, title: tab.title ?? '', markdown: null, selection: null, articleShaped: false }
  element<HTMLInputElement>('title').value = page.title
  element<HTMLInputElement>('collection').value = settings.collection ?? ''
  element<HTMLInputElement>('images').checked = settings.saveImages ?? false
  offer(page, read !== null)
  form.hidden = false
  form.addEventListener('submit', (event) => {
    event.preventDefault()
    void send(page, settings)
  })
  submit.focus()
}

void start()
