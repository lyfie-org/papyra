import { stripImages } from './lib/format.ts'
import { readPage } from './lib/page.ts'
import { isClippable } from './lib/payload.ts'
import { ClipError, clip } from './lib/server.ts'
import { load } from './lib/store.ts'
import { TEXT, problemText } from './messages.ts'

const MENU = 'papyra-clip-selection'
const NAME = 'Clip to Papyra'

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: MENU, title: TEXT.menuSelection, contexts: ['selection'] })
  })
})

async function flash(tabId: number, ok: boolean, message: string): Promise<void> {
  await chrome.action.setBadgeBackgroundColor({ tabId, color: ok ? '#205c38' : '#b91c1c' })
  await chrome.action.setBadgeTextColor?.({ tabId, color: '#ffffff' })
  await chrome.action.setBadgeText({ tabId, text: ok ? '✓' : '!' })
  await chrome.action.setTitle({ tabId, title: message })
  setTimeout(() => {
    void chrome.action.setBadgeText({ tabId, text: '' }).catch(() => {})
    void chrome.action.setTitle({ tabId, title: NAME }).catch(() => {})
  }, 6000)
}

async function clipSelection(tabId: number, url: string, title: string, fallback: string): Promise<void> {
  const settings = await load()
  if (!settings.server || !settings.key) {
    await chrome.runtime.openOptionsPage()
    return
  }
  const page = await readPage(tabId)
  const picked = page?.selection ?? fallback.trim()
  const selection = settings.saveImages ? picked : stripImages(picked)
  if (!selection) {
    await flash(tabId, false, TEXT.noSelection)
    return
  }
  try {
    await clip(settings.server, settings.key, {
      url: page?.url ?? url,
      title: page?.title || title,
      selection,
      collection: settings.collection || undefined,
    })
    await flash(tabId, true, TEXT.saved)
  } catch (error) {
    const known = error instanceof ClipError ? error : new ClipError('server')
    await flash(tabId, false, problemText(known.problem, known.message))
  }
}

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId !== MENU || !tab?.id) return
  const url = info.pageUrl ?? tab.url
  if (!isClippable(url)) return
  void clipSelection(tab.id, url, tab.title ?? '', info.selectionText ?? '')
})
