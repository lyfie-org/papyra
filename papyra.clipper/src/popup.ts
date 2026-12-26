import { finishPairing } from './lib/connect.ts'
import { icon } from './lib/icons.ts'
import { readPage } from './lib/page.ts'
import { contentFor, contentName, defaultMode, isClippable, noticeFor, payloadFor, summaryOf, type Fields, type Mode } from './lib/payload.ts'
import { renderPreview } from './lib/preview.ts'
import { ClipError, clip } from './lib/server.ts'
import { load, save, type Settings } from './lib/store.ts'
import type { Extraction } from './lib/types.ts'
import { TEXT, problemText } from './messages.ts'
import { element, followSystemTheme, say } from './theme.ts'

const form = element<HTMLFormElement>('form')
const submit = element<HTMLButtonElement>('clip')
const input = (id: string) => element<HTMLInputElement>(id)

function radios(): HTMLInputElement[] {
  return Array.from(form.querySelectorAll<HTMLInputElement>('input[name="mode"]'))
}

function mode(): Mode {
  return (radios().find((r) => r.checked)?.value ?? 'bookmark') as Mode
}

function fields(): Fields {
  return {
    title: input('title').value,
    tags: input('tags').value,
    collection: input('collection').value,
    note: element<HTMLTextAreaElement>('note').value,
    pictures: input('images').checked,
    replies: input('replies').checked,
    whole: input('whole').checked,
  }
}

function progress(value: number | null): void {
  const bar = element('progress')
  bar.hidden = value === null
  if (value === null) return
  bar.setAttribute('aria-valuenow', String(value))
  element('progress-fill').style.width = `${value}%`
}

function refresh(page: Extraction): void {
  const now = mode()
  const choices = fields()
  const kind = now === 'article' ? (choices.whole ? 'page' : page.kind) : now === 'selection' ? 'selection' : 'bookmark'
  element('found-icon').replaceChildren(icon(kind))
  element('summary').textContent = summaryOf(page, now, choices)
  const notice = noticeFor(page, now, choices)
  element('notice').textContent = notice
  element('notice').hidden = notice === ''

  element('replies-row').hidden = now !== 'article' || !page.replies || choices.whole
  element('images-row').hidden = now === 'bookmark' || !contentFor(page, now, { ...choices, pictures: true }).includes('![')
  element('whole-row').hidden = now !== 'article' || !page.whole
  element('options').hidden = Array.from(element('options').children).every((c) => (c as HTMLElement).hidden)

  const content = contentFor(page, now, choices)
  element('preview-fold').hidden = content === ''
  renderPreview(element('preview'), content)
}

function offer(page: Extraction): void {
  const start = defaultMode(page)
  element('content-name').textContent = contentName(page)
  for (const radio of radios()) {
    radio.disabled = (radio.value === 'article' && !page.markdown && !page.replies) || (radio.value === 'selection' && !page.selection)
    radio.checked = radio.value === start
  }
  form.addEventListener('change', () => refresh(page))
  refresh(page)
}

function finished(server: string, id: string, created: boolean, images: number, collection: string): void {
  form.hidden = true
  element('done').hidden = false
  element('done').classList.toggle('is-again', !created)
  element('done-title').textContent = created ? TEXT.savedTo(collection) : TEXT.already
  element('done-detail').textContent = created ? [input('title').value.trim(), images ? TEXT.savedPictures(images) : ''].filter(Boolean).join(' · ') : TEXT.alreadyWhy
  element('again').hidden = created
  element<HTMLAnchorElement>('open-note').href = `${server}/note/${encodeURIComponent(id)}`
}

async function send(page: Extraction, settings: Settings, again = false): Promise<void> {
  const chosen = fields()
  const payload = payloadFor(page, mode(), chosen)
  if (again) payload.again = true
  submit.disabled = true
  submit.textContent = TEXT.saving
  element<HTMLButtonElement>('again').disabled = true
  say(payload.saveImages ? TEXT.sendingPictures : TEXT.sending)
  progress(70)
  try {
    await save({ collection: chosen.collection.trim(), saveImages: chosen.pictures, replies: chosen.replies })
    const saved = await clip(settings.server!, settings.key!, payload)
    progress(100)
    setTimeout(() => progress(null), 700)
    say('')
    finished(settings.server!, saved.id, saved.created, saved.images, chosen.collection.trim() || 'Inbox')
  } catch (error) {
    progress(null)
    const known = error instanceof ClipError ? error : new ClipError('server')
    say(problemText(known.problem, known.message), true)
  } finally {
    submit.disabled = false
    submit.textContent = TEXT.save
    element<HTMLButtonElement>('again').disabled = false
  }
}

function blank(url: string, title: string): Extraction {
  return {
    url, title, kind: 'link', source: new URL(url).hostname.replace(/^www\./, ''), markdown: null, whole: null, selection: null,
    replies: null, repliesLabel: 'comments', repliesShown: 0, repliesTotal: 0, messages: 0, notice: null, articleShaped: false,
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

  element('reading').hidden = false
  element('reading-text').textContent = /gemini|chatgpt|claude\.ai/.test(tab.url) ? TEXT.readingChat : TEXT.reading
  progress(30)
  const read = await readPage(tab.id)
  const page = read ?? blank(tab.url, tab.title ?? '')
  element('reading').hidden = true
  progress(null)
  if (!read) say(TEXT.unreadable, true)

  input('title').value = page.title
  input('collection').value = settings.collection ?? ''
  input('images').checked = settings.saveImages ?? false
  input('replies').checked = settings.replies ?? true
  element('replies-label').textContent = page.repliesLabel.charAt(0).toUpperCase() + page.repliesLabel.slice(1)
  form.hidden = false
  offer(page)
  form.addEventListener('submit', (event) => {
    event.preventDefault()
    void send(page, settings)
  })
  element('again').addEventListener('click', () => {
    element('done').hidden = true
    form.hidden = false
    void send(page, settings, true)
  })
  submit.focus()
}

void start()
